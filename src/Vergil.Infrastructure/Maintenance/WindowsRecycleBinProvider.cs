using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Vergil.Core.Maintenance;

namespace Vergil.Infrastructure.Maintenance;

public sealed record RecycleBinNativeOpenResult(
    bool Opened,
    string Message,
    string? FollowUpInstructions = null);

public enum RecycleBinEmptyDisposition
{
    Completed,
    AlreadyEmpty,
    Cancelled,
    IndeterminateOrPartial,
    Failed
}

public sealed record RecycleBinEmptyResult(
    RecycleBinEmptyDisposition Disposition,
    int HResult,
    bool NativeConfirmationRequired,
    uint ShellFlagsUsed,
    bool PostQuerySucceeded,
    long? PostItemCount,
    long? PostSizeBytes,
    int? PostQueryHResult,
    string Message,
    string? DiagnosticDetail = null);

public interface IRecycleBinProvider
{
    RecycleBinPreview QueryPreview();
    RecycleBinEmptyResult EmptyRecycleBin();
    RecycleBinNativeOpenResult OpenNativeRecycleBin();
}

/// <summary>
/// Standard-user Windows Recycle Bin preview, direct native emptying with mandatory Shell confirmation,
/// and optional native Recycle Bin opening (V-07 / 011C-R5).
/// - Uses SHQueryRecycleBinW read-only for informational point-in-time aggregate estimates (never a fixed inventory).
/// - Empties the current user's live Recycle Bin via Shell32 SHEmptyRecycleBinW with dwFlags = 0
///   (SHERB_NOCONFIRMATION is structurally prohibited so Windows Shell always displays its native confirmation).
/// - Inspects post-operation live Recycle Bin state via SHQueryRecycleBinW and never fabricates exact
///   deleted item counts or freed bytes from preview estimates.
/// - Preserves optional native Recycle Bin opening via %SystemRoot%\explorer.exe shell:RecycleBinFolder.
/// </summary>
public sealed class WindowsRecycleBinProvider : IRecycleBinProvider
{
    /// <summary>
    /// Native confirmation is ALWAYS required (dwFlags = 0). SHERB_NOCONFIRMATION (0x00000001) is never permitted.
    /// </summary>
    public const uint RequiredNativeConfirmationFlags = 0u;
    public const uint SherbNoConfirmationFlag = 0x00000001u;

    public const int HResultOk = 0;
    public const int HResultFalse = 1;
    public const int HResultErrorCancelled = unchecked((int)0x800704C7);
    public const int HResultCopyEngineUserCancelled = unchecked((int)0x80270000);
    public const int HResultUnexpected = unchecked((int)0x8000FFFF);

    public const string DefaultSnapshotDisclaimer =
        "Informational point-in-time aggregate estimate from Windows SHQueryRecycleBinW only — NOT a fixed inventory of items to be deleted. Live Recycle Bin contents may change after preview (even if item counts and sizes appear identical), and items added after the preview will also be permanently removed if you confirm emptying. A fresh native Windows Shell confirmation dialog is always required before any deletion occurs.";

    private readonly Func<string, IReadOnlyList<string>, bool>? _launchNativeExplorerOverride;
    private readonly Func<(int HResult, long ItemCount, long SizeBytes)>? _queryOverride;
    private readonly Func<IntPtr, string?, uint, int>? _emptyOverride;
    private readonly Func<IntPtr>? _ownerWindowHandleProvider;

    public WindowsRecycleBinProvider(
        Func<string, IReadOnlyList<string>, bool>? launchNativeExplorerOverride = null,
        Func<(int HResult, long ItemCount, long SizeBytes)>? queryOverride = null,
        Func<IntPtr, string?, uint, int>? emptyOverride = null,
        Func<IntPtr>? ownerWindowHandleProvider = null)
    {
        _launchNativeExplorerOverride = launchNativeExplorerOverride;
        _queryOverride = queryOverride;
        _emptyOverride = emptyOverride;
        _ownerWindowHandleProvider = ownerWindowHandleProvider;
    }

    public RecycleBinPreview QueryPreview()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        (int hr, long numItems, long sizeBytes) = QueryRawStats();

        if (hr != HResultOk)
        {
            return new RecycleBinPreview(
                PreviewId: Guid.NewGuid().ToString("N")[..12],
                CreatedAtUtc: now,
                ItemCount: 0,
                EstimatedRecoverableBytes: 0,
                IsAvailable: false,
                UnavailableReason: $"Unable to query Windows Recycle Bin statistics (HRESULT 0x{unchecked((uint)hr):X8}).",
                IsSnapshotEstimate: true,
                DirectPurgeWithheld: false,
                SnapshotDisclaimer: DefaultSnapshotDisclaimer);
        }

        return new RecycleBinPreview(
            PreviewId: Guid.NewGuid().ToString("N")[..12],
            CreatedAtUtc: now,
            ItemCount: Math.Max(0, numItems),
            EstimatedRecoverableBytes: Math.Max(0, sizeBytes),
            IsAvailable: true,
            UnavailableReason: null,
            IsSnapshotEstimate: true,
            DirectPurgeWithheld: false,
            SnapshotDisclaimer: DefaultSnapshotDisclaimer);
    }

    public RecycleBinEmptyResult EmptyRecycleBin()
    {
        // Structurally enforce native Windows Shell confirmation: SHERB_NOCONFIRMATION can never be set.
        const uint flags = RequiredNativeConfirmationFlags;
        if ((flags & SherbNoConfirmationFlag) != 0)
        {
            throw new InvalidOperationException("SHERB_NOCONFIRMATION is strictly prohibited.");
        }

        IntPtr ownerHwnd = IntPtr.Zero;
        if (_ownerWindowHandleProvider is not null)
        {
            try
            {
                ownerHwnd = _ownerWindowHandleProvider();
            }
            catch
            {
                ownerHwnd = IntPtr.Zero;
            }
        }

        int emptyHr;
        try
        {
            emptyHr = _emptyOverride is not null
                ? _emptyOverride(ownerHwnd, null, flags)
                : InvokeShellEmptyOnStaThread(ownerHwnd, flags);
        }
        catch (Exception ex)
        {
            return new RecycleBinEmptyResult(
                Disposition: RecycleBinEmptyDisposition.Failed,
                HResult: Marshal.GetHRForException(ex),
                NativeConfirmationRequired: true,
                ShellFlagsUsed: flags,
                PostQuerySucceeded: false,
                PostItemCount: null,
                PostSizeBytes: null,
                PostQueryHResult: null,
                Message: $"Windows Shell Recycle Bin operation threw an unexpected exception ({ex.Message}).",
                DiagnosticDetail: ex.Message);
        }

        // Fresh post-operation observation via SHQueryRecycleBinW (never using preview estimates).
        bool postQuerySucceeded = false;
        long? postItemCount = null;
        long? postSizeBytes = null;
        int? postQueryHr = null;
        try
        {
            (int qHr, long qItems, long qBytes) = QueryRawStats();
            postQueryHr = qHr;
            if (qHr == HResultOk)
            {
                postQuerySucceeded = true;
                postItemCount = Math.Max(0, qItems);
                postSizeBytes = Math.Max(0, qBytes);
            }
        }
        catch (Exception ex)
        {
            postQueryHr = Marshal.GetHRForException(ex);
            postQuerySucceeded = false;
        }

        return ClassifyShellOutcome(emptyHr, flags, postQuerySucceeded, postItemCount, postSizeBytes, postQueryHr);
    }

    internal static RecycleBinEmptyResult ClassifyShellOutcome(
        int emptyHr,
        uint flagsUsed,
        bool postQuerySucceeded,
        long? postItemCount,
        long? postSizeBytes,
        int? postQueryHr)
    {
        string hrHex = $"0x{unchecked((uint)emptyHr):X8}";

        if (emptyHr == HResultErrorCancelled
            || emptyHr == HResultCopyEngineUserCancelled)
        {
            string postNote = postQuerySucceeded && postItemCount.HasValue
                ? $" Post-operation observation shows {postItemCount.Value:N0} item(s) currently in the Recycle Bin."
                : string.Empty;

            return new RecycleBinEmptyResult(
                Disposition: RecycleBinEmptyDisposition.Cancelled,
                HResult: emptyHr,
                NativeConfirmationRequired: true,
                ShellFlagsUsed: flagsUsed,
                PostQuerySucceeded: postQuerySucceeded,
                PostItemCount: postItemCount,
                PostSizeBytes: postSizeBytes,
                PostQueryHResult: postQueryHr,
                Message: $"Recycle Bin emptying was cancelled in the native Windows Shell confirmation dialog (HRESULT {hrHex}).{postNote}",
                DiagnosticDetail: $"SHEmptyRecycleBinW returned cancellation HRESULT {hrHex}.");
        }

        if (emptyHr == HResultFalse)
        {
            string observation = postQuerySucceeded && postItemCount.HasValue
                ? $"Post-operation inspection observed {postItemCount.Value:N0} remaining item(s)."
                : "Post-operation inspection was unavailable.";
            return new(RecycleBinEmptyDisposition.IndeterminateOrPartial, emptyHr, true, flagsUsed,
                postQuerySucceeded, postItemCount, postSizeBytes, postQueryHr,
                $"Windows Shell returned S_FALSE. {observation} The deletion outcome is unconfirmed.");
        }

        if (emptyHr == HResultOk)
        {
            if (postQuerySucceeded && postItemCount == 0)
            {
                return new RecycleBinEmptyResult(
                    Disposition: RecycleBinEmptyDisposition.Completed,
                    HResult: emptyHr,
                    NativeConfirmationRequired: true,
                    ShellFlagsUsed: flagsUsed,
                    PostQuerySucceeded: true,
                    PostItemCount: 0,
                    PostSizeBytes: postSizeBytes ?? 0,
                    PostQueryHResult: postQueryHr,
                    Message: "Emptied the live Windows Recycle Bin after native Windows confirmation (post-operation check observed 0 remaining items; exact deleted item count and freed space are unavailable from Windows Shell).",
                    DiagnosticDetail: "SHEmptyRecycleBinW returned S_OK (0x00000000) and post-operation SHQueryRecycleBinW confirmed 0 remaining items.");
            }

            if (postQuerySucceeded && postItemCount > 0)
            {
                return new RecycleBinEmptyResult(
                    Disposition: RecycleBinEmptyDisposition.IndeterminateOrPartial,
                    HResult: emptyHr,
                    NativeConfirmationRequired: true,
                    ShellFlagsUsed: flagsUsed,
                    PostQuerySucceeded: true,
                    PostItemCount: postItemCount,
                    PostSizeBytes: postSizeBytes,
                    PostQueryHResult: postQueryHr,
                    Message: $"Windows Shell returned S_OK, but post-operation inspection still observed {postItemCount.Value:N0} item(s) in the Recycle Bin. The native confirmation dialog may have been declined, emptying may have been partial, or new items may have been recycled concurrently.",
                    DiagnosticDetail: $"SHEmptyRecycleBinW returned S_OK (0x00000000), but post-operation SHQueryRecycleBinW observed {postItemCount.Value} item(s) ({postSizeBytes ?? 0} bytes).");
            }

            string postErrHex = postQueryHr.HasValue ? $"0x{unchecked((uint)postQueryHr.Value):X8}" : "unknown";
            return new RecycleBinEmptyResult(
                Disposition: RecycleBinEmptyDisposition.IndeterminateOrPartial,
                HResult: emptyHr,
                NativeConfirmationRequired: true,
                ShellFlagsUsed: flagsUsed,
                PostQuerySucceeded: false,
                PostItemCount: null,
                PostSizeBytes: null,
                PostQueryHResult: postQueryHr,
                Message: $"Windows Shell returned S_OK, but post-operation Recycle Bin verification failed (HRESULT {postErrHex}). Completion and deletion measurements could not be verified.",
                DiagnosticDetail: $"SHEmptyRecycleBinW returned S_OK (0x00000000), but post-operation SHQueryRecycleBinW failed ({postErrHex}).");
        }

        if (emptyHr == HResultUnexpected)
        {
            if (postQuerySucceeded && postItemCount == 0)
            {
                return new RecycleBinEmptyResult(
                    Disposition: RecycleBinEmptyDisposition.IndeterminateOrPartial,
                    HResult: emptyHr,
                    NativeConfirmationRequired: true,
                    ShellFlagsUsed: flagsUsed,
                    PostQuerySucceeded: true,
                    PostItemCount: 0,
                    PostSizeBytes: postSizeBytes ?? 0,
                    PostQueryHResult: postQueryHr,
                    Message: $"Windows Shell returned E_UNEXPECTED (HRESULT {hrHex}) while emptying the Recycle Bin. Independent post-operation inspection observed 0 remaining items, which reflects only the state after execution and does not prove that the Recycle Bin was already empty beforehand or that items were deleted.",
                    DiagnosticDetail: $"SHEmptyRecycleBinW returned E_UNEXPECTED ({hrHex}); independent post-operation SHQueryRecycleBinW observed 0 remaining items ({postSizeBytes ?? 0} bytes). Cause and timing of the empty state are unverified.");
            }

            if (postQuerySucceeded && postItemCount > 0)
            {
                return new RecycleBinEmptyResult(
                    Disposition: RecycleBinEmptyDisposition.Failed,
                    HResult: emptyHr,
                    NativeConfirmationRequired: true,
                    ShellFlagsUsed: flagsUsed,
                    PostQuerySucceeded: true,
                    PostItemCount: postItemCount,
                    PostSizeBytes: postSizeBytes,
                    PostQueryHResult: postQueryHr,
                    Message: $"Windows Shell failed to empty the Recycle Bin (E_UNEXPECTED, HRESULT {hrHex}). Post-operation inspection still observed {postItemCount.Value:N0} item(s) remaining in the Recycle Bin.",
                    DiagnosticDetail: $"SHEmptyRecycleBinW returned E_UNEXPECTED ({hrHex}); post-operation SHQueryRecycleBinW observed {postItemCount.Value} item(s) ({postSizeBytes ?? 0} bytes).");
            }

            string postErrHex = postQueryHr.HasValue ? $"0x{unchecked((uint)postQueryHr.Value):X8}" : "unknown";
            return new RecycleBinEmptyResult(
                Disposition: RecycleBinEmptyDisposition.Failed,
                HResult: emptyHr,
                NativeConfirmationRequired: true,
                ShellFlagsUsed: flagsUsed,
                PostQuerySucceeded: false,
                PostItemCount: null,
                PostSizeBytes: null,
                PostQueryHResult: postQueryHr,
                Message: $"Windows Shell failed to empty the Recycle Bin (E_UNEXPECTED, HRESULT {hrHex}), and post-operation Recycle Bin inspection was unavailable (HRESULT {postErrHex}).",
                DiagnosticDetail: $"SHEmptyRecycleBinW returned E_UNEXPECTED ({hrHex}); post-operation SHQueryRecycleBinW failed ({postErrHex}).");
        }

        return new RecycleBinEmptyResult(
            Disposition: RecycleBinEmptyDisposition.Failed,
            HResult: emptyHr,
            NativeConfirmationRequired: true,
            ShellFlagsUsed: flagsUsed,
            PostQuerySucceeded: postQuerySucceeded,
            PostItemCount: postItemCount,
            PostSizeBytes: postSizeBytes,
            PostQueryHResult: postQueryHr,
            Message: $"Windows Shell failed to empty the Recycle Bin (HRESULT {hrHex}).",
            DiagnosticDetail: $"SHEmptyRecycleBinW returned failure HRESULT {hrHex}.");
    }

    public RecycleBinNativeOpenResult OpenNativeRecycleBin()
    {
        string explorerExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "explorer.exe");
        string[] fixedArgs = ["shell:RecycleBinFolder"];

        bool launched;
        try
        {
            launched = _launchNativeExplorerOverride is not null
                ? _launchNativeExplorerOverride(explorerExe, fixedArgs)
                : TryStartFixedExplorer(explorerExe, fixedArgs);
        }
        catch (Exception ex)
        {
            return new RecycleBinNativeOpenResult(
                Opened: false,
                Message: $"Failed to open the native Windows Recycle Bin interface ({ex.Message}). No items were deleted.",
                FollowUpInstructions: "Open the Recycle Bin directly from the Windows Desktop or File Explorer to inspect individual items.");
        }

        if (!launched)
        {
            return new RecycleBinNativeOpenResult(
                Opened: false,
                Message: "Unable to launch the native Windows Recycle Bin interface (explorer.exe). No items were deleted.",
                FollowUpInstructions: "Open the Recycle Bin directly from the Windows Desktop or File Explorer to inspect individual items.");
        }

        return new RecycleBinNativeOpenResult(
            Opened: true,
            Message: "Opened the native Windows Recycle Bin interface. VERGIL did not delete or empty any items.",
            FollowUpInstructions: "Inspect individual items directly in Windows Recycle Bin.");
    }

    private (int HResult, long ItemCount, long SizeBytes) QueryRawStats()
    {
        if (_queryOverride is not null)
        {
            return _queryOverride();
        }

        var info = new ShQueryRbInfo { cbSize = (uint)Marshal.SizeOf<ShQueryRbInfo>() };
        int hr = SHQueryRecycleBinW(null, ref info);
        return (hr, info.i64NumItems, info.i64Size);
    }

    private static int InvokeShellEmptyOnStaThread(IntPtr hwnd, uint flags)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return SHEmptyRecycleBinW(hwnd, null, flags);
        }

        int hr = 0;
        Exception? captured = null;
        var staThread = new Thread(() =>
        {
            try
            {
                hr = SHEmptyRecycleBinW(hwnd, null, flags);
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        })
        {
            IsBackground = true,
            Name = "VERGIL.RecycleBinShellSta"
        };
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        if (captured is not null)
        {
            throw captured;
        }

        return hr;
    }

    private static bool TryStartFixedExplorer(string explorerExe, IReadOnlyList<string> args)
    {
        if (string.IsNullOrWhiteSpace(explorerExe) || !File.Exists(explorerExe))
        {
            return false;
        }

        var psi = new ProcessStartInfo
        {
            FileName = explorerExe,
            UseShellExecute = false
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi);
        return proc is not null;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct ShQueryRbInfo
    {
        public uint cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHQueryRecycleBinW(string? pszRootPath, ref ShQueryRbInfo pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);
}
