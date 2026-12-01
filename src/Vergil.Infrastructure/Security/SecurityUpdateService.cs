using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Win32;
using Vergil.Core.Contracts;
using Vergil.Core.Diagnostics;
using Vergil.Core.Notifications;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Security;

namespace Vergil.Infrastructure.Security;

public sealed record CommandExecutionOutput(
    bool Started,
    int ExitCode,
    string StdOut,
    string StdErr,
    string? LaunchError = null);

public interface ISecurityCommandRunner
{
    string? ResolveWinGetExecutable();
    string? TryReadInstalledWinGetPackageVersion() => null;
    CommandExecutionOutput RunProcess(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout);
}

internal sealed class WindowsSecurityCommandRunner : ISecurityCommandRunner
{
    private const int MaxCapturedChars = 32 * 1024;
    private const uint IoReparseTagAppExecLink = 0x8000001Bu;
    private const uint FsctlGetReparsePoint = 0x000900A8u;
    private const uint FileReadAttributes = 0x00000080u;
    private const uint FileShareAll = 0x00000007u;
    private const uint OpenExisting = 3u;
    private const uint FileFlagOpenReparsePoint = 0x00200000u;
    private const uint FileFlagBackupSemantics = 0x02000000u;
    private const string ExpectedAppInstallerFamily = "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe";
    private const string ExpectedWinGetAumid = "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe!winget";
    private static readonly Guid WinTrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    internal sealed record AppExecLinkInfo(
        uint ReparseTag,
        uint Version,
        string PackageFamilyName,
        string AppUserModelId,
        string TargetExecutablePath);

    /// <summary>
    /// Resolves WinGet strictly from %LOCALAPPDATA%\Microsoft\WindowsApps\winget.exe and cryptographically
    /// binds the actual App Execution Alias reparse point (IO_REPARSE_TAG_APPEXECLINK) to the
    /// Microsoft-signed Microsoft.DesktopAppInstaller package binary under %ProgramFiles%\WindowsApps.
    /// Never sweeps user-writable PATH directories or accepts symlinks/junctions/dropped regular binaries.
    /// </summary>
    public string? ResolveWinGetExecutable()
    {
        try
        {
            string localApps = GetExpectedWinGetAliasPath();
            return TryVerifyWinGetAppExecLinkBinding(localApps, out _, out _) ? localApps : null;
        }
        catch
        {
            return null;
        }
    }

    public string? TryReadInstalledWinGetPackageVersion()
    {
        try
        {
            string localApps = GetExpectedWinGetAliasPath();
            return TryVerifyWinGetAppExecLinkBinding(localApps, out _, out string? version) ? version : null;
        }
        catch
        {
            return null;
        }
    }

    private static string GetExpectedWinGetAliasPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "WindowsApps",
            "winget.exe");

    /// <summary>
    /// Verifies that <paramref name="aliasPath"/> is a genuine 0-byte Windows App Execution Alias
    /// (IO_REPARSE_TAG_APPEXECLINK) whose reparse payload binds directly to
    /// Microsoft.DesktopAppInstaller_8wekyb3d8bbwe!winget under %ProgramFiles%\WindowsApps,
    /// and that the exact bound target winget.exe passes WinVerifyTrust signed by Microsoft Corporation.
    /// </summary>
    internal static bool TryVerifyWinGetAppExecLinkBinding(
        string aliasPath,
        out string? boundTargetExecutable,
        out string? packageVersion)
    {
        boundTargetExecutable = null;
        packageVersion = null;

        try
        {
            if (string.IsNullOrWhiteSpace(aliasPath) || !File.Exists(aliasPath))
            {
                return false;
            }

            string fullAliasPath = Path.GetFullPath(aliasPath);
            string? aliasDir = Path.GetDirectoryName(fullAliasPath);
            if (string.IsNullOrWhiteSpace(aliasDir) || HasReparsePointInDirectoryChain(aliasDir))
            {
                return false;
            }

            // Must be a 0-byte Windows App Execution Alias reparse point (reject dropped regular binaries).
            var aliasInfo = new FileInfo(fullAliasPath);
            if ((aliasInfo.Attributes & FileAttributes.ReparsePoint) == 0 || aliasInfo.Length != 0)
            {
                return false;
            }

            if (!TryReadAppExecLinkReparseData(fullAliasPath, out AppExecLinkInfo? link) || link is null)
            {
                return false;
            }

            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!TryValidateAppExecLinkTarget(link, programFiles, out string? verifiedTarget, out string? version)
                || string.IsNullOrWhiteSpace(verifiedTarget))
            {
                return false;
            }

            if (!File.Exists(verifiedTarget) || (File.GetAttributes(verifiedTarget) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            if (!VerifyMicrosoftAuthenticodeSignature(verifiedTarget))
            {
                return false;
            }

            boundTargetExecutable = verifiedTarget;
            packageVersion = version;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryParseAppExecLinkBuffer(byte[] buffer, int bytesReturned, out AppExecLinkInfo? info)
    {
        info = null;
        if (buffer is null || bytesReturned < 12 || bytesReturned > buffer.Length)
        {
            return false;
        }

        uint reparseTag = BitConverter.ToUInt32(buffer, 0);
        if (reparseTag != IoReparseTagAppExecLink)
        {
            return false;
        }

        ushort dataLength = BitConverter.ToUInt16(buffer, 4);
        if (dataLength < 4 || 8 + dataLength > bytesReturned)
        {
            return false;
        }

        uint version = BitConverter.ToUInt32(buffer, 8);
        if (version != 3u)
        {
            return false;
        }

        int payloadByteCount = dataLength - 4;
        string decoded = Encoding.Unicode.GetString(buffer, 12, payloadByteCount);
        string[] parts = decoded.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
        {
            return false;
        }

        info = new AppExecLinkInfo(
            ReparseTag: reparseTag,
            Version: version,
            PackageFamilyName: parts[0],
            AppUserModelId: parts[1],
            TargetExecutablePath: parts[2]);
        return true;
    }

    internal static bool TryValidateAppExecLinkTarget(
        AppExecLinkInfo link,
        string programFilesDir,
        out string? canonicalTargetExe,
        out string? packageVersion)
    {
        canonicalTargetExe = null;
        packageVersion = null;

        if (link.ReparseTag != IoReparseTagAppExecLink
            || !link.PackageFamilyName.Equals(ExpectedAppInstallerFamily, StringComparison.OrdinalIgnoreCase)
            || !link.AppUserModelId.Equals(ExpectedWinGetAumid, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(programFilesDir)
            || string.IsNullOrWhiteSpace(link.TargetExecutablePath))
        {
            return false;
        }

        string expectedWindowsAppsPrefix = Path.GetFullPath(Path.Combine(programFilesDir, "WindowsApps"))
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string fullTarget = Path.GetFullPath(link.TargetExecutablePath);

        if (!fullTarget.StartsWith(expectedWindowsAppsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string relative = fullTarget[expectedWindowsAppsPrefix.Length..];
        string[] segments = relative.Split(Path.DirectorySeparatorChar);
        if (segments.Length != 2)
        {
            return false;
        }

        string packageFolder = segments[0];
        string exeName = segments[1];
        if (!exeName.Equals("winget.exe", StringComparison.OrdinalIgnoreCase)
            || !packageFolder.StartsWith("Microsoft.DesktopAppInstaller_", StringComparison.OrdinalIgnoreCase)
            || !packageFolder.EndsWith("__8wekyb3d8bbwe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string[] pkgParts = packageFolder.Split('_');
        if (pkgParts.Length >= 2 && !string.IsNullOrWhiteSpace(pkgParts[1]))
        {
            packageVersion = "v" + pkgParts[1];
        }

        canonicalTargetExe = fullTarget;
        return true;
    }

    private static bool TryReadAppExecLinkReparseData(string aliasPath, out AppExecLinkInfo? info)
    {
        info = null;
        IntPtr handle = CreateFileW(
            aliasPath,
            FileReadAttributes,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint | FileFlagBackupSemantics,
            IntPtr.Zero);

        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            return false;
        }

        try
        {
            byte[] buffer = new byte[16 * 1024];
            if (!DeviceIoControl(handle, FsctlGetReparsePoint, IntPtr.Zero, 0, buffer, (uint)buffer.Length, out uint bytesReturned, IntPtr.Zero))
            {
                return false;
            }

            return TryParseAppExecLinkBuffer(buffer, unchecked((int)bytesReturned), out info);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool HasReparsePointInDirectoryChain(string dirPath)
    {
        try
        {
            var dir = new DirectoryInfo(dirPath);
            while (dir is not null)
            {
                if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
                dir = dir.Parent;
            }
            return false;
        }
        catch
        {
            return true; // Fail closed
        }
    }

    private static bool VerifyMicrosoftAuthenticodeSignature(string filePath)
    {
        IntPtr filePathPtr = IntPtr.Zero;
        IntPtr fileInfoPtr = IntPtr.Zero;
        try
        {
            filePathPtr = Marshal.StringToCoTaskMemUni(filePath);
            var fileInfo = new WinTrustFileInfo
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                pcwszFilePath = filePathPtr,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };
            fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

            var trustData = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = 2, // WTD_UI_NONE
                fdwRevocationChecks = 0, // WTD_REVOKE_NONE (offline-safe local trust validation)
                dwUnionChoice = 1, // WTD_CHOICE_FILE
                pFile = fileInfoPtr,
                dwStateAction = 1, // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x00001000 // WTD_CACHE_ONLY_URL_RETRIEVAL
            };

            uint status = WinVerifyTrust(IntPtr.Zero, WinTrustActionGenericVerifyV2, ref trustData);

            // Release WinTrust state handle cleanly.
            trustData.dwStateAction = 2; // WTD_STATEACTION_CLOSE
            _ = WinVerifyTrust(IntPtr.Zero, WinTrustActionGenericVerifyV2, ref trustData);

            if (status != 0)
            {
                return false;
            }

#pragma warning disable SYSLIB0057 // X509CertificateLoader does not parse PE Authenticode signatures; WinVerifyTrust validated trust above.
            using X509Certificate cert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
            string subject = cert.Subject ?? string.Empty;
            return subject.Contains("CN=Microsoft Corporation", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (fileInfoPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fileInfoPtr);
            if (filePathPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(filePathPtr);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid pgActionID, ref WinTrustData pWVTData);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        [Out] byte[] lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    public CommandExecutionOutput RunProcess(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        try
        {
            // Re-verify executable provenance right before execution to eliminate TOCTOU alias/path swaps.
            string expectedPowerShell = Path.GetFullPath(
                Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"));
            string fullExe = Path.GetFullPath(executablePath);

            if (!fullExe.Equals(expectedPowerShell, StringComparison.OrdinalIgnoreCase))
            {
                string expectedAlias = Path.GetFullPath(GetExpectedWinGetAliasPath());
                if (!fullExe.Equals(expectedAlias, StringComparison.OrdinalIgnoreCase)
                    || !TryVerifyWinGetAppExecLinkBinding(fullExe, out _, out _))
                {
                    return new CommandExecutionOutput(
                        false,
                        -1,
                        string.Empty,
                        string.Empty,
                        "WinGet execution blocked: App Execution Alias is no longer bound to a verified Microsoft-signed App Installer package.");
                }
            }
            var psi = new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };

            foreach (string arg in arguments)
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return new CommandExecutionOutput(false, -1, string.Empty, string.Empty, $"Failed to start {Path.GetFileName(executablePath)}.");
            }

            Task<string> outTask = ReadBoundedAsync(proc.StandardOutput, MaxCapturedChars);
            Task<string> errTask = ReadBoundedAsync(proc.StandardError, MaxCapturedChars);

            bool exited = proc.WaitForExit((int)Math.Min(int.MaxValue, timeout.TotalMilliseconds));
            if (!exited)
            {
                // Mandatory safety guardrail: NEVER forcibly terminate an active installer or Defender process!
                return new CommandExecutionOutput(
                    true,
                    -1,
                    string.Empty,
                    string.Empty,
                    $"Process '{Path.GetFileName(executablePath)}' exceeded the {timeout.TotalMinutes:F0}-minute wait window and was NOT forcibly terminated; check Windows directly for completion.");
            }

            string stdout = outTask.GetAwaiter().GetResult();
            string stderr = errTask.GetAwaiter().GetResult();
            return new CommandExecutionOutput(true, proc.ExitCode, stdout, stderr);
        }
        catch (Exception ex)
        {
            return new CommandExecutionOutput(false, -1, string.Empty, string.Empty, ex.Message);
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder();
        char[] buf = new char[2048];
        while (true)
        {
            int n = await reader.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false);
            if (n <= 0) break;
            if (sb.Length < maxChars)
            {
                sb.Append(buf, 0, Math.Min(n, maxChars - sb.Length));
            }
        }
        return sb.ToString();
    }
}

/// <summary>
/// Coordinates controlled Microsoft Defender actions (Update-MpSignature, Start-MpScan -ScanType QuickScan)
/// and strictly standard-user WinGet software update discovery & sequential installation.
/// </summary>
public sealed class SecurityUpdateService : ISecurityUpdateService
{
    private const int MaxStoredRecentResults = 50;
    private const int MaxRawOutputExcerptChars = 12_000;

    private readonly IDefenderStatusProvider _defenderProvider;
    private readonly IElevatedDiagnosticsClient _elevatedClient;
    private readonly IPersistenceStore? _persistenceStore;
    private readonly IActivityEventSink? _activitySink;
    private readonly INotificationService? _notificationService;
    private readonly ISecurityCommandRunner _runner;

    private readonly object _stateLock = new();
    private readonly List<SecurityOperationResult> _recentResults = new();

    private DefenderStatus? _latestDefenderStatus;
    private WinGetCapabilityInfo _winGetCapability = new(false, null, null, Array.Empty<string>(), "Not probed yet.");
    private WinGetDiscoveryResult? _latestWinGetDiscovery;
    private SecurityOperationProgress _progress = IdleProgress();
    private bool _disposed;

    public SecurityUpdateService(
        IDefenderStatusProvider defenderProvider,
        IElevatedDiagnosticsClient elevatedClient,
        IPersistenceStore? persistenceStore = null,
        IActivityEventSink? activitySink = null,
        ISecurityCommandRunner? commandRunner = null,
        INotificationService? notificationService = null)
    {
        _defenderProvider = defenderProvider ?? throw new ArgumentNullException(nameof(defenderProvider));
        _elevatedClient = elevatedClient ?? throw new ArgumentNullException(nameof(elevatedClient));
        _persistenceStore = persistenceStore;
        _activitySink = activitySink;
        _notificationService = notificationService;
        _runner = commandRunner ?? new WindowsSecurityCommandRunner();

        HydrateFromPersistence();
        ProbeWinGetCapabilityLight();
    }

    public SecurityAndUpdatesStateSnapshot GetStateSnapshot()
    {
        lock (_stateLock)
        {
            return new SecurityAndUpdatesStateSnapshot(
                DefenderStatus: _latestDefenderStatus,
                DefenderAvailability: SecurityUpdateValidator.EvaluateDefenderAvailability(_latestDefenderStatus),
                WinGetCapability: _winGetCapability,
                LatestWinGetDiscovery: _latestWinGetDiscovery,
                Progress: _progress,
                RecentResults: _recentResults.ToList());
        }
    }

    public DefenderStatus RefreshDefenderStatus()
    {
        DefenderStatus status = _defenderProvider.GetDefenderStatus();
        lock (_stateLock)
        {
            _latestDefenderStatus = status;
        }
        return status;
    }

    public WinGetDiscoveryResult DiscoverWinGetUpdates()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        WinGetCapabilityInfo cap = ProbeWinGetCapabilityDetailed();

        if (!cap.IsAvailable || string.IsNullOrWhiteSpace(cap.ExecutablePath))
        {
            var missing = new WinGetDiscoveryResult(
                DiscoveredAtUtc: now,
                Succeeded: false,
                Capability: cap,
                Updates: Array.Empty<WinGetAvailableUpdate>(),
                UnknownVersionCount: 0,
                PinnedOrFilteredCount: 0,
                Summary: cap.UnavailableReason ?? "Windows Package Manager (winget.exe) is not installed or unavailable.",
                ErrorMessage: cap.UnavailableReason);

            lock (_stateLock)
            {
                _winGetCapability = cap;
                _latestWinGetDiscovery = missing;
            }
            return missing;
        }

        // Standard-user read-only update discovery. Respects package pins (no --include-pinned) and does NOT auto-accept agreements.
        CommandExecutionOutput output = _runner.RunProcess(
            cap.ExecutablePath,
            ["upgrade", "--disable-interactivity"],
            TimeSpan.FromSeconds(45));

        if (!output.Started || !string.IsNullOrWhiteSpace(output.LaunchError))
        {
            var fail = new WinGetDiscoveryResult(
                now, false, cap, Array.Empty<WinGetAvailableUpdate>(), 0, 0,
                $"WinGet discovery failed: {output.LaunchError ?? "unable to start winget.exe"}.",
                output.LaunchError);
            lock (_stateLock) { _latestWinGetDiscovery = fail; }
            return fail;
        }

        if (output.ExitCode == WinGetOutputParser.ExitSourceAgreementsNotAccepted)
        {
            var agreementFail = new WinGetDiscoveryResult(
                now, false, cap, Array.Empty<WinGetAvailableUpdate>(), 0, 0,
                "WinGet source agreements have not been accepted yet. Accept them interactively in WinGet first (VERGIL never auto-accepts agreements).",
                "WinGet source agreements required.");
            lock (_stateLock) { _latestWinGetDiscovery = agreementFail; }
            return agreementFail;
        }

        string combined = CombineOutput(output.StdOut, output.StdErr);
        ParsedWinGetUpgradeTable parsed = WinGetOutputParser.ParseUpgradeList(combined);

        if (!parsed.HeaderRecognized && !parsed.ExplicitNoUpdatesFound && output.ExitCode != 0 && output.ExitCode != WinGetOutputParser.ExitUpdateNotApplicable)
        {
            var errRes = new WinGetDiscoveryResult(
                now, false, cap, Array.Empty<WinGetAvailableUpdate>(), parsed.UnknownVersionCount, parsed.PinnedCount,
                $"WinGet returned exit code 0x{unchecked((uint)output.ExitCode):X8} while checking for updates.",
                WinGetOutputParser.CleanTerminalOutput(combined));
            lock (_stateLock) { _latestWinGetDiscovery = errRes; }
            return errRes;
        }

        if (!parsed.HeaderRecognized && !parsed.ExplicitNoUpdatesFound && parsed.Updates.Count == 0)
        {
            var ambiguousRes = new WinGetDiscoveryResult(
                now, false, cap, Array.Empty<WinGetAvailableUpdate>(), parsed.UnknownVersionCount, parsed.PinnedCount,
                "WinGet update output could not be conclusively parsed (localized or unexpected format).",
                "Unable to recognize WinGet upgrade table headers.");
            lock (_stateLock) { _latestWinGetDiscovery = ambiguousRes; }
            return ambiguousRes;
        }

        int selectableCount = parsed.Updates.Count(u => !u.IsAmbiguous);
        string summary = parsed.Updates.Count == 0
            ? "No available software updates were reported by WinGet."
            : $"Found {parsed.Updates.Count} available update(s) ({selectableCount} selectable)"
              + (parsed.UnknownVersionCount > 0 ? $"; {parsed.UnknownVersionCount} package(s) with unknown versions omitted." : ".");

        var result = new WinGetDiscoveryResult(
            DiscoveredAtUtc: now,
            Succeeded: true,
            Capability: cap,
            Updates: parsed.Updates,
            UnknownVersionCount: parsed.UnknownVersionCount,
            PinnedOrFilteredCount: parsed.PinnedCount,
            Summary: summary);

        lock (_stateLock)
        {
            _winGetCapability = cap;
            _latestWinGetDiscovery = result;
        }
        return result;
    }

    public SecurityActionStartResponse StartDefenderAction(string actionId, bool confirmed)
    {
        if (string.IsNullOrWhiteSpace(actionId) || !SecurityActionIds.AllDefenderActions.Contains(actionId))
        {
            return new SecurityActionStartResponse(false, "Microsoft Defender action is not in the VERGIL allowlist.");
        }

        if (!confirmed)
        {
            return new SecurityActionStartResponse(false, "Explicit user confirmation is required before running Microsoft Defender actions.");
        }

        // Mandatory safety check: revalidate live Defender availability and protection state before execution!
        DefenderStatus liveStatus = RefreshDefenderStatus();
        DefenderActionAvailability availability = SecurityUpdateValidator.EvaluateDefenderAvailability(liveStatus);
        bool allowed = actionId == SecurityActionIds.DefenderUpdateSignatures
            ? availability.CanUpdateSignatures
            : availability.CanRunQuickScan;

        if (!allowed)
        {
            return new SecurityActionStartResponse(
                false,
                availability.DisabledReason ?? "Microsoft Defender is not active; VERGIL will not invoke Defender actions.");
        }

        string label = actionId == SecurityActionIds.DefenderUpdateSignatures
            ? "Microsoft Defender Signature Update"
            : "Microsoft Defender Quick Scan";
        SecurityOperationKind kind = actionId == SecurityActionIds.DefenderUpdateSignatures
            ? SecurityOperationKind.DefenderSignatureUpdate
            : SecurityOperationKind.DefenderQuickScan;

        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_progress.IsRunning)
            {
                return new SecurityActionStartResponse(false, "Another security or software update operation is currently running.");
            }

            _progress = new SecurityOperationProgress(
                IsRunning: true,
                ActiveKind: kind,
                ActiveLabel: label,
                CompletedCount: 0,
                TotalCount: 1,
                ProgressPercent: null,
                StatusMessage: $"Starting {label}...",
                StartedAtUtc: DateTimeOffset.UtcNow);
        }

        _ = Task.Run(() => ExecuteDefenderActionAsync(actionId, kind, label));
        return new SecurityActionStartResponse(true, $"Started {label}.");
    }

    public SecurityActionStartResponse StartWinGetUpdates(
        IReadOnlyList<WinGetSelectedPackageRequest> packages,
        bool confirmed)
    {
        if (!confirmed)
        {
            return new SecurityActionStartResponse(false, "Explicit user confirmation is required before installing software updates.");
        }

        if (packages is null || packages.Count == 0 || packages.Count > SecurityUpdateValidator.MaxPackagesPerBatch)
        {
            return new SecurityActionStartResponse(false, $"Select between 1 and {SecurityUpdateValidator.MaxPackagesPerBatch} packages to update.");
        }

        WinGetDiscoveryResult? latestDiscovery;
        WinGetCapabilityInfo cap;
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_progress.IsRunning)
            {
                return new SecurityActionStartResponse(false, "Another security or software update operation is currently running.");
            }
            latestDiscovery = _latestWinGetDiscovery;
            cap = _winGetCapability;
        }

        if (!cap.IsAvailable || string.IsNullOrWhiteSpace(cap.ExecutablePath))
        {
            return new SecurityActionStartResponse(false, "Windows Package Manager (winget.exe) is unavailable.");
        }

        if (latestDiscovery is null || !latestDiscovery.Succeeded)
        {
            return new SecurityActionStartResponse(false, "Run Check for updates first so exact package IDs and target versions can be reviewed and validated.");
        }

        // Revalidate every selected package strictly against both format rules and the reviewed discovery snapshot.
        var validatedBatch = new List<WinGetAvailableUpdate>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (WinGetSelectedPackageRequest req in packages)
        {
            string? validationError = SecurityUpdateValidator.ValidateSelectedPackage(req);
            if (validationError is not null)
            {
                return new SecurityActionStartResponse(false, validationError);
            }

            if (!seenIds.Add(req.PackageId.Trim()))
            {
                continue;
            }

            WinGetAvailableUpdate? discovered = latestDiscovery.Updates.FirstOrDefault(u =>
                u.PackageId.Equals(req.PackageId.Trim(), StringComparison.OrdinalIgnoreCase)
                && u.Source.Equals(req.Source.Trim(), StringComparison.OrdinalIgnoreCase)
                && u.AvailableVersion.Equals(req.TargetVersion.Trim(), StringComparison.Ordinal));

            if (discovered is null)
            {
                return new SecurityActionStartResponse(
                    false,
                    $"Package '{req.PackageId}' ({req.TargetVersion} from '{req.Source}') does not match the reviewed update list. Refresh updates and try again.");
            }

            if (discovered.IsAmbiguous)
            {
                return new SecurityActionStartResponse(
                    false,
                    $"Package '{discovered.PackageId}' is marked ambiguous ({discovered.AmbiguityReason}) and cannot be updated automatically.");
            }

            validatedBatch.Add(discovered);
        }

        if (validatedBatch.Count == 0)
        {
            return new SecurityActionStartResponse(false, "No valid packages were selected.");
        }

        lock (_stateLock)
        {
            if (_progress.IsRunning)
            {
                return new SecurityActionStartResponse(false, "Another security or software update operation is currently running.");
            }

            _progress = new SecurityOperationProgress(
                IsRunning: true,
                ActiveKind: SecurityOperationKind.WinGetPackageUpdate,
                ActiveLabel: $"Updating {validatedBatch.Count} package(s) via WinGet",
                CompletedCount: 0,
                TotalCount: validatedBatch.Count,
                ProgressPercent: 0,
                StatusMessage: $"Starting sequential WinGet update for {validatedBatch.Count} selected package(s)...",
                StartedAtUtc: DateTimeOffset.UtcNow);
        }

        _ = Task.Run(() => ExecuteWinGetBatchAsync(cap.ExecutablePath!, validatedBatch));
        return new SecurityActionStartResponse(true, $"Started sequential WinGet update for {validatedBatch.Count} package(s).");
    }

    private async Task ExecuteDefenderActionAsync(string actionId, SecurityOperationKind kind, string label)
    {
        DateTimeOffset started = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();

        string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        string fixedCommand = actionId == SecurityActionIds.DefenderUpdateSignatures
            ? "Update-MpSignature"
            : "Start-MpScan -ScanType QuickScan";
        string elevatedOp = actionId == SecurityActionIds.DefenderUpdateSignatures
            ? PrivilegedOperations.SecDefenderUpdateSignatures
            : PrivilegedOperations.SecDefenderQuickScan;

        bool usedElevation = false;
        int? exitCode = null;
        string stdOut = string.Empty;
        string stdErr = string.Empty;
        bool accessDenied = false;

        try
        {
            UpdateProgress(0, 1, null, $"Running {fixedCommand} (standard user)...");
            CommandExecutionOutput stdResult = _runner.RunProcess(
                psExe,
                ["-NoProfile", "-NonInteractive", "-InputFormat", "None", "-Command", fixedCommand],
                TimeSpan.FromMinutes(15));

            exitCode = stdResult.ExitCode;
            stdOut = stdResult.StdOut;
            stdErr = stdResult.StdErr;

            if (!stdResult.Started || !string.IsNullOrWhiteSpace(stdResult.LaunchError))
            {
                stdErr = string.IsNullOrWhiteSpace(stdErr) ? (stdResult.LaunchError ?? "Execution error") : stdErr;
            }
            else if (stdResult.ExitCode != 0 && WinGetOutputParser.LooksLikeAccessDenied(stdResult.ExitCode, stdResult.StdOut, stdResult.StdErr))
            {
                // Fall back to Vergil.Elevated ONLY when standard-user execution is denied by Windows Defender ACLs.
                UpdateProgress(0, 1, null, $"{label} requires administrator privileges — requesting Vergil.Elevated...");
                if (!_elevatedClient.EnsureElevatedForDiagnostics(out string? elevErr))
                {
                    accessDenied = true;
                    stdErr = elevErr ?? "Administrative elevation was declined or unavailable.";
                }
                else if (!_elevatedClient.TryStartDiagnosticJob(elevatedOp, null, out var job, out string? startErr) || job is null)
                {
                    exitCode = -1;
                    stdErr = startErr ?? "Vergil.Elevated rejected the Defender operation.";
                }
                else
                {
                    usedElevation = true;
                    UpdateProgress(0, 1, null, $"Running {fixedCommand} via Vergil.Elevated...");
                    while (true)
                    {
                        if (!_elevatedClient.TryPollDiagnosticJob(job.JobId, out var poll, out string? pollErr) || poll is null)
                        {
                            exitCode = -1;
                            stdErr = pollErr ?? "IPC connection to Vergil.Elevated ended during Defender operation.";
                            break;
                        }
                        if (poll.IsCompleted)
                        {
                            exitCode = poll.ExitCode;
                            stdOut = poll.StdOut ?? string.Empty;
                            stdErr = poll.Error ?? poll.StdErr ?? string.Empty;
                            break;
                        }
                        await Task.Delay(500).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            exitCode = -1;
            stdErr = ex.Message;
        }

        sw.Stop();
        DateTimeOffset completed = DateTimeOffset.UtcNow;

        // Refresh Defender status after completion so UI reflects fresh signatures/scan timestamp.
        DefenderStatus refreshed = RefreshDefenderStatus();

        var (status, summary, details) = WinGetOutputParser.ClassifyDefenderCommandResult(
            label,
            exitCode ?? -1,
            stdOut,
            stdErr,
            accessDenied);

        var detailList = details.ToList();
        if (!string.IsNullOrWhiteSpace(refreshed.SignatureVersion))
        {
            detailList.Add($"Current signature version: {refreshed.SignatureVersion}");
        }

        var result = CreateResult(
            kind: kind,
            targetId: actionId,
            displayName: label,
            status: status,
            started: started,
            completed: completed,
            durationMs: sw.ElapsedMilliseconds,
            usedElevation: usedElevation,
            exitCode: exitCode,
            verBefore: null,
            verTarget: null,
            verAfter: refreshed.SignatureVersion,
            restartRequired: false,
            dataSource: usedElevation ? $"Vergil.Elevated ({fixedCommand})" : $"Windows PowerShell ({fixedCommand})",
            summary: summary,
            details: detailList,
            rawOutput: CombineOutput(stdOut, stdErr));

        RecordResult(result);

        lock (_stateLock)
        {
            _progress = new SecurityOperationProgress(
                IsRunning: false,
                ActiveKind: null,
                ActiveLabel: null,
                CompletedCount: 1,
                TotalCount: 1,
                ProgressPercent: status == SecurityOperationStatus.Completed ? 100 : null,
                StatusMessage: summary,
                StartedAtUtc: _progress.StartedAtUtc);
        }
    }

    private void ExecuteWinGetBatchAsync(string winGetExe, IReadOnlyList<WinGetAvailableUpdate> batch)
    {
        int total = batch.Count;
        int completed = 0;
        var batchResults = new List<SecurityOperationResult>(total);
        string finalSummary = string.Empty;

        try
        {
            for (int i = 0; i < total; i++)
            {
                WinGetAvailableUpdate pkg = batch[i];
                int pct = (int)Math.Round((i * 100.0) / total);
                UpdateProgress(
                    i,
                    total,
                    pct,
                    $"Updating {pkg.Name} ({pkg.PackageId} -> {pkg.AvailableVersion}) [{i + 1}/{total}]...");

                DateTimeOffset started = DateTimeOffset.UtcNow;
                var sw = Stopwatch.StartNew();

                // Strictly allowlisted exact-target WinGet arguments under standard user identity.
                // ZERO --all, --force, --silent, -h, --ignore-security-hash, --accept-*-agreements, --manifest, --uninstall-previous, or reboot flags!
                string[] args =
                [
                    "upgrade",
                    "--id", pkg.PackageId,
                    "--exact",
                    "--source", pkg.Source,
                    "--version", pkg.AvailableVersion
                ];

                CommandExecutionOutput output = _runner.RunProcess(winGetExe, args, TimeSpan.FromMinutes(15));
                sw.Stop();
                DateTimeOffset finished = DateTimeOffset.UtcNow;

                ClassifiedWinGetInstallOutcome classified = !output.Started || !string.IsNullOrWhiteSpace(output.LaunchError)
                    ? new ClassifiedWinGetInstallOutcome(
                        SecurityOperationStatus.Failed,
                        false,
                        $"Failed to run WinGet for {pkg.PackageId}: {output.LaunchError ?? "unable to launch winget.exe"}.",
                        [output.LaunchError ?? "Unable to launch winget.exe."])
                    : WinGetOutputParser.ClassifyWinGetUpgradeResult(
                        pkg.PackageId,
                        pkg.AvailableVersion,
                        output.ExitCode,
                        output.StdOut,
                        output.StdErr);

                var res = CreateResult(
                    kind: SecurityOperationKind.WinGetPackageUpdate,
                    targetId: pkg.PackageId,
                    displayName: $"{pkg.Name} ({pkg.PackageId})",
                    status: classified.Status,
                    started: started,
                    completed: finished,
                    durationMs: sw.ElapsedMilliseconds,
                    usedElevation: false, // WinGet ALWAYS runs under standard user; trusted installers request UAC themselves.
                    exitCode: output.Started ? output.ExitCode : null,
                    verBefore: pkg.InstalledVersion,
                    verTarget: pkg.AvailableVersion,
                    verAfter: classified.Status is SecurityOperationStatus.Completed or SecurityOperationStatus.RestartRequired
                        ? pkg.AvailableVersion
                        : pkg.InstalledVersion,
                    restartRequired: classified.RestartRequired,
                    dataSource: $"Windows Package Manager (winget upgrade --id {pkg.PackageId} --exact --source {pkg.Source} --version {pkg.AvailableVersion})",
                    summary: classified.Summary,
                    details: classified.Details,
                    rawOutput: WinGetOutputParser.CleanTerminalOutput(CombineOutput(output.StdOut, output.StdErr)));

                RecordResult(res);
                batchResults.Add(res);
                completed++;
            }

            // Refresh installed/available versions via WinGet discovery after sequential completion.
            UpdateProgress(completed, total, 95, "Refreshing available WinGet updates after installation...");
            try
            {
                _ = DiscoverWinGetUpdates();
            }
            catch
            {
                // Preserve completed batch results even if post-update refresh fails transiently.
            }

            int okCount = batchResults.Count(r => r.Status is SecurityOperationStatus.Completed or SecurityOperationStatus.RestartRequired);
            int restartCount = batchResults.Count(r => r.RestartRequired);
            int failCount = batchResults.Count(r => r.Status == SecurityOperationStatus.Failed);
            int skipCount = batchResults.Count(r => r.Status == SecurityOperationStatus.Skipped);
            int inconclusiveCount = batchResults.Count(r => r.Status == SecurityOperationStatus.Inconclusive);

            finalSummary =
                $"Finished {total} package update(s): {okCount} succeeded"
                + (restartCount > 0 ? $" ({restartCount} require manual restart)" : string.Empty)
                + (skipCount > 0 ? $", {skipCount} skipped" : string.Empty)
                + (inconclusiveCount > 0 ? $", {inconclusiveCount} inconclusive" : string.Empty)
                + (failCount > 0 ? $", {failCount} failed" : string.Empty)
                + ".";
        }
        catch (Exception ex)
        {
            finalSummary = $"WinGet update batch stopped unexpectedly: {ex.Message}";
        }
        finally
        {
            lock (_stateLock)
            {
                _progress = new SecurityOperationProgress(
                    IsRunning: false,
                    ActiveKind: null,
                    ActiveLabel: null,
                    CompletedCount: completed,
                    TotalCount: total,
                    ProgressPercent: batchResults.Count > 0 && batchResults.All(r => r.Status is SecurityOperationStatus.Completed or SecurityOperationStatus.RestartRequired) ? 100 : null,
                    StatusMessage: string.IsNullOrWhiteSpace(finalSummary) ? "WinGet update batch finished." : finalSummary,
                    StartedAtUtc: _progress.StartedAtUtc);
            }
        }
    }

    private void ProbeWinGetCapabilityLight()
    {
        string? exe = _runner.ResolveWinGetExecutable();
        string? pkgVer = exe is not null ? _runner.TryReadInstalledWinGetPackageVersion() : null;
        lock (_stateLock)
        {
            _winGetCapability = exe is not null
                ? new WinGetCapabilityInfo(true, pkgVer, exe, ["winget", "msstore"])
                : new WinGetCapabilityInfo(false, null, null, Array.Empty<string>(), "Verified Microsoft Windows Package Manager (winget.exe) was not detected on this system.");
        }
    }

    private WinGetCapabilityInfo ProbeWinGetCapabilityDetailed()
    {
        lock (_stateLock)
        {
            if (_winGetCapability.IsAvailable
                && !string.IsNullOrWhiteSpace(_winGetCapability.ExecutablePath)
                && !string.IsNullOrWhiteSpace(_winGetCapability.Version))
            {
                return _winGetCapability;
            }
        }

        string? exe = _runner.ResolveWinGetExecutable();
        if (string.IsNullOrWhiteSpace(exe))
        {
            return new WinGetCapabilityInfo(false, null, null, Array.Empty<string>(), "Verified Microsoft Windows Package Manager (winget.exe) was not detected on this system.");
        }

        // Prefer Appx package metadata to avoid spawning redundant --version / source list child processes.
        string? version = _runner.TryReadInstalledWinGetPackageVersion();
        if (string.IsNullOrWhiteSpace(version))
        {
            CommandExecutionOutput verOut = _runner.RunProcess(exe, ["--version"], TimeSpan.FromSeconds(10));
            if (!verOut.Started || verOut.ExitCode != 0)
            {
                return new WinGetCapabilityInfo(false, null, exe, Array.Empty<string>(), $"Unable to query WinGet version: {verOut.LaunchError ?? verOut.StdErr}");
            }
            version = WinGetOutputParser.CleanTerminalOutput(verOut.StdOut).Split('\n').FirstOrDefault()?.Trim() ?? "Unknown";
        }

        return new WinGetCapabilityInfo(true, version, exe, ["winget", "msstore"]);
    }

    private void UpdateProgress(int completedCount, int totalCount, int? pct, string message)
    {
        lock (_stateLock)
        {
            _progress = _progress with
            {
                CompletedCount = completedCount,
                TotalCount = totalCount,
                ProgressPercent = pct,
                StatusMessage = message
            };
        }
    }

    private void RecordResult(SecurityOperationResult result)
    {
        lock (_stateLock)
        {
            _recentResults.Insert(0, result);
            if (_recentResults.Count > MaxStoredRecentResults)
            {
                _recentResults.RemoveRange(MaxStoredRecentResults, _recentResults.Count - MaxStoredRecentResults);
            }
        }

        try
        {
            _persistenceStore?.RecordSecurityUpdateResult(result);
        }
        catch { }

        NotificationSeverity notifSeverity = result.Status switch
        {
            SecurityOperationStatus.Failed => NotificationSeverity.Critical,
            SecurityOperationStatus.RestartRequired or SecurityOperationStatus.Inconclusive or SecurityOperationStatus.PartiallyCompleted => NotificationSeverity.Warning,
            _ => NotificationSeverity.Info
        };
        _notificationService?.NotifyOperationCompleted(
            notificationKey: $"security:{result.OperationKind}:{result.TargetId}",
            titleKey: "notif.op.security.title",
            messageKey: "notif.op.security.completed",
            parameters: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["operation"] = result.DisplayName,
                ["status"] = result.Status.ToString()
            },
            fallbackTitle: $"Security & Updates: {result.DisplayName}",
            fallbackMessage: result.Summary,
            severity: notifSeverity,
            recordActivity: false);

        ActivitySeverity severity = result.Status switch
        {
            SecurityOperationStatus.Failed => ActivitySeverity.Critical,
            SecurityOperationStatus.RestartRequired or SecurityOperationStatus.Inconclusive or SecurityOperationStatus.PartiallyCompleted => ActivitySeverity.Warning,
            _ => ActivitySeverity.Info
        };

        ActivityResult actResult = result.Status switch
        {
            SecurityOperationStatus.Completed => ActivityResult.Success,
            SecurityOperationStatus.RestartRequired or SecurityOperationStatus.Inconclusive or SecurityOperationStatus.PartiallyCompleted => ActivityResult.Warning,
            SecurityOperationStatus.Failed => ActivityResult.Failed,
            _ => ActivityResult.Info
        };

        string eventType = result.OperationKind switch
        {
            SecurityOperationKind.DefenderSignatureUpdate => "defender:signatureUpdate",
            SecurityOperationKind.DefenderQuickScan => "defender:quickScan",
            _ => "winget:packageUpdate"
        };

        try
        {
            _activitySink?.RecordEvent(new ActivityEventCreateRequest(
                ActivityCategory.Security,
                severity,
                eventType,
                $"{result.DisplayName}: {result.Status}",
                result.Summary,
                actResult,
                $"Target={result.TargetId}; ExitCode={result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}; RestartRequired={result.RestartRequired}"));
        }
        catch { }
    }

    private void HydrateFromPersistence()
    {
        if (_persistenceStore is null) return;
        try
        {
            IReadOnlyList<SecurityOperationResult> persisted = _persistenceStore.QueryRecentSecurityUpdateResults(MaxStoredRecentResults);
            lock (_stateLock)
            {
                _recentResults.Clear();
                _recentResults.AddRange(persisted);
            }
        }
        catch { }
    }

    private static SecurityOperationResult CreateResult(
        SecurityOperationKind kind,
        string targetId,
        string displayName,
        SecurityOperationStatus status,
        DateTimeOffset started,
        DateTimeOffset completed,
        long durationMs,
        bool usedElevation,
        int? exitCode,
        string? verBefore,
        string? verTarget,
        string? verAfter,
        bool restartRequired,
        string dataSource,
        string summary,
        IReadOnlyList<string> details,
        string? rawOutput)
    {
        string? excerpt = null;
        if (!string.IsNullOrWhiteSpace(rawOutput))
        {
            string normalized = DiagnosticOutputClassifier.NormalizeConsoleOutput(rawOutput);
            excerpt = normalized.Length > MaxRawOutputExcerptChars
                ? normalized[..MaxRawOutputExcerptChars] + "\n...[truncated]"
                : normalized;
        }

        return new SecurityOperationResult(
            Id: 0,
            OperationKind: kind,
            TargetId: targetId,
            DisplayName: displayName,
            Status: status,
            StartedAtUtc: started,
            CompletedAtUtc: completed,
            DurationMs: durationMs,
            UsedElevation: usedElevation,
            ExitCode: exitCode,
            InstalledVersionBefore: verBefore,
            TargetVersion: verTarget,
            InstalledVersionAfter: verAfter,
            RestartRequired: restartRequired,
            DataSource: dataSource,
            Summary: summary,
            Details: details,
            RawOutputExcerpt: excerpt);
    }

    private static string CombineOutput(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(b)) return a ?? string.Empty;
        if (string.IsNullOrWhiteSpace(a)) return b;
        return a.TrimEnd() + "\n" + b.TrimStart();
    }

    private static SecurityOperationProgress IdleProgress() => new(
        IsRunning: false,
        ActiveKind: null,
        ActiveLabel: null,
        CompletedCount: 0,
        TotalCount: 0,
        ProgressPercent: null,
        StatusMessage: "Ready. Refresh Defender status or check for WinGet updates manually.",
        StartedAtUtc: null);

    public void Dispose()
    {
        lock (_stateLock)
        {
            _disposed = true;
        }
    }
}
