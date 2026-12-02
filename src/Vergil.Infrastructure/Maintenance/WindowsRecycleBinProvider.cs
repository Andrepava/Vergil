using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Vergil.Core.Maintenance;

namespace Vergil.Infrastructure.Maintenance;

public sealed record RecycleBinNativeOpenResult(
    bool Opened,
    string Message,
    string? FollowUpInstructions = null);

public interface IRecycleBinProvider
{
    RecycleBinPreview QueryPreview();
    RecycleBinNativeOpenResult OpenNativeRecycleBin();
}

/// <summary>
/// Read-only Windows Recycle Bin statistics provider and native interface hand-off (V-07).
/// - Uses SHQueryRecycleBinW strictly read-only under the current standard-user identity for
///   point-in-time aggregate estimates.
/// - Intentionally WITHHOLDS direct aggregate purging (no SHEmptyRecycleBinW or silent deletion path)
///   because aggregate counts and byte totals cannot prove that live Recycle Bin contents match the preview.
/// - Transfers destructive user action exclusively to the native Windows Recycle Bin interface via
///   the fixed Windows Explorer target (%SystemRoot%\explorer.exe shell:RecycleBinFolder).
/// </summary>
public sealed class WindowsRecycleBinProvider : IRecycleBinProvider
{
    public const string DefaultSnapshotDisclaimer =
        "Point-in-time aggregate estimate from Windows SHQueryRecycleBinW only. Live Recycle Bin contents may change after preview (even if item counts and sizes appear identical). Direct emptying from VERGIL is withheld; open the native Windows Recycle Bin to review and empty items directly in Windows.";

    private readonly Func<string, IReadOnlyList<string>, bool>? _launchNativeExplorerOverride;
    private readonly Func<(int HResult, long ItemCount, long SizeBytes)>? _queryOverride;

    public WindowsRecycleBinProvider(
        Func<string, IReadOnlyList<string>, bool>? launchNativeExplorerOverride = null,
        Func<(int HResult, long ItemCount, long SizeBytes)>? queryOverride = null)
    {
        _launchNativeExplorerOverride = launchNativeExplorerOverride;
        _queryOverride = queryOverride;
    }

    public RecycleBinPreview QueryPreview()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        int hr;
        long numItems;
        long sizeBytes;

        if (_queryOverride is not null)
        {
            (hr, numItems, sizeBytes) = _queryOverride();
        }
        else
        {
            var info = new ShQueryRbInfo { cbSize = (uint)Marshal.SizeOf<ShQueryRbInfo>() };
            hr = SHQueryRecycleBinW(null, ref info);
            numItems = info.i64NumItems;
            sizeBytes = info.i64Size;
        }

        if (hr != 0)
        {
            return new RecycleBinPreview(
                PreviewId: Guid.NewGuid().ToString("N")[..12],
                CreatedAtUtc: now,
                ItemCount: 0,
                EstimatedRecoverableBytes: 0,
                IsAvailable: false,
                UnavailableReason: $"Unable to query Windows Recycle Bin statistics (HRESULT 0x{hr:X8}).",
                IsSnapshotEstimate: true,
                DirectPurgeWithheld: true,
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
            DirectPurgeWithheld: true,
            SnapshotDisclaimer: DefaultSnapshotDisclaimer);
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
                FollowUpInstructions: "Open the Recycle Bin directly from the Windows Desktop or File Explorer to review and empty items manually.");
        }

        if (!launched)
        {
            return new RecycleBinNativeOpenResult(
                Opened: false,
                Message: "Unable to launch the native Windows Recycle Bin interface (explorer.exe). No items were deleted.",
                FollowUpInstructions: "Open the Recycle Bin directly from the Windows Desktop or File Explorer to review and empty items manually.");
        }

        return new RecycleBinNativeOpenResult(
            Opened: true,
            Message: "Opened the native Windows Recycle Bin interface. VERGIL did not delete or empty any items.",
            FollowUpInstructions: "Inspect the live contents in Windows Recycle Bin and choose Empty Recycle Bin in Windows only if you want to permanently remove those items.");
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
}
