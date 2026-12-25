using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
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
    string? LaunchError = null,
    bool TimedOut = false,
    bool CommunicationFailed = false,
    int? ProcessId = null,
    long? ProcessCreationTime100ns = null,
    DateTimeOffset? ProcessCreationTimeUtc = null,
    IReadOnlyList<TrackedUpdateProcessIdentity>? ActiveDescendants = null,
    string? ExecutedImagePath = null,
    bool LaunchUncertain = false,
    bool HasUnverifiableDescendant = false,
    bool ProcessTreeObservationIncomplete = false,
    bool OutputObservationFailed = false,
    string? ObservationFailureDetail = null);

public interface ISecurityCommandRunner
{
    string? ResolveWinGetExecutable();
    string? TryReadInstalledWinGetPackageVersion() => null;

    WinGetTrustedIdentityResult ResolveTrustedWinGetIdentity()
    {
        string? exe = ResolveWinGetExecutable();
        string? ver = exe is not null ? TryReadInstalledWinGetPackageVersion() : null;
        return !string.IsNullOrWhiteSpace(exe)
            ? new WinGetTrustedIdentityResult(
                IsTrusted: true,
                VerifiedExecutablePath: exe,
                PackageFullName: null,
                PackageFamilyName: WinGetIdentityResolver.ExpectedPackageFamilyName,
                PackageVersion: ver,
                SignatureStatus: WinGetSignatureValidationStatus.ValidOfflineOnly,
                RevocationCheckedOnline: false,
                TrustSummary: "Injected WinGet command runner.")
            : new WinGetTrustedIdentityResult(
                IsTrusted: false,
                VerifiedExecutablePath: null,
                PackageFullName: null,
                PackageFamilyName: null,
                PackageVersion: null,
                SignatureStatus: WinGetSignatureValidationStatus.InvalidOrUntrusted,
                RevocationCheckedOnline: false,
                TrustSummary: "WinGet unavailable.",
                RejectionReason: "Verified Microsoft Windows Package Manager (winget.exe) was not detected on this system.");
    }

    CommandExecutionOutput RunProcess(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout);

    CommandExecutionOutput RunProcessWithTracking(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        Action<int, long, DateTimeOffset>? onProcessStarted = null) =>
        RunProcess(executablePath, arguments, timeout);

    CommandExecutionOutput RunProcessWithTracking(
        string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout,
        Action<int, long, DateTimeOffset>? onProcessStarted,
        Action<IReadOnlyList<TrackedUpdateProcessIdentity>, bool>? onProcessObservation) =>
        RunProcessWithTracking(executablePath, arguments, timeout, onProcessStarted);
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
    private static readonly TimeSpan PostExitStreamDrainWindow = TimeSpan.FromSeconds(3);

    private readonly IWinGetIdentityResolver _identityResolver;
    private readonly IUpdateProcessInspector _processInspector;
    private readonly bool _allowInertTestExecutable;
    private readonly TimeSpan _postExitStreamDrainWindow;

    // Narrowly scoped internal failure-injection hooks for R-011C-01 / R-011C-02 tests only (always null in production).
    private readonly Action? _beforeDispatchHook;
    private readonly Func<ProcessStartInfo, Process?>? _startProcessOverride;
    private readonly Action<Process>? _afterProcessCreatedBeforeIdentityHook;
    private readonly Func<IntPtr, (bool Succeeded, long Creation100ns, DateTimeOffset CreationUtc)>? _readCreationTimeOverride;
    private readonly Func<StreamReader, int, Task<string>>? _readStreamOverride;

    internal sealed record AppExecLinkInfo(
        uint ReparseTag,
        uint Version,
        string PackageFamilyName,
        string AppUserModelId,
        string TargetExecutablePath);

    public WindowsSecurityCommandRunner(
        IWinGetIdentityResolver? identityResolver = null,
        IUpdateProcessInspector? processInspector = null,
        bool allowInertTestExecutable = false,
        Action? beforeDispatchHook = null,
        Func<ProcessStartInfo, Process?>? startProcessOverride = null,
        Action<Process>? afterProcessCreatedBeforeIdentityHook = null,
        Func<IntPtr, (bool Succeeded, long Creation100ns, DateTimeOffset CreationUtc)>? readCreationTimeOverride = null,
        Func<StreamReader, int, Task<string>>? readStreamOverride = null,
        TimeSpan? postExitStreamDrainWindow = null)
    {
        _identityResolver = identityResolver ?? new WinGetIdentityResolver();
        _processInspector = processInspector ?? new WindowsUpdateProcessInspector();
        _allowInertTestExecutable = allowInertTestExecutable;
        _beforeDispatchHook = beforeDispatchHook;
        _startProcessOverride = startProcessOverride;
        _afterProcessCreatedBeforeIdentityHook = afterProcessCreatedBeforeIdentityHook;
        _readCreationTimeOverride = readCreationTimeOverride;
        _readStreamOverride = readStreamOverride;
        _postExitStreamDrainWindow = postExitStreamDrainWindow.HasValue && postExitStreamDrainWindow.Value > TimeSpan.Zero
            ? postExitStreamDrainWindow.Value
            : PostExitStreamDrainWindow;
    }

    /// <summary>
    /// Resolves and verifies WinGet via OS-registered MSIX package identity
    /// (Microsoft.DesktopAppInstaller_8wekyb3d8bbwe), Authenticode signature, structured
    /// Microsoft publisher RDN identity, and App Execution Alias consistency (V-17).
    /// Returns the EXACT verified %ProgramFiles%\WindowsApps\...\winget.exe path for execution.
    /// </summary>
    public WinGetTrustedIdentityResult ResolveTrustedWinGetIdentity() =>
        _identityResolver.ResolveAndVerify();

    public string? ResolveWinGetExecutable()
    {
        try
        {
            WinGetTrustedIdentityResult identity = _identityResolver.ResolveAndVerify();
            return identity.IsTrusted ? identity.VerifiedExecutablePath : null;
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
            WinGetTrustedIdentityResult identity = _identityResolver.ResolveAndVerify();
            return identity.IsTrusted ? identity.PackageVersion : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Verifies that <paramref name="aliasPath"/> is a genuine 0-byte Windows App Execution Alias
    /// (IO_REPARSE_TAG_APPEXECLINK) whose reparse payload binds directly to
    /// Microsoft.DesktopAppInstaller_8wekyb3d8bbwe!winget under %ProgramFiles%\WindowsApps,
    /// and that the exact bound target winget.exe passes Authenticode + structured Microsoft
    /// Corporation X.500 RDN publisher verification (V-17).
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

            var verifier = new WindowsAuthenticodeSignatureVerifier();
            WinGetSignatureInspectionResult sig = verifier.VerifyExecutableSignature(verifiedTarget);
            if (sig.Status is not (WinGetSignatureValidationStatus.ValidOfflineOnly or WinGetSignatureValidationStatus.ValidWithCachedRevocation)
                || !sig.IsMicrosoftPublisherVerified)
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

        return WinGetIdentityResolver.TryValidateProtectedWindowsAppsExecutablePath(
            link.TargetExecutablePath,
            programFilesDir,
            out canonicalTargetExe,
            out packageVersion);
    }

    internal static bool TryReadAppExecLinkReparseData(string aliasPath, out AppExecLinkInfo? info)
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

    public CommandExecutionOutput RunProcess(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout) =>
        RunProcessWithTracking(executablePath, arguments, timeout, onProcessStarted: null);

    public CommandExecutionOutput RunProcessWithTracking(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        Action<int, long, DateTimeOffset>? onProcessStarted = null) =>
        RunProcessWithTracking(executablePath, arguments, timeout, onProcessStarted, null);

    public CommandExecutionOutput RunProcessWithTracking(
        string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout,
        Action<int, long, DateTimeOffset>? onProcessStarted,
        Action<IReadOnlyList<TrackedUpdateProcessIdentity>, bool>? onProcessObservation)
    {
        // Stage A: Strictly pre-dispatch validation & trust verification.
        // Any failure or exception here occurs BEFORE Process.Start and is a confirmed pre-dispatch launch failure.
        string fullExe;
        ProcessStartInfo psi;
        try
        {
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                return new CommandExecutionOutput(false, -1, string.Empty, string.Empty, "Executable path cannot be empty.");
            }

            string expectedPowerShell = Path.GetFullPath(
                Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"));
            fullExe = Path.GetFullPath(executablePath);

            // V-17: Re-verify trusted executable provenance right before launch and execute the
            // EXACT verified protected target binary (never the mutable user-writable alias or PATH).
            if (!_allowInertTestExecutable && !fullExe.Equals(expectedPowerShell, StringComparison.OrdinalIgnoreCase))
            {
                WinGetTrustedIdentityResult identity = _identityResolver.ResolveAndVerify();
                if (!identity.IsTrusted
                    || string.IsNullOrWhiteSpace(identity.VerifiedExecutablePath)
                    || !fullExe.Equals(Path.GetFullPath(identity.VerifiedExecutablePath), StringComparison.OrdinalIgnoreCase))
                {
                    return new CommandExecutionOutput(
                        false,
                        -1,
                        string.Empty,
                        string.Empty,
                        $"WinGet execution blocked: {identity.RejectionReason ?? "target executable does not match the verified Microsoft App Installer identity."}");
                }
            }

            psi = new ProcessStartInfo
            {
                FileName = fullExe,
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

            _beforeDispatchHook?.Invoke();
        }
        catch (Exception ex)
        {
            return new CommandExecutionOutput(
                Started: false,
                ExitCode: -1,
                StdOut: string.Empty,
                StdErr: string.Empty,
                LaunchError: $"Pre-dispatch validation failed before process launch: {ex.Message}",
                LaunchUncertain: false);
        }

        // Stage B: Dispatch boundary (Process.Start).
        // Only a null Process or Win32Exception from CreateProcessW establishes confirmed launch failure.
        // Any other unexpected exception at this boundary is treated conservatively as LaunchUncertain.
        Process? proc;
        try
        {
            proc = _startProcessOverride is not null
                ? _startProcessOverride(psi)
                : Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception wex)
        {
            return new CommandExecutionOutput(
                Started: false,
                ExitCode: -1,
                StdOut: string.Empty,
                StdErr: string.Empty,
                LaunchError: $"Failed to launch {Path.GetFileName(fullExe)} (Win32 error {wex.NativeErrorCode}): {wex.Message}",
                LaunchUncertain: false);
        }
        catch (Exception ex)
        {
            return new CommandExecutionOutput(
                Started: false,
                ExitCode: -1,
                StdOut: string.Empty,
                StdErr: string.Empty,
                LaunchError: $"Uncertain exception at process dispatch boundary for {Path.GetFileName(fullExe)}: {ex.Message}",
                CommunicationFailed: true,
                ExecutedImagePath: fullExe,
                LaunchUncertain: true,
                ProcessTreeObservationIncomplete: true,
                ObservationFailureDetail: ex.Message);
        }

        if (proc is null)
        {
            return new CommandExecutionOutput(
                Started: false,
                ExitCode: -1,
                StdOut: string.Empty,
                StdErr: string.Empty,
                LaunchError: $"Failed to start {Path.GetFileName(fullExe)}.",
                LaunchUncertain: false);
        }

        // Stage C: Post-dispatch execution tracking.
        // The OS process HAS BEEN CREATED (Started = true).
        // R-011C-01: NO exception below this line may ever return Started = false or classify as ConfirmedLaunchFailure,
        // and we NEVER forcibly terminate the process or its descendants.
        int? pid = null;
        long? creation100ns = null;
        DateTimeOffset? creationUtc = null;
        var observedDescendants = new Dictionary<(int Pid, long CreationTime100ns), TrackedUpdateProcessIdentity>();
        bool hasUnverifiableDescendant = false;
        bool processTreeObservationIncomplete = false;
        bool outputObservationFailed = false;
        var observationIssues = new List<string>();

        void Sample()
        {
            int before = observedDescendants.Count;
            bool incompleteBefore = processTreeObservationIncomplete || hasUnverifiableDescendant;
            SampleDescendantsInto(pid!.Value, creation100ns!.Value, observedDescendants, ref hasUnverifiableDescendant,
                ref processTreeObservationIncomplete, observationIssues);
            bool incomplete = processTreeObservationIncomplete || hasUnverifiableDescendant;
            if (before != observedDescendants.Count || incompleteBefore != incomplete)
                onProcessObservation?.Invoke(observedDescendants.Values.ToArray(), incomplete);
        }

        using (proc)
        {
            try
            {
                _afterProcessCreatedBeforeIdentityHook?.Invoke(proc);

                pid = proc.Id;
                try
                {
                    bool readOk;
                    long c100;
                    DateTimeOffset cUtc;
                    if (_readCreationTimeOverride is not null)
                    {
                        (readOk, c100, cUtc) = _readCreationTimeOverride(proc.Handle);
                    }
                    else
                    {
                        readOk = WindowsUpdateProcessInspector.TryReadProcessCreationTime(proc.Handle, out c100, out cUtc);
                    }

                    if (readOk && c100 > 0)
                    {
                        creation100ns = c100;
                        creationUtc = cUtc;
                    }
                    else
                    {
                        processTreeObservationIncomplete = true;
                        observationIssues.Add($"Unable to capture 100ns creation time for PID {pid.Value}; process-tree observation is incomplete.");
                    }
                }
                catch (Exception ex)
                {
                    processTreeObservationIncomplete = true;
                    observationIssues.Add($"Exception capturing process creation time for PID {pid.Value}: {ex.Message}");
                }

                if (processTreeObservationIncomplete) onProcessObservation?.Invoke([], true);

                if (creation100ns.HasValue && creationUtc.HasValue && onProcessStarted is not null)
                {
                    try
                    {
                        onProcessStarted.Invoke(pid.Value, creation100ns.Value, creationUtc.Value);
                    }
                    catch (Exception cbEx)
                    {
                        // R-011C-01: Propagate process-start callback failure explicitly without killing the process!
                        Sample();
                        observationIssues.Add($"Process-start callback failed after PID {pid.Value} started: {cbEx.Message}");
                        return new CommandExecutionOutput(
                            Started: true,
                            ExitCode: -1,
                            StdOut: string.Empty,
                            StdErr: string.Empty,
                            LaunchError: $"Post-dispatch process-start callback failed after PID {pid.Value} started: {cbEx.Message}",
                            TimedOut: false,
                            CommunicationFailed: true,
                            ProcessId: pid,
                            ProcessCreationTime100ns: creation100ns,
                            ProcessCreationTimeUtc: creationUtc,
                            ActiveDescendants: observedDescendants.Values.ToList(),
                            ExecutedImagePath: fullExe,
                            LaunchUncertain: false,
                            HasUnverifiableDescendant: hasUnverifiableDescendant,
                            ProcessTreeObservationIncomplete: true,
                            OutputObservationFailed: true,
                            ObservationFailureDetail: string.Join(" ", observationIssues));
                    }
                }

                Func<StreamReader, int, Task<string>> streamReaderFunc = _readStreamOverride ?? ReadBoundedAsync;
                Task<string> outTask = streamReaderFunc(proc.StandardOutput, MaxCapturedChars);
                Task<string> errTask = streamReaderFunc(proc.StandardError, MaxCapturedChars);

                var waitStopwatch = Stopwatch.StartNew();
                int totalWaitMs = (int)Math.Min(int.MaxValue, Math.Max(1, timeout.TotalMilliseconds));
                bool exited = false;

                while (true)
                {
                    int remainingMs = totalWaitMs - (int)Math.Min(int.MaxValue, waitStopwatch.ElapsedMilliseconds);
                    if (remainingMs <= 0)
                    {
                        exited = proc.HasExited;
                        break;
                    }

                    int sliceMs = Math.Min(remainingMs, 250);
                    if (proc.WaitForExit(sliceMs))
                    {
                        exited = true;
                        break;
                    }

                    if (pid.HasValue && creation100ns.HasValue)
                    {
                        Sample();
                    }
                }

                if (!exited)
                {
                    // Mandatory safety guardrail (V-10): NEVER forcibly terminate WinGet or its installer descendants!
                    if (pid.HasValue && creation100ns.HasValue)
                    {
                        Sample();
                    }
                    else
                    {
                        processTreeObservationIncomplete = true;
                    }

                    return new CommandExecutionOutput(
                        Started: true,
                        ExitCode: -1,
                        StdOut: string.Empty,
                        StdErr: string.Empty,
                        LaunchError: $"Process '{Path.GetFileName(fullExe)}' (PID {pid}) exceeded the wait window and was NOT forcibly terminated; operation remains PendingReconciliation.",
                        TimedOut: true,
                        CommunicationFailed: false,
                        ProcessId: pid,
                        ProcessCreationTime100ns: creation100ns,
                        ProcessCreationTimeUtc: creationUtc,
                        ActiveDescendants: observedDescendants.Values.ToList(),
                        ExecutedImagePath: fullExe,
                        LaunchUncertain: false,
                        HasUnverifiableDescendant: hasUnverifiableDescendant,
                        ProcessTreeObservationIncomplete: processTreeObservationIncomplete,
                        OutputObservationFailed: false,
                        ObservationFailureDetail: observationIssues.Count > 0 ? string.Join(" ", observationIssues) : null);
                }

                // Re-check any previously observed or newly spawned descendants right after the launcher exits.
                var stillActiveDescendants = new Dictionary<(int Pid, long CreationTime100ns), TrackedUpdateProcessIdentity>();
                if (pid.HasValue && creation100ns.HasValue)
                {
                    UpdateProcessInspectionResult postExitTree = _processInspector.InspectProcessTree(
                        pid.Value,
                        creation100ns.Value,
                        Path.GetFileName(fullExe),
                        observedDescendants.Values.ToList());

                    if (postExitTree.ActiveDescendants is { Count: > 0 })
                    {
                        foreach (TrackedUpdateProcessIdentity child in postExitTree.ActiveDescendants)
                        {
                            stillActiveDescendants[(child.ProcessId, child.CreationTime100ns)] = child;
                        }
                    }

                    // R-011C-02: Consistently propagate HasUnverifiableDescendant AND ProcessTreeObservationIncomplete!
                    if (postExitTree.HasUnverifiableDescendant)
                    {
                        hasUnverifiableDescendant = true;
                        observationIssues.Add(postExitTree.Detail ?? "Unverifiable descendant detected after launcher exit.");
                    }

                    if (postExitTree.ProcessTreeObservationIncomplete || postExitTree.RootStatus == UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable)
                    {
                        processTreeObservationIncomplete = true;
                        observationIssues.Add(postExitTree.Detail ?? "Post-exit process-tree inspection was incomplete.");
                    }
                }
                else
                {
                    processTreeObservationIncomplete = true;
                    observationIssues.Add("Post-exit descendant inspection could not run because root process creation time was not captured.");
                }

                if (stillActiveDescendants.Count > 0 || processTreeObservationIncomplete || hasUnverifiableDescendant)
                    onProcessObservation?.Invoke(stillActiveDescendants.Values.ToArray(), processTreeObservationIncomplete || hasUnverifiableDescendant);

                // R-011C-02: Bounded stream drain preserving any timeout or read failure explicitly!
                var (stdout, stdoutFailed, stdoutErr) = WaitStreamBounded(outTask, _postExitStreamDrainWindow, "stdout");
                var (stderr, stderrFailed, stderrErr) = WaitStreamBounded(errTask, _postExitStreamDrainWindow, "stderr");

                if (stdoutFailed)
                {
                    outputObservationFailed = true;
                    observationIssues.Add(stdoutErr ?? "stdout collection failed or timed out.");
                }

                if (stderrFailed)
                {
                    outputObservationFailed = true;
                    observationIssues.Add(stderrErr ?? "stderr collection failed or timed out.");
                }

                return new CommandExecutionOutput(
                    Started: true,
                    ExitCode: proc.ExitCode,
                    StdOut: stdout,
                    StdErr: stderr,
                    LaunchError: outputObservationFailed
                        ? $"Redirected output observation failed after {Path.GetFileName(fullExe)} exited: {string.Join(" ", observationIssues)}"
                        : null,
                    TimedOut: false,
                    CommunicationFailed: false,
                    ProcessId: pid,
                    ProcessCreationTime100ns: creation100ns,
                    ProcessCreationTimeUtc: creationUtc,
                    ActiveDescendants: stillActiveDescendants.Values.ToList(),
                    ExecutedImagePath: fullExe,
                    LaunchUncertain: false,
                    HasUnverifiableDescendant: hasUnverifiableDescendant,
                    ProcessTreeObservationIncomplete: processTreeObservationIncomplete,
                    OutputObservationFailed: outputObservationFailed,
                    ObservationFailureDetail: observationIssues.Count > 0 ? string.Join(" ", observationIssues) : null);
            }
            catch (Exception ex)
            {
                // R-011C-01: Post-dispatch exception MUST preserve Started = true, CommunicationFailed = true,
                // all captured PID/creationTime/descendant evidence, and NEVER terminate the process!
                if (pid.HasValue && creation100ns.HasValue)
                {
                    try
                    {
                        Sample();
                    }
                    catch
                    {
                        processTreeObservationIncomplete = true;
                    }
                }
                else
                {
                    processTreeObservationIncomplete = true;
                }

                observationIssues.Add($"Post-dispatch runner exception: {ex.Message}");
                return new CommandExecutionOutput(
                    Started: true,
                    ExitCode: -1,
                    StdOut: string.Empty,
                    StdErr: string.Empty,
                    LaunchError: $"Post-dispatch tracking/observation failure for '{Path.GetFileName(fullExe)}': {ex.Message}",
                    TimedOut: false,
                    CommunicationFailed: true,
                    ProcessId: pid,
                    ProcessCreationTime100ns: creation100ns,
                    ProcessCreationTimeUtc: creationUtc,
                    ActiveDescendants: observedDescendants.Values.ToList(),
                    ExecutedImagePath: fullExe,
                    LaunchUncertain: false,
                    HasUnverifiableDescendant: hasUnverifiableDescendant,
                    ProcessTreeObservationIncomplete: true,
                    OutputObservationFailed: true,
                    ObservationFailureDetail: string.Join(" ", observationIssues));
            }
        }
    }

    private void SampleDescendantsInto(
        int rootPid,
        long rootCreation100ns,
        Dictionary<(int Pid, long CreationTime100ns), TrackedUpdateProcessIdentity> observedDescendants,
        ref bool hasUnverifiableDescendant,
        ref bool processTreeObservationIncomplete,
        List<string> observationIssues)
    {
        var discovered = _processInspector.InspectProcessTree(rootPid, rootCreation100ns, null, observedDescendants.Values.ToArray());
        foreach (TrackedUpdateProcessIdentity child in discovered.ActiveDescendants ?? [])
        {
            observedDescendants[(child.ProcessId, child.CreationTime100ns)] = child;
        }
        if (discovered.HasUnverifiableDescendant)
        {
            hasUnverifiableDescendant = true;
        }
        if (discovered.ProcessTreeObservationIncomplete || discovered.RootStatus == UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable)
        {
            processTreeObservationIncomplete = true;
        }
        if (!string.IsNullOrWhiteSpace(discovered.Detail) && !observationIssues.Contains(discovered.Detail))
        {
            observationIssues.Add(discovered.Detail);
        }
    }

    private static (string Content, bool Failed, string? Error) WaitStreamBounded(
        Task<string> streamTask,
        TimeSpan waitWindow,
        string streamName)
    {
        try
        {
            if (streamTask.Wait(waitWindow))
            {
                return (streamTask.GetAwaiter().GetResult(), false, null);
            }

            return (string.Empty, true, $"Timed out draining {streamName} within {waitWindow.TotalMilliseconds:F0} ms (an outliving child process may still hold the inherited pipe handle).");
        }
        catch (AggregateException aex)
        {
            Exception inner = aex.Flatten().InnerExceptions.FirstOrDefault() ?? aex;
            return (string.Empty, true, $"Failed reading {streamName}: {inner.Message}");
        }
        catch (Exception ex)
        {
            return (string.Empty, true, $"Failed reading {streamName}: {ex.Message}");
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
}

/// <summary>
/// Coordinates controlled Microsoft Defender actions (Update-MpSignature, Start-MpScan -ScanType QuickScan)
/// and strictly standard-user WinGet software update discovery, sequential execution, trusted identity
/// verification (V-17), conservative Defender classification (V-18), and durable timeout/restart
/// reconciliation (V-10).
/// </summary>
public sealed class SecurityUpdateService : ISecurityUpdateService
{
    private const int MaxStoredRecentResults = 50;
    private const string RecoveryDataSource = "VERGIL Interrupted Update Recovery";
    private const int MaxRawOutputExcerptChars = 12_000;
    public static readonly TimeSpan DefaultWinGetOperationTimeout = TimeSpan.FromMinutes(15);

    private readonly IDefenderStatusProvider _defenderProvider;
    private readonly IElevatedDiagnosticsClient _elevatedClient;
    private readonly IPersistenceStore? _persistenceStore;
    private readonly IActivityEventSink? _activitySink;
    private readonly INotificationService? _notificationService;
    private readonly ISecurityCommandRunner _runner;
    private readonly IUpdateProcessInspector _processInspector;
    private readonly IWinGetPackageVersionProvider _packageVersionProvider;
    private readonly ISoftwareUpdateCoordinator _updateCoordinator;
    private readonly IPrivilegedMutationAuthorizer? _mutationAuthorizer;
    private readonly IWindowsBootSessionProvider _bootSessionProvider;
    private readonly TimeSpan _winGetOperationTimeout;
    private readonly bool _requireDurableUpdatePersistence;

    private readonly object _stateLock = new();
    private readonly object _reconciliationSync = new();
    private readonly List<SecurityOperationResult> _recentResults = new();
    private readonly List<DurableSoftwareUpdateOperationRecord> _outcomes = new();
    private bool _outcomesUnavailable;
    private readonly List<DurableSoftwareUpdateOperationRecord> _unresolvedUpdateOperations = new();
    private readonly HashSet<string> _activeUpdateInstanceIds = new(StringComparer.Ordinal);

    private DefenderStatus? _latestDefenderStatus;
    private WinGetCapabilityInfo _winGetCapability = new(
        false, null, null, Array.Empty<string>(), "Not probed yet.",
        DirectExecutionWithheld: false);
    private WinGetDiscoveryResult? _latestWinGetDiscovery;
    private Task _defenderTask = Task.CompletedTask;
    private SecurityOperationProgress _progress = IdleProgress();
    private string? _backlogReadError;
    private bool _disposed;

    public SecurityUpdateService(
        IDefenderStatusProvider defenderProvider,
        IElevatedDiagnosticsClient elevatedClient,
        IPersistenceStore? persistenceStore = null,
        IActivityEventSink? activitySink = null,
        ISecurityCommandRunner? commandRunner = null,
        INotificationService? notificationService = null,
        IUpdateProcessInspector? processInspector = null,
        IWinGetPackageVersionProvider? packageVersionProvider = null,
        ISoftwareUpdateCoordinator? updateCoordinator = null,
        TimeSpan? winGetOperationTimeout = null,
        bool requireDurableUpdatePersistence = false,
        IPrivilegedMutationAuthorizer? mutationAuthorizer = null,
        IWindowsBootSessionProvider? bootSessionProvider = null)
    {
        _defenderProvider = defenderProvider ?? throw new ArgumentNullException(nameof(defenderProvider));
        _elevatedClient = elevatedClient ?? throw new ArgumentNullException(nameof(elevatedClient));
        _persistenceStore = persistenceStore;
        _activitySink = activitySink;
        _notificationService = notificationService;
        _processInspector = processInspector ?? new WindowsUpdateProcessInspector();
        _runner = commandRunner ?? new WindowsSecurityCommandRunner(processInspector: _processInspector);
        _packageVersionProvider = packageVersionProvider ?? new WinGetCommandPackageVersionProvider(_runner);
        _updateCoordinator = updateCoordinator ?? new SoftwareUpdateCoordinator(persistenceStore);
        _mutationAuthorizer = mutationAuthorizer;
        _bootSessionProvider = bootSessionProvider ?? new WindowsBootSessionProvider();
        _winGetOperationTimeout = winGetOperationTimeout.HasValue && winGetOperationTimeout.Value > TimeSpan.Zero
            ? winGetOperationTimeout.Value
            : DefaultWinGetOperationTimeout;
        _requireDurableUpdatePersistence = requireDurableUpdatePersistence || persistenceStore is not null;

        _updateCoordinator.RegisterInMemoryUnresolvedCheck(GetUnresolvedSoftwareUpdateOperations);

        HydrateFromPersistence();
        LoadUpdateOutcomes();
        ProbeWinGetCapabilityLight();
        // Startup reconciliation is strictly passive (process inspection only; never launches WinGet or retries).
        ReconcileSoftwareUpdatesInternal(allowPackageProbe: false);
    }

    public IReadOnlyList<DurableSoftwareUpdateOperationRecord> GetUnresolvedSoftwareUpdateOperations()
    {
        lock (_stateLock)
        {
            return _unresolvedUpdateOperations.ToList();
        }
    }

    public SecurityAndUpdatesStateSnapshot GetStateSnapshot()
    {
        lock (_stateLock)
        {
            bool batchActive = _progress.IsRunning || _activeUpdateInstanceIds.Count > 0;
            var unresolved = _unresolvedUpdateOperations.Select(record =>
            {
                // A snapshot can withhold recovery but cannot establish eligibility.
                UpdateRecoveryReason? reason = _backlogReadError is not null ? UpdateRecoveryReason.BacklogUnavailable
                    : batchActive ? UpdateRecoveryReason.BatchRunning
                    : record.RecoveryEligible && _mutationAuthorizer is null ? UpdateRecoveryReason.NativeUnavailable
                    : record.RecoveryReason;
                return record with
                {
                    RecoveryEligible = record.RecoveryEligible && reason is null,
                    RecoveryReason = reason,
                    RecoveryBlockedReason = _backlogReadError ?? (batchActive
                        ? "Interrupted update lock recovery is unavailable while a WinGet update batch is actively executing."
                        : record.RecoveryBlockedReason),
                    RebootEvidenceRequired = record.RebootEvidenceRequired || RequiresRecoveryReboot(record)
                };
            }).ToList();

            var defenderAvailability = SecurityUpdateValidator.EvaluateDefenderAvailability(_latestDefenderStatus);
            if (defenderAvailability.ElevatedFallbackAvailable && _mutationAuthorizer is null)
                defenderAvailability = defenderAvailability with { ElevatedFallbackAvailable = false,
                    ElevatedFallbackUnavailableReason = "Native desktop authorization is unavailable." };

            return new SecurityAndUpdatesStateSnapshot(
                DefenderStatus: _latestDefenderStatus,
                DefenderAvailability: defenderAvailability,
                WinGetCapability: _winGetCapability,
                LatestWinGetDiscovery: _latestWinGetDiscovery,
                Progress: _progress,
                RecentResults: _recentResults.ToList(),
                UnresolvedWinGetOperations: unresolved,
                WinGetBacklogReadError: _backlogReadError,
                WinGetRestartNotices: batchActive ? [] : RestartNotices());
        }
    }

    public DefenderStatus RefreshDefenderStatus()
    {
        DefenderStatus status;
        try
        {
            status = _defenderProvider.GetDefenderStatus();
        }
        catch (Exception ex)
        {
            status = new DefenderStatus(
                CapturedAtUtc: DateTimeOffset.UtcNow,
                ProtectionState: DefenderProtectionState.Unavailable,
                Summary: "Microsoft Defender status could not be retrieved because the provider threw an exception.",
                RunningMode: null,
                ServiceEnabled: null,
                AntivirusEnabled: null,
                RealTimeProtectionEnabled: null,
                BehaviorMonitorEnabled: null,
                TamperProtected: null,
                SignatureVersion: null,
                SignatureLastUpdatedUtc: null,
                LastQuickScanUtc: null,
                LastFullScanUtc: null,
                RegisteredProducts: Array.Empty<RegisteredAntivirusProduct>(),
                DataSource: "Defender Provider Error",
                UsedElevatedAccess: false,
                UnavailableReason: $"Defender status provider failed: {ex.Message}",
                SecurityCenterQuerySucceeded: false,
                DefenderProviderQuerySucceeded: false);
        }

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
                Summary: cap.UnavailableReason ?? "Verified Microsoft Windows Package Manager (winget.exe) is unavailable.",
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

        if (!output.Started || output.TimedOut || output.CommunicationFailed || !string.IsNullOrWhiteSpace(output.LaunchError))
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

        lock (_stateLock)
        {
            if (_outcomesUnavailable) LoadUpdateOutcomes();
            _winGetCapability = cap;
            return _latestWinGetDiscovery = ApplySelectionPolicy(new WinGetDiscoveryResult(
                now, true, cap, parsed.Updates, parsed.UnknownVersionCount, parsed.PinnedCount, ""));
        }
    }

    private void LoadUpdateOutcomes()
    {
        if (_persistenceStore is null) return;
        try
        {
            var records = _persistenceStore.QuerySoftwareUpdateOutcomes();
            _outcomes.Clear();
            _outcomes.AddRange(records.Where(r => r.IsResolved && r.ExitCode.HasValue
                && r.ReconciliationState is SoftwareUpdateReconciliationState.Completed
                    or SoftwareUpdateReconciliationState.RestartRequired or SoftwareUpdateReconciliationState.Failed
                    or SoftwareUpdateReconciliationState.Skipped or SoftwareUpdateReconciliationState.Inconclusive)
                .OrderByDescending(r => r.UpdatedAtUtc));
            _outcomesUnavailable = false;
        }
        catch (Exception ex)
        {
            _outcomesUnavailable = true;
            Trace.TraceWarning($"Unable to read WinGet outcome history: {ex.Message}");
        }
    }

    private WinGetDiscoveryResult ApplySelectionPolicy(WinGetDiscoveryResult discovery)
    {
        static bool Unknown(string? version) => string.IsNullOrWhiteSpace(version)
            || version.Equals("Unknown", StringComparison.OrdinalIgnoreCase);
        var updates = discovery.Updates.Select(u =>
        {
            if (u.IsAmbiguous) return u;
            var last = _outcomes.FirstOrDefault(r =>
                r.PackageId.Equals(u.PackageId, StringComparison.OrdinalIgnoreCase)
                && r.Source.Equals(u.Source, StringComparison.OrdinalIgnoreCase)
                && r.TargetVersion == u.AvailableVersion
                && (Unknown(r.InstalledVersionBefore) || Unknown(u.InstalledVersion)
                    || r.InstalledVersionBefore == u.InstalledVersion));
            var reason = _outcomesUnavailable ? WinGetOutcomeReason.HistoryUnavailable
                : WinGetOutputParser.OutcomeReason(last?.TerminalStatus, last?.ExitCode);
            bool retry = reason is WinGetOutcomeReason.NoInstaller or WinGetOutcomeReason.NotApplicable or WinGetOutcomeReason.Integrity;
            return u with
            {
                SelectionReason = retry || reason is WinGetOutcomeReason.InUse or WinGetOutcomeReason.Pinned
                    or WinGetOutcomeReason.HistoryUnavailable ? reason : null,
                RetryOperationId = retry ? last!.OperationInstanceId : null
            };
        }).ToArray();
        string summary = updates.Length == 0 ? "No available software updates were reported by WinGet."
            : $"Found {updates.Length} available update(s) ({updates.Count(u => u.Selectable)} selectable)"
              + (discovery.UnknownVersionCount > 0 ? $"; {discovery.UnknownVersionCount} package(s) with unknown versions omitted." : ".");
        return discovery with { Updates = updates, Summary = summary };
    }

    private WinGetRestartNotice[] RestartNotices()
    {
        if (!_outcomes.Any(r => r.RestartRequired) && _unresolvedUpdateOperations.Count == 0) return [];
        var boot = ReadCurrentBootSessionSafe();
        var notices = new List<WinGetRestartNotice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in _unresolvedUpdateOperations.Concat(_outcomes))
        {
            bool latest = seen.Add($"{r.Source}/{r.PackageId}");
            var disposition = r.RestartRequired ? r.RestartDisposition : WindowsRestartDisposition.None;
            // Mirror the batch's explicit stop codes even with active descendants. Never infer
            // a deferral or authorize a terminal version check from an uncertain process tree.
            if (!r.IsResolved && disposition == WindowsRestartDisposition.None)
            {
                var stop = WinGetOutputParser.RestartFromExitCode(r.ExitCode);
                if (stop is WindowsRestartDisposition.Initiated or WindowsRestartDisposition.Prerequisite)
                    disposition = stop;
            }
            bool recoveryReboot = !r.IsResolved && r.RebootEvidenceRequired && r.RebootEvidenceEstablished;
            if (disposition == WindowsRestartDisposition.None && !recoveryReboot) continue;
            bool rebooted = WindowsBootSessionProvider.IsConfirmedSubsequentReboot(r, boot, out _);
            if (!rebooted && disposition == WindowsRestartDisposition.None) continue;
            // A later install cannot cancel an outstanding reboot. After reboot, only the
            // most recent attempt for this package/source can be meaningfully checked.
            if (latest || !rebooted)
                notices.Add(new(r.OperationInstanceId, r.PackageId, r.TargetVersion, disposition, rebooted));
        }
        return notices.ToArray();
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

        // Mandatory safety check (V-18): revalidate live Defender availability and protection state before execution!
        DefenderStatus liveStatus = RefreshDefenderStatus();
        DefenderActionAvailability availability = SecurityUpdateValidator.EvaluateDefenderAvailability(liveStatus);
        bool allowed = actionId == SecurityActionIds.DefenderUpdateSignatures
            ? availability.CanUpdateSignatures
            : availability.CanRunQuickScan;

        if (!allowed)
        {
            return new SecurityActionStartResponse(
                false,
                availability.DisabledReason ?? "Microsoft Defender prerequisites are not positively established; VERGIL will not invoke Defender actions.");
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
            _defenderTask = Task.Run(() => ExecuteDefenderActionAsync(actionId, kind, label, liveStatus));
        }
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

        string? selectionError = SecurityUpdateValidator.ValidateSelectedBatch(packages);
        if (selectionError is not null)
        {
            return new SecurityActionStartResponse(false, selectionError);
        }

        // V-10: Block incompatible WinGet updates whenever an earlier operation remains unresolved.
        if (_updateCoordinator.HasBlockingCondition(out string? preBlockReason))
        {
            return new SecurityActionStartResponse(
                false,
                preBlockReason ?? "Another WinGet update operation is currently active or unresolved (PendingReconciliation).");
        }

        // V-17: Re-verify trusted WinGet identity before starting any update batch.
        WinGetTrustedIdentityResult trustedIdentity = _runner.ResolveTrustedWinGetIdentity();
        if (!trustedIdentity.IsTrusted || string.IsNullOrWhiteSpace(trustedIdentity.VerifiedExecutablePath))
        {
            lock (_stateLock)
            {
                _winGetCapability = BuildCapabilityFromIdentity(trustedIdentity);
            }
            return new SecurityActionStartResponse(
                false,
                trustedIdentity.RejectionReason ?? "Verified Microsoft Windows Package Manager (winget.exe) is unavailable.");
        }

        WinGetDiscoveryResult? latestDiscovery;
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_progress.IsRunning)
            {
                return new SecurityActionStartResponse(false, "Another security or software update operation is currently running.");
            }
            latestDiscovery = _latestWinGetDiscovery;
            _winGetCapability = BuildCapabilityFromIdentity(trustedIdentity);
        }

        if (latestDiscovery is null || !latestDiscovery.Succeeded)
        {
            return new SecurityActionStartResponse(false, "Run Check for updates first so exact package IDs and target versions can be reviewed and validated.");
        }

        // Revalidate every selected package strictly against both format rules and the reviewed discovery snapshot.
        var validatedBatch = new List<WinGetAvailableUpdate>();
        foreach (WinGetSelectedPackageRequest req in packages)
        {
            var matches = latestDiscovery.Updates.Where(u =>
                u.PackageId.Equals(req.PackageId.Trim(), StringComparison.OrdinalIgnoreCase)
                && u.Source.Equals(req.Source.Trim(), StringComparison.OrdinalIgnoreCase)
                && u.AvailableVersion.Equals(req.TargetVersion.Trim(), StringComparison.Ordinal)).Take(2).ToArray();

            if (matches.Length > 1)
                return new(false, $"Multiple discovered entries match '{req.PackageId}' from '{req.Source}' at {req.TargetVersion}. Refresh updates.");
            if (matches.Length == 0)
            {
                return new SecurityActionStartResponse(
                    false,
                    $"Package '{req.PackageId}' ({req.TargetVersion} from '{req.Source}') does not match the reviewed update list. Refresh updates and try again.");
            }

            var discovered = matches[0];
            if (discovered.IsAmbiguous)
            {
                return new SecurityActionStartResponse(
                    false,
                    $"Package '{discovered.PackageId}' is marked ambiguous ({discovered.AmbiguityReason}) and cannot be updated automatically.");
            }

            if (req.RetryOperationId != discovered.RetryOperationId
                || (!discovered.Selectable && (packages.Count != 1 || discovered.RetryOperationId is null)))
                return new(false, "Review the current update and confirm a separate retry.");
            validatedBatch.Add(discovered);
        }

        if (validatedBatch.Count == 0)
        {
            return new SecurityActionStartResponse(false, "No valid packages were selected.");
        }

        string batchId = Guid.NewGuid().ToString("N")[..12];

        // V-10: Atomic concurrency reservation to prevent overlapping incompatible update batches.
        if (!_updateCoordinator.TryReserveUpdate(batchId, out IDisposable? updateLease, out string? reserveBlockReason))
        {
            return new SecurityActionStartResponse(
                false,
                reserveBlockReason ?? "Another WinGet update operation is already active or pending reconciliation.");
        }

        lock (_stateLock)
        {
            if (!ReferenceEquals(_latestWinGetDiscovery, latestDiscovery))
            {
                updateLease?.Dispose();
                return new(false, "The discovery results changed. Review the current update list and retry.");
            }
            if (_disposed || _progress.IsRunning)
            {
                updateLease?.Dispose();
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

        string verifiedExe = trustedIdentity.VerifiedExecutablePath!;
        _ = Task.Run(() => ExecuteWinGetBatchAsync(verifiedExe, validatedBatch, batchId, updateLease!));
        return new SecurityActionStartResponse(true, $"Started sequential WinGet update for {validatedBatch.Count} package(s).");
    }

    /// <summary>
    /// Explicit, strictly read-only reconciliation path for unresolved WinGet update operations (V-10).
    /// Inspects tracked process/descendant identities and probes fresh installed package versions;
    /// never automatically retries updates or forcibly terminates processes.
    /// </summary>
    public SoftwareUpdateReconcileResponse ReconcileSoftwareUpdates(string? operationInstanceId = null)
    {
        if (operationInstanceId is null) return ReconcileSoftwareUpdatesInternal(allowPackageProbe: true);

        // A terminal restart record is not an interrupted operation. Probe only the explicitly
        // requested version, never mutate history or release an interrupted-operation lock.
        if (!_updateCoordinator.TryReserveUpdate("verify-" + Guid.NewGuid().ToString("N"), out var lease, out var reason))
            return new(false, null, 0, reason ?? "Verification unavailable.");
        using (lease)
        {
            DurableSoftwareUpdateOperationRecord record;
            lock (_stateLock)
            {
                if (_progress.IsRunning || _outcomesUnavailable || _backlogReadError is not null || _unresolvedUpdateOperations.Count != 0
                    || !RestartNotices().Any(n => n.OperationInstanceId == operationInstanceId && n.RebootVerified
                        && n.Disposition is WindowsRestartDisposition.Deferred or WindowsRestartDisposition.Initiated))
                    return new(false, null, 0, "No eligible update after restart.");
                record = _outcomes.First(r => r.OperationInstanceId == operationInstanceId);
                if (record.ProcessTreeObservationIncomplete || record.DescendantEvidenceCorrupted
                    || record.ReconciliationState is not (SoftwareUpdateReconciliationState.RestartRequired
                        or SoftwareUpdateReconciliationState.Inconclusive))
                    return new(false, null, 0, "Insufficient terminal evidence.");
            }
            try
            {
                var identity = _runner.ResolveTrustedWinGetIdentity();
                if (identity.IsTrusted && !string.IsNullOrWhiteSpace(identity.VerifiedExecutablePath))
                {
                    var observation = _packageVersionProvider.QueryInstalledVersion(
                        identity.VerifiedExecutablePath, record.PackageId, record.Source);
                    bool match = observation.QuerySucceeded && observation.PackageFound
                        && !string.IsNullOrWhiteSpace(observation.ObservedVersion)
                        && string.Equals(observation.ObservedVersion, record.TargetVersion, StringComparison.OrdinalIgnoreCase);
                    return new(true, 0, 0, match ? "Target version verified." : "Target version unverified.", match);
                }
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Post-reboot version check failed: {ex.Message}");
            }
            return new(false, null, 0, "Version check unavailable.");
        }
    }

    private sealed record RecoveryEligibilityAssessment(
        bool Eligible,
        bool RebootEvidenceRequired,
        bool RebootEvidenceEstablished,
        string? BlockedReason,
        string? BootSessionDetail,
        IReadOnlyList<TrackedUpdateProcessIdentity> UpdatedDescendants,
        UpdateRecoveryReason? Reason = null);

    /// <summary>
    /// Controlled, owner-approved recovery path for unresolved interrupted WinGet operations (Task 011C-R3).
    /// Always performs fresh backend reconciliation, enforces process-absence and Windows reboot evidence rules
    /// independent of frontend state, requires trusted native desktop confirmation outside WebView2, durably
    /// commits UserAcknowledgedLockCleared (never Completed) before releasing operation protection, records a
    /// truthful activity-log event, and never automatically retries, terminates installers, or reboots Windows.
    /// </summary>
    public InterruptedUpdateRecoveryResponse AcknowledgeAndClearInterruptedUpdateLock(
        string operationInstanceId,
        bool confirmed)
    {
        string trimmedId = (operationInstanceId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedId))
        {
            return new InterruptedUpdateRecoveryResponse(
                Cleared: false,
                CancelledByUser: false,
                OperationInstanceId: string.Empty,
                PackageId: null,
                RebootEvidenceRequired: false,
                RebootEvidenceEstablished: false,
                Message: "Recovery rejected: a valid unresolved operation identifier is required.");
        }

        if (!confirmed)
        {
            return new InterruptedUpdateRecoveryResponse(
                Cleared: false,
                CancelledByUser: false,
                OperationInstanceId: trimmedId,
                PackageId: null,
                RebootEvidenceRequired: false,
                RebootEvidenceEstablished: false,
                Message: "Recovery rejected: explicit user confirmation is required.");
        }

        lock (_stateLock)
        {
            if (_disposed)
            {
                return new InterruptedUpdateRecoveryResponse(
                    Cleared: false,
                    CancelledByUser: false,
                    OperationInstanceId: trimmedId,
                    PackageId: null,
                    RebootEvidenceRequired: false,
                    RebootEvidenceEstablished: false,
                    Message: "Recovery rejected: Security & Updates service is shutting down.");
            }

            if (_progress.IsRunning || _activeUpdateInstanceIds.Count > 0)
            {
                return new InterruptedUpdateRecoveryResponse(
                    Cleared: false,
                    CancelledByUser: false,
                    OperationInstanceId: trimmedId,
                    PackageId: null,
                    RebootEvidenceRequired: false,
                    RebootEvidenceEstablished: false,
                    Message: "Recovery rejected: interrupted update lock recovery is unavailable while a WinGet update batch is actively executing.");
            }
        }

        if (!_updateCoordinator.TryReserveRecovery(trimmedId, out IDisposable? recoveryLease, out string? reserveBlockReason)
            || recoveryLease is null)
        {
            return new InterruptedUpdateRecoveryResponse(
                Cleared: false,
                CancelledByUser: false,
                OperationInstanceId: trimmedId,
                PackageId: null,
                RebootEvidenceRequired: false,
                RebootEvidenceEstablished: false,
                Message: reserveBlockReason ?? "Recovery rejected: another software update or recovery operation is currently active.");
        }

        using (recoveryLease)
        {
            // Step 1: Fresh backend reconciliation strictly before eligibility evaluation and user authorization.
            var initial = ReconcileSoftwareUpdatesInternal(allowPackageProbe: false);
            if (initial.RemainingUnresolvedCount is null)
                return new InterruptedUpdateRecoveryResponse(false, false, trimmedId, null, false, false, initial.Message, RecoveryReason: UpdateRecoveryReason.BacklogUnavailable);

            DurableSoftwareUpdateOperationRecord? targetRecord;
            lock (_stateLock)
            {
                if (_disposed || _progress.IsRunning || _activeUpdateInstanceIds.Count > 0)
                {
                    return new InterruptedUpdateRecoveryResponse(
                        Cleared: false,
                        CancelledByUser: false,
                        OperationInstanceId: trimmedId,
                        PackageId: null,
                        RebootEvidenceRequired: false,
                        RebootEvidenceEstablished: false,
                        Message: "Recovery rejected: a software update operation became active.");
                }

                targetRecord = _unresolvedUpdateOperations.FirstOrDefault(r =>
                    string.Equals(r.OperationInstanceId, trimmedId, StringComparison.Ordinal));
            }

            if (targetRecord is null)
            {
                return new InterruptedUpdateRecoveryResponse(
                    Cleared: false,
                    CancelledByUser: false,
                    OperationInstanceId: trimmedId,
                    PackageId: null,
                    RebootEvidenceRequired: false,
                    RebootEvidenceEstablished: false,
                    Message: $"Recovery rejected: no unresolved WinGet update operation matches identifier '{trimmedId}'.");
            }

            WindowsBootSessionInfo bootSession = ReadCurrentBootSessionSafe();
            RecoveryEligibilityAssessment preCheck = EvaluateRecoveryEligibility(targetRecord, bootSession);
            if (!preCheck.Eligible)
            {
                return new InterruptedUpdateRecoveryResponse(
                    Cleared: false,
                    CancelledByUser: false,
                    OperationInstanceId: targetRecord.OperationInstanceId,
                    PackageId: targetRecord.PackageId,
                    RebootEvidenceRequired: preCheck.RebootEvidenceRequired,
                    RebootEvidenceEstablished: preCheck.RebootEvidenceEstablished,
                    Message: preCheck.BlockedReason ?? "Recovery is not currently eligible for this interrupted WinGet operation.",
                    RecoveryReason: preCheck.Reason);
            }

            // Step 2: Trusted native desktop confirmation outside WebView2 (fail-closed if unavailable or cancelled).
            if (_mutationAuthorizer is null)
            {
                return new InterruptedUpdateRecoveryResponse(
                    Cleared: false,
                    CancelledByUser: false,
                    OperationInstanceId: targetRecord.OperationInstanceId,
                    PackageId: targetRecord.PackageId,
                    RebootEvidenceRequired: preCheck.RebootEvidenceRequired,
                    RebootEvidenceEstablished: preCheck.RebootEvidenceEstablished,
                    Message: "Recovery rejected: trusted native desktop confirmation is unavailable in this host.",
                    RecoveryReason: UpdateRecoveryReason.NativeUnavailable);
            }

            bool nativeConfirmed;
            try
            {
                nativeConfirmed = _mutationAuthorizer.ConfirmInterruptedUpdateRecovery(
                    targetRecord.OperationInstanceId,
                    targetRecord.PackageId,
                    targetRecord.PackageName,
                    targetRecord.TargetVersion,
                    preCheck.RebootEvidenceRequired,
                    preCheck.RebootEvidenceEstablished,
                    preCheck.BootSessionDetail);
            }
            catch (Exception ex)
            {
                return new InterruptedUpdateRecoveryResponse(
                    Cleared: false,
                    CancelledByUser: false,
                    OperationInstanceId: targetRecord.OperationInstanceId,
                    PackageId: targetRecord.PackageId,
                    RebootEvidenceRequired: preCheck.RebootEvidenceRequired,
                    RebootEvidenceEstablished: preCheck.RebootEvidenceEstablished,
                    Message: $"Recovery rejected: native desktop confirmation failed ({ex.Message}).",
                    RecoveryReason: UpdateRecoveryReason.NativeUnavailable);
            }

            if (!nativeConfirmed)
            {
                return new InterruptedUpdateRecoveryResponse(
                    Cleared: false,
                    CancelledByUser: true,
                    OperationInstanceId: targetRecord.OperationInstanceId,
                    PackageId: targetRecord.PackageId,
                    RebootEvidenceRequired: preCheck.RebootEvidenceRequired,
                    RebootEvidenceEstablished: preCheck.RebootEvidenceEstablished,
                    Message: "Recovery cancelled by user. The interrupted update lock remains active.");
            }

            // Step 3: Serialize against reconciliation, re-verify live state immediately before committing, and durably persist first.
            DurableSoftwareUpdateOperationRecord recoveredRecord;
            DurableSoftwareUpdateOperationRecord committedBaseRecord;
            RecoveryEligibilityAssessment finalCheck;
            DateTimeOffset recoveryUtc;

            lock (_reconciliationSync)
            {
                var refreshed = ReconcileSoftwareUpdatesInternal(allowPackageProbe: false);
                if (refreshed.RemainingUnresolvedCount is null)
                    return new InterruptedUpdateRecoveryResponse(false, false, trimmedId, targetRecord.PackageId,
                        preCheck.RebootEvidenceRequired, preCheck.RebootEvidenceEstablished, refreshed.Message, RecoveryReason: UpdateRecoveryReason.BacklogUnavailable);

                DurableSoftwareUpdateOperationRecord? latestRecord;
                lock (_stateLock)
                {
                    if (_disposed || _progress.IsRunning || _activeUpdateInstanceIds.Count > 0)
                    {
                        return new InterruptedUpdateRecoveryResponse(
                            Cleared: false,
                            CancelledByUser: false,
                            OperationInstanceId: trimmedId,
                            PackageId: targetRecord.PackageId,
                            RebootEvidenceRequired: preCheck.RebootEvidenceRequired,
                            RebootEvidenceEstablished: preCheck.RebootEvidenceEstablished,
                            Message: "Recovery aborted: a software update operation became active before commit.");
                    }

                    latestRecord = _unresolvedUpdateOperations.FirstOrDefault(r =>
                        string.Equals(r.OperationInstanceId, trimmedId, StringComparison.Ordinal));
                }

                if (latestRecord is null)
                {
                    return new InterruptedUpdateRecoveryResponse(
                        Cleared: false,
                        CancelledByUser: false,
                        OperationInstanceId: trimmedId,
                        PackageId: targetRecord.PackageId,
                        RebootEvidenceRequired: preCheck.RebootEvidenceRequired,
                        RebootEvidenceEstablished: preCheck.RebootEvidenceEstablished,
                        Message: $"Recovery aborted: operation '{trimmedId}' is no longer unresolved.");
                }

                WindowsBootSessionInfo finalBootSession = ReadCurrentBootSessionSafe();
                finalCheck = EvaluateRecoveryEligibility(latestRecord, finalBootSession);
                if (!finalCheck.Eligible)
                {
                    return new InterruptedUpdateRecoveryResponse(
                        Cleared: false,
                        CancelledByUser: false,
                        OperationInstanceId: latestRecord.OperationInstanceId,
                        PackageId: latestRecord.PackageId,
                        RebootEvidenceRequired: finalCheck.RebootEvidenceRequired,
                        RebootEvidenceEstablished: finalCheck.RebootEvidenceEstablished,
                        Message: finalCheck.BlockedReason ?? "Recovery aborted because process or reboot eligibility changed before commit.",
                        RecoveryReason: finalCheck.Reason);
                }

                recoveryUtc = DateTimeOffset.UtcNow;
                committedBaseRecord = latestRecord;

                string rebootEvidenceSummary = finalCheck.RebootEvidenceRequired
                    ? $"Windows reboot evidence required and established ({finalCheck.BootSessionDetail ?? "subsequent OS boot session verified"})."
                    : "Tracked root and descendant processes confirmed inactive (Windows reboot not required).";

                string recoveryReason =
                    $"User explicitly acknowledged interrupted WinGet operation '{latestRecord.OperationInstanceId}' for {latestRecord.PackageId} " +
                    $"and cleared the update lock at {recoveryUtc:O}. Previous installer outcome remains unknown/inconclusive (never classified as Completed; " +
                    $"no repair, rollback, retry, termination, or reboot was performed). {rebootEvidenceSummary}";

                string terminalEvidence =
                    $"UserAcknowledgedLockCleared at {recoveryUtc:O}; PreviousState={latestRecord.ReconciliationState}; " +
                    $"RebootEvidenceRequired={finalCheck.RebootEvidenceRequired}; RebootEvidenceEstablished={finalCheck.RebootEvidenceEstablished}" +
                    (string.IsNullOrWhiteSpace(finalCheck.BootSessionDetail) ? string.Empty : $"; BootEvidence={finalCheck.BootSessionDetail}");

                // Never fabricate ExitCode or ObservedInstalledVersionAfter; preserve original interruption evidence.
                recoveredRecord = latestRecord with
                {
                    UpdatedAtUtc = recoveryUtc,
                    DescendantProcesses = finalCheck.UpdatedDescendants,
                    ReconciliationState = SoftwareUpdateReconciliationState.UserAcknowledgedLockCleared,
                    IsResolved = true,
                    TerminalStatus = SecurityOperationStatus.Inconclusive,
                    TerminalEvidence = terminalEvidence,
                    Reason = recoveryReason,
                    RecoveryTimestampUtc = recoveryUtc,
                    RebootEvidenceRequired = finalCheck.RebootEvidenceRequired,
                    RebootEvidenceEstablished = finalCheck.RebootEvidenceEstablished,
                    RecoveryEligible = false,
                    RecoveryBlockedReason = null
                };

                // Authoritative durability gate: commit to SQLite BEFORE releasing in-memory unresolved lock.
                PersistenceWriteResult commit = TryCommitDurableUpdateTransition(recoveredRecord);
                if (!commit.Succeeded)
                {
                    string err = commit.Error ?? "Failed to durably persist UserAcknowledgedLockCleared state.";
                    return new InterruptedUpdateRecoveryResponse(
                        Cleared: false,
                        CancelledByUser: false,
                        OperationInstanceId: latestRecord.OperationInstanceId,
                        PackageId: latestRecord.PackageId,
                        RebootEvidenceRequired: finalCheck.RebootEvidenceRequired,
                        RebootEvidenceEstablished: finalCheck.RebootEvidenceEstablished,
                        Message: $"Recovery failed: unable to durably commit lock removal ({err}). The interrupted update lock remains active.",
                        RecoveryReason: UpdateRecoveryReason.PersistenceFailed);
                }

                lock (_stateLock)
                {
                    _unresolvedUpdateOperations.RemoveAll(r =>
                        string.Equals(r.OperationInstanceId, latestRecord.OperationInstanceId, StringComparison.Ordinal));
                }
            }

            // Step 4: Record truthful operation history and activity-log event (with observable persistence failure reporting).
            var details = new List<string>
            {
                $"Operation ID: {recoveredRecord.OperationInstanceId}",
                $"Previous unresolved state: {committedBaseRecord.ReconciliationState}",
                $"Original interruption evidence: {committedBaseRecord.Reason ?? "Interrupted before trustworthy terminal evidence was observed."}",
                $"Recovery timestamp (UTC): {recoveryUtc:O}",
                $"Windows reboot evidence required: {finalCheck.RebootEvidenceRequired}; established: {finalCheck.RebootEvidenceEstablished}",
                "Installer outcome remains unknown/inconclusive; clearing the lock does not repair, complete, roll back, or retry the interrupted update."
            };
            if (!string.IsNullOrWhiteSpace(finalCheck.BootSessionDetail))
            {
                details.Add($"Windows boot session evidence: {finalCheck.BootSessionDetail}");
            }

            string summary =
                $"Interrupted update lock cleared by user acknowledgement for {recoveredRecord.PackageId} ({recoveredRecord.OperationInstanceId}). " +
                "The previous installer outcome remains unknown/inconclusive; subsequent explicitly authorized updates are now permitted.";

            var recoveryResult = CreateResult(
                kind: SecurityOperationKind.WinGetPackageUpdate,
                targetId: recoveredRecord.PackageId,
                displayName: $"{recoveredRecord.PackageName} ({recoveredRecord.PackageId})",
                status: SecurityOperationStatus.Inconclusive,
                started: committedBaseRecord.DispatchedAtUtc ?? committedBaseRecord.CreatedAtUtc,
                completed: recoveryUtc,
                durationMs: Math.Max(0, (long)(recoveryUtc - (committedBaseRecord.DispatchedAtUtc ?? committedBaseRecord.CreatedAtUtc)).TotalMilliseconds),
                usedElevation: false,
                exitCode: recoveredRecord.ExitCode,
                verBefore: recoveredRecord.InstalledVersionBefore,
                verTarget: recoveredRecord.TargetVersion,
                verAfter: recoveredRecord.ObservedInstalledVersionAfter,
                restartRequired: recoveredRecord.RestartRequired,
                dataSource: RecoveryDataSource,
                summary: summary,
                details: details,
                rawOutput: null,
                reconciliationState: SoftwareUpdateReconciliationState.UserAcknowledgedLockCleared)
                with { RestartDisposition = recoveredRecord.RestartDisposition };

            PersistenceWriteResult activityWrite = RecordResultWithActivityStatus(
                recoveryResult,
                overrideEventType: "winget:interruptedUpdateLockCleared",
                overrideActivityTitle: $"{recoveredRecord.PackageName} ({recoveredRecord.PackageId}): Interrupted Update Lock Cleared",
                overrideActivityDetails:
                    $"OperationInstanceId={recoveredRecord.OperationInstanceId}; PackageId={recoveredRecord.PackageId}; " +
                    $"TargetVersion={recoveredRecord.TargetVersion}; PreviousState={committedBaseRecord.ReconciliationState}; " +
                    $"RecoveryState={SoftwareUpdateReconciliationState.UserAcknowledgedLockCleared}; TerminalStatus={SecurityOperationStatus.Inconclusive}; " +
                    $"ExitCode={recoveredRecord.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}; " +
                    $"ObservedAfter={recoveredRecord.ObservedInstalledVersionAfter ?? "unobserved"}; " +
                    $"RebootEvidenceRequired={finalCheck.RebootEvidenceRequired}; RebootEvidenceEstablished={finalCheck.RebootEvidenceEstablished}; " +
                    $"RecoveryTimestampUtc={recoveryUtc:O}");

            string responseMessage = activityWrite.Succeeded
                ? summary
                : $"{summary} Warning: recording the activity-log audit event failed ({activityWrite.Error ?? "persistence write failure"}) and was reported to persistence health.";

            return new InterruptedUpdateRecoveryResponse(
                Cleared: true,
                CancelledByUser: false,
                OperationInstanceId: recoveredRecord.OperationInstanceId,
                PackageId: recoveredRecord.PackageId,
                RebootEvidenceRequired: finalCheck.RebootEvidenceRequired,
                RebootEvidenceEstablished: finalCheck.RebootEvidenceEstablished,
                Message: responseMessage,
                AuditWriteFailed: !activityWrite.Succeeded);
        }
    }

    private WindowsBootSessionInfo ReadCurrentBootSessionSafe()
    {
        try
        {
            return _bootSessionProvider.GetCurrentBootSession();
        }
        catch (Exception ex)
        {
            return new WindowsBootSessionInfo(
                IsAvailable: false,
                BootTimeUtc: null,
                BootId: null,
                Source: "WindowsBootSessionProviderError",
                Error: $"Windows boot-session provider failed: {ex.Message}");
        }
    }

    // A persisted dispatch/running row without an owning runner has no final process sample.
    private static bool HasInterruptedObservation(DurableSoftwareUpdateOperationRecord record) =>
        record.ProcessTreeObservationIncomplete || record.ReconciliationState is
            SoftwareUpdateReconciliationState.Dispatching or SoftwareUpdateReconciliationState.Running;

    private static bool RequiresRecoveryReboot(DurableSoftwareUpdateOperationRecord record) =>
        !record.ProcessId.HasValue || !record.ProcessCreationTime100ns.HasValue
        || record.DescendantEvidenceCorrupted || HasInterruptedObservation(record);

    private RecoveryEligibilityAssessment EvaluateRecoveryEligibility(
        DurableSoftwareUpdateOperationRecord record,
        WindowsBootSessionInfo currentBoot)
    {
        IReadOnlyList<TrackedUpdateProcessIdentity> updatedDescendants = record.DescendantProcesses ?? Array.Empty<TrackedUpdateProcessIdentity>();
        bool activeProcessConfirmed = false;
        bool liveProcessUnverifiable = false;
        var liveIssues = new List<string>();

        if (record.ProcessId.HasValue && record.ProcessCreationTime100ns.HasValue)
        {
            string? expectedExeName = string.IsNullOrWhiteSpace(record.ExpectedExecutablePath)
                ? "winget.exe"
                : Path.GetFileName(record.ExpectedExecutablePath);

            UpdateProcessInspectionResult tree = _processInspector.InspectProcessTree(
                record.ProcessId.Value,
                record.ProcessCreationTime100ns.Value,
                expectedExeName,
                updatedDescendants);

            if (tree.ActiveDescendants is { Count: > 0 })
            {
                updatedDescendants = MergeDescendants(updatedDescendants, tree.ActiveDescendants);
            }

            if (tree.RootStatus == UpdateProcessInspectionStatus.RunningMatchingProcess)
            {
                activeProcessConfirmed = true;
                liveIssues.Add($"Original WinGet process (PID {record.ProcessId.Value}) is still running.");
            }

            if (tree.ActiveDescendants is { Count: > 0 })
            {
                activeProcessConfirmed = true;
                string descNames = string.Join(", ", tree.ActiveDescendants.Select(d => $"{d.ExecutableName ?? "installer"} (PID {d.ProcessId})"));
                liveIssues.Add($"Tracked installer descendant process(es) are still active: {descNames}.");
            }

            if (tree.RootStatus == UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable)
            {
                liveProcessUnverifiable = true;
                liveIssues.Add(tree.Detail ?? $"Original WinGet process (PID {record.ProcessId.Value}) is live but inaccessible or unverifiable.");
            }

            if (tree.HasUnverifiableDescendant || tree.ProcessTreeObservationIncomplete)
            {
                liveProcessUnverifiable = true;
                liveIssues.Add(tree.Detail ?? "Correlated installer process-tree inspection was incomplete or encountered an inaccessible live process.");
            }
        }
        else if (updatedDescendants.Count > 0)
        {
            foreach (TrackedUpdateProcessIdentity desc in updatedDescendants)
            {
                UpdateProcessInspectionResult dTree = _processInspector.InspectProcessTree(
                    desc.ProcessId,
                    desc.CreationTime100ns,
                    desc.ExecutableName,
                    null);

                if (dTree.ActiveDescendants is { Count: > 0 })
                {
                    updatedDescendants = MergeDescendants(updatedDescendants, dTree.ActiveDescendants);
                }

                if (dTree.RootStatus == UpdateProcessInspectionStatus.RunningMatchingProcess
                    || dTree.ActiveDescendants is { Count: > 0 })
                {
                    activeProcessConfirmed = true;
                    liveIssues.Add($"Known installer descendant {desc.ExecutableName ?? "process"} (PID {desc.ProcessId}) or its child process is still running.");
                }

                if (dTree.RootStatus == UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable
                    || dTree.HasUnverifiableDescendant
                    || dTree.ProcessTreeObservationIncomplete)
                {
                    liveProcessUnverifiable = true;
                    liveIssues.Add(dTree.Detail ?? $"Known installer descendant PID {desc.ProcessId} is inaccessible or unverifiable.");
                }
            }
        }

        bool missingOrCorruptedEvidence = RequiresRecoveryReboot(record);

        if (activeProcessConfirmed)
        {
            return new RecoveryEligibilityAssessment(
                Eligible: false,
                RebootEvidenceRequired: missingOrCorruptedEvidence,
                RebootEvidenceEstablished: false,
                BlockedReason: $"Recovery blocked: {string.Join(" ", liveIssues)} Wait for the installer to finish before clearing the lock.",
                BootSessionDetail: null,
                UpdatedDescendants: updatedDescendants,
                Reason: UpdateRecoveryReason.InstallerActive);
        }

        if (liveProcessUnverifiable)
        {
            return new RecoveryEligibilityAssessment(
                Eligible: false,
                RebootEvidenceRequired: missingOrCorruptedEvidence,
                RebootEvidenceEstablished: false,
                BlockedReason: $"Recovery blocked: {string.Join(" ", liveIssues)} Correlated live process state could not be verified.",
                BootSessionDetail: null,
                UpdatedDescendants: updatedDescendants,
                Reason: UpdateRecoveryReason.InspectionUnavailable);
        }

        if (!missingOrCorruptedEvidence)
        {
            return new RecoveryEligibilityAssessment(
                Eligible: true,
                RebootEvidenceRequired: false,
                RebootEvidenceEstablished: false,
                BlockedReason: null,
                BootSessionDetail: null,
                UpdatedDescendants: updatedDescendants);
        }

        // Missing process identity, corrupted persisted descendant evidence, or incomplete historical observation:
        // NEVER treat as confirmed process absence; require positively verified subsequent Windows reboot.
        bool rebootConfirmed = WindowsBootSessionProvider.IsConfirmedSubsequentReboot(record, currentBoot, out string bootDetail);
        if (rebootConfirmed)
        {
            return new RecoveryEligibilityAssessment(
                Eligible: true,
                RebootEvidenceRequired: true,
                RebootEvidenceEstablished: true,
                BlockedReason: null,
                BootSessionDetail: bootDetail,
                UpdatedDescendants: updatedDescendants);
        }

        var missingReasons = new List<string>();
        if (!record.ProcessId.HasValue || !record.ProcessCreationTime100ns.HasValue)
        {
            missingReasons.Add("original WinGet process identity was not recorded");
        }
        if (record.DescendantEvidenceCorrupted)
        {
            missingReasons.Add("persisted descendant process evidence was corrupted");
        }
        if (record.ProcessTreeObservationIncomplete)
        {
            missingReasons.Add("historical process-tree observation was incomplete");
        }

        return new RecoveryEligibilityAssessment(
            Eligible: false,
            RebootEvidenceRequired: true,
            RebootEvidenceEstablished: false,
            BlockedReason:
                $"Recovery blocked: {string.Join("; ", missingReasons)}. Because missing or corrupted process history cannot prove installer absence, " +
                $"a positively verified Windows reboot after the interrupted operation is required (an application restart alone is insufficient). {bootDetail}",
            BootSessionDetail: bootDetail,
            UpdatedDescendants: updatedDescendants,
            Reason: UpdateRecoveryReason.RebootRequired);
    }

    private SoftwareUpdateReconcileResponse ReconcileSoftwareUpdatesInternal(bool allowPackageProbe)
    {
        lock (_reconciliationSync)
        {
            var byInstanceId = new Dictionary<string, DurableSoftwareUpdateOperationRecord>(StringComparer.Ordinal);
            var orderedIds = new List<string>();

            if (_persistenceStore is not null)
            {
                try
                {
                    foreach (DurableSoftwareUpdateOperationRecord rec in _persistenceStore.QueryUnresolvedSoftwareUpdateOperations())
                    {
                        if (!byInstanceId.ContainsKey(rec.OperationInstanceId))
                        {
                            orderedIds.Add(rec.OperationInstanceId);
                            byInstanceId[rec.OperationInstanceId] = rec;
                        }
                        else
                        {
                            byInstanceId[rec.OperationInstanceId] = MergeUnresolvedOperationRecords(
                                byInstanceId[rec.OperationInstanceId],
                                rec);
                        }
                    }
                }
                catch (Exception ex)
                {
                    string error = $"Unable to read unresolved WinGet operations. Reconciliation could not verify the backlog: {ex.Message}";
                    lock (_stateLock) { _backlogReadError = error; }
                    Trace.TraceWarning(error);
                    return new SoftwareUpdateReconcileResponse(true, null, 0, error);
                }
            }

            // 011C-R4: Conservatively merge matching unresolved durable and in-memory records instead of
            // letting an older durable SQLite row shadow newer in-memory process identities or uncertainty flags.
            lock (_stateLock)
            {
                foreach (DurableSoftwareUpdateOperationRecord rec in _unresolvedUpdateOperations)
                {
                    if (!byInstanceId.TryGetValue(rec.OperationInstanceId, out DurableSoftwareUpdateOperationRecord? existing))
                    {
                        orderedIds.Add(rec.OperationInstanceId);
                        byInstanceId[rec.OperationInstanceId] = rec;
                    }
                    else
                    {
                        byInstanceId[rec.OperationInstanceId] = MergeUnresolvedOperationRecords(existing, rec);
                    }
                }
            }

            List<DurableSoftwareUpdateOperationRecord> toInspect = orderedIds
                .Select(id => byInstanceId[id])
                .ToList();

            string? verifiedWinGetExe = null;
            if (allowPackageProbe && toInspect.Count > 0)
            {
                WinGetTrustedIdentityResult id = _runner.ResolveTrustedWinGetIdentity();
                if (id.IsTrusted && !string.IsNullOrWhiteSpace(id.VerifiedExecutablePath))
                {
                    verifiedWinGetExe = id.VerifiedExecutablePath;
                }
            }

            var stillUnresolved = new List<DurableSoftwareUpdateOperationRecord>();

            foreach (DurableSoftwareUpdateOperationRecord record in toInspect)
            {
                lock (_stateLock)
                {
                    if (_activeUpdateInstanceIds.Contains(record.OperationInstanceId))
                    {
                        stillUnresolved.Add(record);
                        continue;
                    }
                }

                DateTimeOffset now = DateTimeOffset.UtcNow;

                // Case 1: Crashed strictly before entering dispatch (IntentPersisted with null DispatchedAtUtc and no corrupted/incomplete evidence).
                if (record.ReconciliationState == SoftwareUpdateReconciliationState.IntentPersisted
                    && !record.DispatchedAtUtc.HasValue
                    && !record.ProcessId.HasValue
                    && !record.DescendantEvidenceCorrupted
                    && !record.ProcessTreeObservationIncomplete
                    && (record.DescendantProcesses is null || record.DescendantProcesses.Count == 0))
                {
                    DurableSoftwareUpdateOperationRecord notStarted = record with
                    {
                        UpdatedAtUtc = now,
                        ReconciliationState = SoftwareUpdateReconciliationState.ConfirmedLaunchFailure,
                        IsResolved = true,
                        TerminalStatus = SecurityOperationStatus.Failed,
                        TerminalEvidence = "ConfirmedNotDispatched (application exited before dispatch boundary)",
                        Reason = "Update intent was persisted, but dispatch never began before restart."
                    };

                    if (TryCommitDurableUpdateTransition(notStarted).Succeeded)
                    {
                        continue;
                    }

                    stillUnresolved.Add(record with
                    {
                        UpdatedAtUtc = now,
                        Reason = "Unable to durably commit pre-dispatch cancellation; retaining update protection."
                    });
                    continue;
                }

                // Case 2: Inspect recorded WinGet process identity (PID + creation time + image) AND preserve all known descendants.
                IReadOnlyList<TrackedUpdateProcessIdentity> updatedDescendants = record.DescendantProcesses ?? Array.Empty<TrackedUpdateProcessIdentity>();
                bool activeProcessConfirmed = false;
                bool liveSnapshotIncomplete = HasInterruptedObservation(record);
                bool processStateUnverifiable = record.DescendantEvidenceCorrupted || liveSnapshotIncomplete;
                var inspectionNotes = new List<string>();

                if (record.DescendantEvidenceCorrupted)
                {
                    inspectionNotes.Add("Persisted descendant process evidence was unreadable or corrupted and cannot be treated as empty.");
                }
                if (liveSnapshotIncomplete)
                {
                    inspectionNotes.Add("Previous process-tree observation was incomplete; detached or inaccessible installer descendants cannot be excluded.");
                }

                if (record.ProcessId.HasValue && record.ProcessCreationTime100ns.HasValue)
                {
                    string? expectedExeName = string.IsNullOrWhiteSpace(record.ExpectedExecutablePath)
                        ? "winget.exe"
                        : Path.GetFileName(record.ExpectedExecutablePath);

                    UpdateProcessInspectionResult tree = _processInspector.InspectProcessTree(
                        record.ProcessId.Value,
                        record.ProcessCreationTime100ns.Value,
                        expectedExeName,
                        updatedDescendants);

                    inspectionNotes.Add(tree.Detail ?? $"Process inspection returned {tree.RootStatus}.");
                    if (tree.ActiveDescendants is { Count: > 0 })
                    {
                        updatedDescendants = MergeDescendants(updatedDescendants, tree.ActiveDescendants);
                    }

                    if (tree.RootStatus == UpdateProcessInspectionStatus.RunningMatchingProcess
                        || (tree.ActiveDescendants is { Count: > 0 }))
                    {
                        activeProcessConfirmed = true;
                    }

                    if (tree.RootStatus == UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable
                        || tree.HasUnverifiableDescendant
                        || tree.ProcessTreeObservationIncomplete)
                    {
                        processStateUnverifiable = true;
                    }

                    if (tree.ProcessTreeObservationIncomplete || tree.HasUnverifiableDescendant)
                    {
                        liveSnapshotIncomplete = true;
                    }
                }
                else
                {
                    // R-011C-02: Missing original root process identity MUST preserve uncertainty — NEVER reconcile on version alone!
                    processStateUnverifiable = true;
                    inspectionNotes.Add("Original WinGet process identity (PID and creation time) was not recorded before interruption; active or detached installer execution cannot be excluded.");

                    if (updatedDescendants.Count > 0)
                    {
                        foreach (TrackedUpdateProcessIdentity desc in updatedDescendants)
                        {
                            UpdateProcessInspectionResult dTree = _processInspector.InspectProcessTree(
                                desc.ProcessId,
                                desc.CreationTime100ns,
                                desc.ExecutableName,
                                null);
                            if (dTree.ActiveDescendants is { Count: > 0 })
                            {
                                updatedDescendants = MergeDescendants(updatedDescendants, dTree.ActiveDescendants);
                            }
                            if (dTree.RootStatus == UpdateProcessInspectionStatus.RunningMatchingProcess
                                || (dTree.ActiveDescendants is { Count: > 0 }))
                            {
                                activeProcessConfirmed = true;
                            }
                            if (dTree.RootStatus == UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable
                                || dTree.HasUnverifiableDescendant
                                || dTree.ProcessTreeObservationIncomplete)
                            {
                                processStateUnverifiable = true;
                            }
                            if (dTree.ProcessTreeObservationIncomplete || dTree.HasUnverifiableDescendant)
                            {
                                liveSnapshotIncomplete = true;
                            }
                        }
                    }
                }

                string inspectionNote = string.Join(" ", inspectionNotes.Where(s => !string.IsNullOrWhiteSpace(s)));
                WindowsBootSessionInfo currentBoot = ReadCurrentBootSessionSafe();

                if (activeProcessConfirmed)
                {
                    DurableSoftwareUpdateOperationRecord stillRunning = record with
                    {
                        UpdatedAtUtc = now,
                        DescendantProcesses = updatedDescendants,
                        ProcessTreeObservationIncomplete = liveSnapshotIncomplete,
                        ReconciliationState = record.ReconciliationState,
                        IsResolved = false,
                        Reason = $"Active WinGet or installer descendant process still running; updates remain blocked. {inspectionNote}",
                        RecoveryEligible = false,
                        RecoveryReason = UpdateRecoveryReason.InstallerActive,
                        RecoveryBlockedReason = $"Recovery blocked: active WinGet or installer descendant process is still running. {inspectionNote}"
                    };
                    _ = TryCommitDurableUpdateTransition(stillRunning);
                    stillUnresolved.Add(stillRunning);
                    continue;
                }

                if (processStateUnverifiable)
                {
                    DurableSoftwareUpdateOperationRecord unverifiableBase = record with
                    {
                        UpdatedAtUtc = now,
                        DescendantProcesses = updatedDescendants,
                        ProcessTreeObservationIncomplete = liveSnapshotIncomplete,
                        ReconciliationState = SoftwareUpdateReconciliationState.IndeterminatePendingReconciliation,
                        IsResolved = false,
                        Reason = $"Unable to establish complete installer process-tree evidence ({inspectionNote}); retaining PendingReconciliation protection."
                    };
                    RecoveryEligibilityAssessment elig = EvaluateRecoveryEligibility(unverifiableBase, currentBoot);
                    DurableSoftwareUpdateOperationRecord unverifiable = unverifiableBase with
                    {
                        RebootEvidenceRequired = elig.RebootEvidenceRequired,
                        RebootEvidenceEstablished = elig.RebootEvidenceEstablished,
                        RecoveryEligible = elig.Eligible,
                        RecoveryReason = elig.Reason,
                        RecoveryBlockedReason = elig.BlockedReason
                    };
                    _ = TryCommitDurableUpdateTransition(unverifiable);
                    stillUnresolved.Add(unverifiable);
                    continue;
                }

                // Case 3: Original WinGet PID and directly observed descendants are no longer running (or PID was reused).
                // R-011C-02: Neither PID disappearance NOR a matching installed package version from `winget list` alone
                // establishes that out-of-tree Windows installer work (services, COM servers, detached/elevated children)
                // has completed after timeout, interruption, or restart.
                // Read-only reconciliation records fresh observed version evidence when requested, while conservatively
                // preserving unresolved protection (never inventing a terminal completion or releasing protection on incomplete evidence).
                string? observedAfter = record.ObservedInstalledVersionAfter;
                string versionDiagnostic;

                if (!allowPackageProbe)
                {
                    versionDiagnostic = "Passive startup check did not probe package versions; run read-only verification to inspect current installed version.";
                }
                else if (string.IsNullOrWhiteSpace(verifiedWinGetExe))
                {
                    versionDiagnostic = "Fresh installed-version probe skipped because verified WinGet is unavailable.";
                }
                else
                {
                    InstalledPackageVersionObservation obs;
                    try
                    {
                        obs = _packageVersionProvider.QueryInstalledVersion(verifiedWinGetExe, record.PackageId, record.Source);
                    }
                    catch (Exception ex)
                    {
                        obs = new InstalledPackageVersionObservation(false, false, null, ex.Message);
                    }

                    if (!obs.QuerySucceeded || !obs.PackageFound || string.IsNullOrWhiteSpace(obs.ObservedVersion))
                    {
                        versionDiagnostic = $"Fresh read-only WinGet version discovery failed ({obs.ErrorMessage ?? "package version unobserved"}).";
                    }
                    else
                    {
                        observedAfter = obs.ObservedVersion;
                        versionDiagnostic = string.Equals(obs.ObservedVersion, record.TargetVersion, StringComparison.OrdinalIgnoreCase)
                            ? $"Fresh read-only WinGet observation reported installed version '{obs.ObservedVersion}' (matches requested target '{record.TargetVersion}'), but matching package version alone cannot prove that out-of-tree or detached Windows installer tasks finished after interruption."
                            : $"Fresh read-only WinGet observation reported installed version '{obs.ObservedVersion}', which differs from requested target '{record.TargetVersion}'.";
                    }
                }

                DurableSoftwareUpdateOperationRecord preservedUncertainty = record with
                {
                    UpdatedAtUtc = now,
                    ObservedInstalledVersionAfter = observedAfter,
                    DescendantProcesses = updatedDescendants,
                    ReconciliationState = SoftwareUpdateReconciliationState.IndeterminatePendingReconciliation,
                    IsResolved = false,
                    Reason = $"Tracked WinGet process is not active ({inspectionNote}). {versionDiagnostic} Retaining PendingReconciliation protection.",
                    RebootEvidenceRequired = false,
                    RebootEvidenceEstablished = false,
                    RecoveryEligible = true,
                    RecoveryReason = null,
                    RecoveryBlockedReason = null
                };
                _ = TryCommitDurableUpdateTransition(preservedUncertainty);
                stillUnresolved.Add(preservedUncertainty);
            }

            lock (_stateLock)
            {
                if (toInspect.Count > 0)
                {
                    _unresolvedUpdateOperations.Clear();
                    _unresolvedUpdateOperations.AddRange(stillUnresolved);
                }
                _backlogReadError = null;
            }

            int afterCount = stillUnresolved.Count;
            int resolved = toInspect.Count - afterCount;
            string message = afterCount == 0
                ? (resolved > 0
                    ? $"Reconciled and verified {resolved} previously unresolved WinGet update operation(s). Software updates are now available."
                    : "No unresolved WinGet update operations remain.")
                : $"{afterCount} WinGet update operation(s) remain unresolved (PendingReconciliation or active installer detected). Additional WinGet updates remain blocked until trustworthy terminal evidence is verified.";

            return new SoftwareUpdateReconcileResponse(
                Attempted: true,
                RemainingUnresolvedCount: afterCount,
                ResolvedCount: resolved,
                Message: message);
        }
    }

    private async Task ExecuteDefenderActionAsync(string actionId, SecurityOperationKind kind, string label, DefenderStatus before)
    {
        DateTimeOffset started = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();

        string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        string fixedCommand = actionId == SecurityActionIds.DefenderUpdateSignatures
            ? "Update-MpSignature"
            : "Start-MpScan -ScanType QuickScan";

        string stdOut = string.Empty;
        string stdErr = string.Empty;
        DefenderOutcome outcome;

        try
        {
            UpdateProgress(0, 1, null, $"Running {fixedCommand} (standard user)...");
            CommandExecutionOutput stdResult = _runner.RunProcess(
                psExe,
                ["-NoProfile", "-NonInteractive", "-Command", fixedCommand + " -ErrorAction Stop"],
                TimeSpan.FromMinutes(15));

            stdOut = stdResult.StdOut;
            stdErr = stdResult.StdErr;

            if (stdResult.TimedOut || stdResult.LaunchUncertain || stdResult.CommunicationFailed || stdResult.OutputObservationFailed)
            {
                outcome = new(SecurityOperationStatus.Inconclusive, $"{label}: completion could not be verified.",
                    [stdResult.LaunchError ?? "Defender command observation was interrupted."], null);
            }
            else if (!stdResult.Started || !string.IsNullOrWhiteSpace(stdResult.LaunchError))
            {
                outcome = new(SecurityOperationStatus.Failed, $"{label}: {stdResult.LaunchError ?? "Command could not be started."}", [], null);
            }
            else if (stdResult.ExitCode != 0 && WinGetOutputParser.LooksLikeAccessDenied(stdResult.ExitCode, stdOut, stdErr))
            {
                outcome = await RunElevatedDefenderAsync(kind, label).ConfigureAwait(false);
            }
            else
            {
                var direct = WinGetOutputParser.ClassifyDefenderCommandResult(label, stdResult.ExitCode, stdOut, stdErr, false);
                outcome = new(direct.Status, direct.Summary, direct.Details, stdResult.ExitCode);
            }
        }
        catch (Exception ex)
        {
            outcome = new(SecurityOperationStatus.Inconclusive, $"{label}: execution could not be verified.", [ex.Message], null);
        }

        sw.Stop();
        DateTimeOffset completed = DateTimeOffset.UtcNow;
        DefenderStatus refreshed = RefreshDefenderStatus();
        bool usedElevation = outcome.Elevated;
        int? exitCode = outcome.Code;
        var (status, summary, details, _, _) = outcome;
        if (!usedElevation && status == SecurityOperationStatus.Completed &&
            !SecurityUpdateValidator.HasDefenderCompletionEvidence(kind == SecurityOperationKind.DefenderQuickScan, before, refreshed, started))
        {
            status = SecurityOperationStatus.Inconclusive;
            summary = kind == SecurityOperationKind.DefenderQuickScan
                ? "Defender returned success. A new Quick Scan completion time could not be verified."
                : "Defender returned success. No new signature version or update timestamp was observed. Definitions may already be current.";
        }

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
            dataSource: usedElevation ? "Vergil.Elevated (local Microsoft Defender WMI provider)" : $"Windows PowerShell ({fixedCommand})",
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

    private sealed record DefenderOutcome(SecurityOperationStatus Status, string Summary, IReadOnlyList<string> Details,
        int? Code, bool Elevated = false);

    private async Task<DefenderOutcome> RunElevatedDefenderAsync(SecurityOperationKind kind, string label)
    {
        bool scan = kind == SecurityOperationKind.DefenderQuickScan;
        string operation = scan ? PrivilegedOperations.SecDefenderQuickScan : PrivilegedOperations.SecDefenderUpdateSignatures;
        string method = scan ? "MSFT_MpScan.Start (QuickScan)" : "MSFT_MpSignature.Update";
        if (_mutationAuthorizer is null)
            return new(SecurityOperationStatus.Unavailable, $"{label}: access denied and native authorization is unavailable.",
                ["Reopen the desktop application and refresh Defender status before retrying."], null);
        if (!_mutationAuthorizer.ConfirmPrivilegedMutation(operation, label, method,
            scan ? "Runs a Microsoft Defender Quick Scan." : "Checks for and applies security intelligence using the configured update sources."))
            return new(SecurityOperationStatus.Skipped, $"{label}: native authorization was not granted.", [], null);

        UpdateProgress(0, 1, null, $"Requesting operation-specific elevation for {label}...");
        var start = _elevatedClient.StartScopedMutatingOperation(operation);
        using var session = start.Session;
        if (start.Outcome == PrivilegedOperationStartOutcome.NotStarted)
            return new(SecurityOperationStatus.Unavailable, $"{label} did not start. {start.Error}", [], null);
        if (start.Outcome != PrivilegedOperationStartOutcome.Started || session == null || start.Payload == null ||
            start.Payload.Operation != operation || !PrivilegedOperations.TryGetRequiredScopeForOperation(operation, out var scope) ||
            session.Scope != scope)
            return new(SecurityOperationStatus.Inconclusive, $"{label}: elevated dispatch could not be verified.",
                [start.Error ?? "Check Defender activity before retrying."], null);

        string jobId = start.Payload.JobId;
        UpdateProgress(0, 1, null, $"Waiting for Microsoft Defender ({method})...");
        var wait = Stopwatch.StartNew();
        while (wait.Elapsed < TimeSpan.FromMinutes(15))
        {
            if (!session.TryPollJob(jobId, out var job, out var error) || job?.JobId != jobId || job.Operation != operation)
                return new(SecurityOperationStatus.Inconclusive, $"{label}: elevated completion could not be verified.",
                    [error ?? "No correlated job response."], null, true);
            if (job.IsCompleted)
            {
                if (job.ExitCode is null || job.WasCancelled || job.PendingReconciliation || (job.ExitCode == 0 && job.Error != null))
                    return new(SecurityOperationStatus.Inconclusive, job.Error ?? $"{label}: completion unverified.", [], job.ExitCode, true);
                if (job.ExitCode != 0)
                    return new(SecurityOperationStatus.Failed, $"{label}: Defender returned 0x{job.ExitCode:X8}.",
                        [job.Error ?? "Review Defender activity and organization policy."], job.ExitCode, true);
                return new(SecurityOperationStatus.Completed, $"{label} completed.", ["Defender status supplied fresh completion evidence."], 0, true);
            }
            await Task.Delay(500).ConfigureAwait(false);
        }
        return new(SecurityOperationStatus.Inconclusive, $"{label}: completion was not observed within the wait window.",
            ["Check Defender activity before retrying."], null, true);
    }

    private void ExecuteWinGetBatchAsync(
        string winGetExe,
        IReadOnlyList<WinGetAvailableUpdate> batch,
        string batchId,
        IDisposable updateLease)
    {
        int total = batch.Count;
        int completed = 0;
        var batchResults = new List<SecurityOperationResult>(total);
        string finalSummary = string.Empty;
        bool halted = false;
        bool refreshed = false;
        bool installerActive = false;
        var deferred = new List<string>();
        string? prerequisite = null, initiated = null, busy = null;
        string stopReason = string.Empty;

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

                DateTimeOffset intentUtc = DateTimeOffset.UtcNow;
                string instanceId = Guid.NewGuid().ToString("N");
                WindowsBootSessionInfo launchBootSession = ReadCurrentBootSessionSafe();
                var currentRecord = new DurableSoftwareUpdateOperationRecord(
                    OperationInstanceId: instanceId,
                    BatchId: batchId,
                    PackageId: pkg.PackageId,
                    PackageName: pkg.Name,
                    Source: pkg.Source,
                    InstalledVersionBefore: pkg.InstalledVersion,
                    TargetVersion: pkg.AvailableVersion,
                    ObservedInstalledVersionAfter: null,
                    CreatedAtUtc: intentUtc,
                    DispatchedAtUtc: null,
                    UpdatedAtUtc: intentUtc,
                    ProcessId: null,
                    ProcessCreationTime100ns: null,
                    ProcessCreationTimeUtc: null,
                    ExpectedExecutablePath: winGetExe,
                    DescendantProcesses: Array.Empty<TrackedUpdateProcessIdentity>(),
                    ReconciliationState: SoftwareUpdateReconciliationState.IntentPersisted,
                    IsResolved: false,
                    TerminalStatus: null,
                    ExitCode: null,
                    RestartRequired: false,
                    TerminalEvidence: null,
                    Reason: "Software update intent durably persisted before WinGet dispatch.",
                    BootId: launchBootSession.BootId);

                lock (_stateLock)
                {
                    _activeUpdateInstanceIds.Add(instanceId);
                }

                try
                {
                    // V-10 Step 1: Durably persist update intent strictly BEFORE process dispatch.
                    if (_requireDurableUpdatePersistence)
                    {
                        PersistenceWriteResult intentPersist = TryCommitDurableUpdateTransition(currentRecord);
                        if (!intentPersist.Succeeded)
                        {
                            string err = intentPersist.Error ?? "Failed to persist durable software update intent.";
                            var blockedRes = CreateResult(
                                kind: SecurityOperationKind.WinGetPackageUpdate,
                                targetId: pkg.PackageId,
                                displayName: $"{pkg.Name} ({pkg.PackageId})",
                                status: SecurityOperationStatus.Failed,
                                started: intentUtc,
                                completed: DateTimeOffset.UtcNow,
                                durationMs: 0,
                                usedElevation: false,
                                exitCode: null,
                                verBefore: pkg.InstalledVersion,
                                verTarget: pkg.AvailableVersion,
                                verAfter: null,
                                restartRequired: false,
                                dataSource: "VERGIL Durable Update Guard",
                                summary: $"Blocked before dispatch for {pkg.PackageId}: failed to durably persist update intent ({err}).",
                                details: [err, "WinGet was NOT launched because durable intent persistence failed."],
                                rawOutput: null,
                                reconciliationState: SoftwareUpdateReconciliationState.ConfirmedLaunchFailure);
                            RecordResult(blockedRes);
                            batchResults.Add(blockedRes);
                            completed++;
                            halted = true;
                            stopReason = "intentPersistence";
                            finalSummary = $"WinGet update batch stopped before dispatching {pkg.PackageId}: durable intent persistence failed ({err}).";
                            break;
                        }
                    }

                    // V-10 Step 2: Durably record Dispatching boundary immediately before launch.
                    DateTimeOffset started = DateTimeOffset.UtcNow;
                    currentRecord = currentRecord with
                    {
                        DispatchedAtUtc = started,
                        UpdatedAtUtc = started,
                        ReconciliationState = SoftwareUpdateReconciliationState.Dispatching,
                        Reason = "Dispatching standard-user WinGet upgrade process."
                    };
                    if (_requireDurableUpdatePersistence)
                    {
                        PersistenceWriteResult dispatchPersist = TryCommitDurableUpdateTransition(currentRecord);
                        if (!dispatchPersist.Succeeded)
                        {
                            string err = dispatchPersist.Error ?? "Failed to record dispatch boundary.";
                            _ = TryCommitDurableUpdateTransition(currentRecord with
                            {
                                UpdatedAtUtc = DateTimeOffset.UtcNow,
                                ReconciliationState = SoftwareUpdateReconciliationState.ConfirmedLaunchFailure,
                                IsResolved = true,
                                TerminalStatus = SecurityOperationStatus.Failed,
                                TerminalEvidence = "ConfirmedLaunchFailure (aborted before process launch)",
                                Reason = err
                            });
                            var blockedRes = CreateResult(
                                SecurityOperationKind.WinGetPackageUpdate,
                                pkg.PackageId,
                                $"{pkg.Name} ({pkg.PackageId})",
                                SecurityOperationStatus.Failed,
                                started,
                                DateTimeOffset.UtcNow,
                                0,
                                false,
                                null,
                                pkg.InstalledVersion,
                                pkg.AvailableVersion,
                                null,
                                false,
                                "VERGIL Durable Update Guard",
                                $"Blocked before dispatch for {pkg.PackageId}: unable to persist dispatch boundary ({err}).",
                                [err],
                                null,
                                SoftwareUpdateReconciliationState.ConfirmedLaunchFailure);
                            RecordResult(blockedRes);
                            batchResults.Add(blockedRes);
                            completed++;
                            halted = true;
                            stopReason = "dispatchPersistence";
                            finalSummary = $"WinGet update batch stopped before launching {pkg.PackageId}: dispatch boundary persistence failed ({err})";
                            break;
                        }
                    }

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

                    CommandExecutionOutput output;
                    bool runningPersistFailed = false;
                    string? runningPersistError = null;
                    try
                    {
                        output = _runner.RunProcessWithTracking(
                            winGetExe,
                            args,
                            _winGetOperationTimeout,
                            onProcessStarted: (pid, creation100ns, creationUtc) =>
                            {
                                currentRecord = currentRecord with
                                {
                                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                                    ProcessId = pid,
                                    ProcessCreationTime100ns = creation100ns,
                                    ProcessCreationTimeUtc = creationUtc,
                                    ReconciliationState = SoftwareUpdateReconciliationState.Running,
                                    Reason = $"WinGet process PID {pid} started."
                                };
                                PersistRunning();
                            },
                            onProcessObservation: (children, incomplete) =>
                            {
                                currentRecord = currentRecord with
                                {
                                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                                    DescendantProcesses = MergeDescendants(currentRecord.DescendantProcesses, children),
                                    ProcessTreeObservationIncomplete = currentRecord.ProcessTreeObservationIncomplete || incomplete
                                };
                                PersistRunning();
                            });

                        void PersistRunning()
                        {
                            PersistenceWriteResult runPersist = TryCommitDurableUpdateTransition(currentRecord);
                            if (_requireDurableUpdatePersistence && !runPersist.Succeeded)
                            {
                                runningPersistFailed = true;
                                runningPersistError = runPersist.Error ?? "Failed to persist durable Running state after WinGet process start.";
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        output = new CommandExecutionOutput(
                            Started: true,
                            ExitCode: -1,
                            StdOut: string.Empty,
                            StdErr: string.Empty,
                            LaunchError: $"Lost process acknowledgement / runner exception after dispatch: {ex.Message}",
                            TimedOut: false,
                            CommunicationFailed: true,
                            ProcessId: currentRecord.ProcessId,
                            ProcessCreationTime100ns: currentRecord.ProcessCreationTime100ns,
                            ProcessCreationTimeUtc: currentRecord.ProcessCreationTimeUtc,
                            ProcessTreeObservationIncomplete: true,
                            OutputObservationFailed: true,
                            ObservationFailureDetail: ex.Message);
                    }

                    sw.Stop();
                    DateTimeOffset finished = DateTimeOffset.UtcNow;

                    // Only the post-exit inspection reports still-active children. Timeout and
                    // communication failures can return identities observed earlier in the run.
                    installerActive = output.Started && !output.TimedOut && !output.CommunicationFailed
                        && !output.LaunchUncertain && output.ActiveDescendants is { Count: > 0 };
                    currentRecord = currentRecord with
                    {
                        UpdatedAtUtc = finished,
                        RecoveryReason = installerActive ? UpdateRecoveryReason.InstallerActive : null,
                        ProcessId = output.ProcessId ?? currentRecord.ProcessId,
                        ProcessCreationTime100ns = output.ProcessCreationTime100ns ?? currentRecord.ProcessCreationTime100ns,
                        ProcessCreationTimeUtc = output.ProcessCreationTimeUtc ?? currentRecord.ProcessCreationTimeUtc,
                        ExpectedExecutablePath = output.ExecutedImagePath ?? currentRecord.ExpectedExecutablePath,
                        DescendantProcesses = output.ActiveDescendants is { Count: > 0 }
                            ? MergeDescendants(currentRecord.DescendantProcesses, output.ActiveDescendants)
                            : currentRecord.DescendantProcesses,
                        ProcessTreeObservationIncomplete = currentRecord.ProcessTreeObservationIncomplete
                            || output.ProcessTreeObservationIncomplete
                            || output.HasUnverifiableDescendant
                    };

                    // Branch 1: Confirmed pre-dispatch launch failure ONLY (strictly no process created, no uncertain dispatch,
                    // no communication/observation failure, no PID/descendant evidence).
                    if (!output.Started
                        && !output.LaunchUncertain
                        && !output.TimedOut
                        && !output.CommunicationFailed
                        && !output.OutputObservationFailed
                        && !output.HasUnverifiableDescendant
                        && !output.ProcessTreeObservationIncomplete
                        && !runningPersistFailed
                        && !currentRecord.ProcessId.HasValue
                        && (currentRecord.DescendantProcesses is null || currentRecord.DescendantProcesses.Count == 0))
                    {
                        string launchErr = output.LaunchError ?? "Unable to launch verified winget.exe.";
                        DurableSoftwareUpdateOperationRecord launchFailRecord = currentRecord with
                        {
                            ReconciliationState = SoftwareUpdateReconciliationState.ConfirmedLaunchFailure,
                            IsResolved = true,
                            TerminalStatus = SecurityOperationStatus.Failed,
                            TerminalEvidence = $"ConfirmedLaunchFailure: {launchErr}",
                            Reason = launchErr
                        };

                        PersistenceWriteResult commit = TryCommitDurableUpdateTransition(launchFailRecord);
                        if (!commit.Succeeded)
                        {
                            halted = true;
                            HandleTerminalPersistenceFailure(pkg, currentRecord, started, finished, sw.ElapsedMilliseconds, commit.Error, batchResults);
                            stopReason = "terminalPersistence";
                            finalSummary = $"Stopped WinGet batch after durable persistence failure for {pkg.PackageId}; incompatible-operation protection retained.";
                            break;
                        }

                        var failRes = CreateResult(
                            SecurityOperationKind.WinGetPackageUpdate,
                            pkg.PackageId,
                            $"{pkg.Name} ({pkg.PackageId})",
                            SecurityOperationStatus.Failed,
                            started,
                            finished,
                            sw.ElapsedMilliseconds,
                            usedElevation: false,
                            exitCode: null,
                            verBefore: pkg.InstalledVersion,
                            verTarget: pkg.AvailableVersion,
                            verAfter: null,
                            restartRequired: false,
                            dataSource: FormatWinGetDataSource(pkg),
                            summary: $"Failed to launch WinGet for {pkg.PackageId}: {launchErr}",
                            details: [launchErr],
                            rawOutput: WinGetOutputParser.CleanTerminalOutput(CombineOutput(output.StdOut, output.StdErr)),
                            reconciliationState: SoftwareUpdateReconciliationState.ConfirmedLaunchFailure);
                        RecordResult(failRes);
                        batchResults.Add(failRes);
                        completed++;
                        continue;
                    }

                    // Branch 2: Timeout while process/descendants may still be active -> STOP BATCH IMMEDIATELY!
                    if (output.TimedOut)
                    {
                        string reason = output.LaunchError
                            ?? $"WinGet update for {pkg.PackageId} exceeded the wait window and was NOT forcibly terminated; execution may still be active.";
                        DurableSoftwareUpdateOperationRecord timedOutRecord = currentRecord with
                        {
                            ReconciliationState = SoftwareUpdateReconciliationState.TimedOutPendingReconciliation,
                            IsResolved = false,
                            Reason = reason
                        };
                        _ = TryCommitDurableUpdateTransition(timedOutRecord);
                        UpsertInMemoryUnresolved(timedOutRecord);

                        var pendingRes = CreateResult(
                            SecurityOperationKind.WinGetPackageUpdate,
                            pkg.PackageId,
                            $"{pkg.Name} ({pkg.PackageId})",
                            SecurityOperationStatus.PendingReconciliation,
                            started,
                            finished,
                            sw.ElapsedMilliseconds,
                            usedElevation: false,
                            exitCode: null,
                            verBefore: pkg.InstalledVersion,
                            verTarget: pkg.AvailableVersion,
                            verAfter: null,
                            restartRequired: false,
                            dataSource: FormatWinGetDataSource(pkg),
                            summary: $"Update for {pkg.PackageId} timed out and remains PendingReconciliation (process was NOT terminated). Remaining packages were not started.",
                            details:
                            [
                                reason,
                                $"Remaining {Math.Max(0, total - i - 1)} package(s) in this batch were withheld to prevent overlapping installations.",
                                "Run 'Verify Update Status' later for read-only reconciliation once the installer finishes."
                            ],
                            rawOutput: WinGetOutputParser.CleanTerminalOutput(CombineOutput(output.StdOut, output.StdErr)),
                            reconciliationState: SoftwareUpdateReconciliationState.TimedOutPendingReconciliation);
                        RecordResult(pendingRes);
                        batchResults.Add(pendingRes);
                        halted = true;
                        stopReason = "timeout";
                        finalSummary = $"Stopped WinGet batch at {pkg.PackageId} (TimedOutPendingReconciliation); {Math.Max(0, total - i - 1)} subsequent package(s) were not started.";
                        break;
                    }

                    // Branch 3: Uncertain dispatch, communication/observation failure, output drain failure, or durable Running persistence failure -> STOP BATCH IMMEDIATELY!
                    if (!output.Started || output.LaunchUncertain || output.CommunicationFailed || output.OutputObservationFailed || runningPersistFailed)
                    {
                        string reason = output.LaunchError
                            ?? output.ObservationFailureDetail
                            ?? runningPersistError
                            ?? $"Lost process acknowledgement or observation failure for {pkg.PackageId} after dispatch.";
                        DurableSoftwareUpdateOperationRecord commFailRecord = currentRecord with
                        {
                            ReconciliationState = SoftwareUpdateReconciliationState.CommunicationOrObservationFailed,
                            IsResolved = false,
                            Reason = reason
                        };
                        _ = TryCommitDurableUpdateTransition(commFailRecord);
                        UpsertInMemoryUnresolved(commFailRecord);

                        var pendingRes = CreateResult(
                            SecurityOperationKind.WinGetPackageUpdate,
                            pkg.PackageId,
                            $"{pkg.Name} ({pkg.PackageId})",
                            SecurityOperationStatus.PendingReconciliation,
                            started,
                            finished,
                            sw.ElapsedMilliseconds,
                            usedElevation: false,
                            exitCode: null,
                            verBefore: pkg.InstalledVersion,
                            verTarget: pkg.AvailableVersion,
                            verAfter: null,
                            restartRequired: false,
                            dataSource: FormatWinGetDataSource(pkg),
                            summary: $"Update for {pkg.PackageId} encountered a post-dispatch communication or observation failure and remains PendingReconciliation. Remaining packages were not started.",
                            details:
                            [
                                reason,
                                "VERGIL does not automatically retry indeterminate updates or terminate active installers."
                            ],
                            rawOutput: WinGetOutputParser.CleanTerminalOutput(CombineOutput(output.StdOut, output.StdErr)),
                            reconciliationState: SoftwareUpdateReconciliationState.CommunicationOrObservationFailed);
                        RecordResult(pendingRes);
                        batchResults.Add(pendingRes);
                        halted = true;
                        stopReason = runningPersistFailed ? "runningPersistence" : "observation";
                        finalSummary = runningPersistFailed
                            ? $"Failed to persist the running state for {pkg.PackageId} ({runningPersistError}). Protection retained."
                            : $"Stopped WinGet batch at {pkg.PackageId} (CommunicationOrObservationFailed); subsequent packages were not started.";
                        break;
                    }

                    // Branch 4: Active installer descendant(s), unverifiable descendant(s), or incomplete process-tree observation -> STOP BATCH IMMEDIATELY!
                    if ((output.ActiveDescendants is { Count: > 0 })
                        || output.HasUnverifiableDescendant
                        || currentRecord.ProcessTreeObservationIncomplete)
                    {
                        // Report explicit stop codes even when installer activity remains unresolved.
                        // This never establishes termination, a deferral, or package success.
                        if (output.ExitCode == WinGetOutputParser.ExitRebootRequiredForInstall) prerequisite = pkg.PackageId;
                        if (output.ExitCode is WinGetOutputParser.ExitRebootInitiated or WinGetOutputParser.ExitMsiRebootInitiated)
                            initiated = pkg.PackageId;
                        if (output.ExitCode is WinGetOutputParser.ExitInstallInProgress or 1618) busy = pkg.PackageId;

                        string descSummary = output.ActiveDescendants is { Count: > 0 }
                            ? string.Join(", ", output.ActiveDescendants.Select(d => $"{d.ExecutableName ?? "installer"} (PID {d.ProcessId})"))
                            : (output.ObservationFailureDetail ?? "unverifiable or incomplete installer process-tree observation");
                        string reason = (output.ActiveDescendants is { Count: > 0 })
                            ? $"WinGet exited for {pkg.PackageId}, but installer descendant process(es) remain active: {descSummary}."
                            : $"WinGet exited for {pkg.PackageId}, but installer descendant completion could not be verified ({descSummary}).";
                        DurableSoftwareUpdateOperationRecord descActiveRecord = currentRecord with
                        {
                            ReconciliationState = SoftwareUpdateReconciliationState.IndeterminatePendingReconciliation,
                            IsResolved = false,
                            ExitCode = output.ExitCode,
                            ProcessTreeObservationIncomplete = currentRecord.ProcessTreeObservationIncomplete
                                || output.ProcessTreeObservationIncomplete
                                || output.HasUnverifiableDescendant,
                            Reason = reason
                        };
                        _ = TryCommitDurableUpdateTransition(descActiveRecord);
                        UpsertInMemoryUnresolved(descActiveRecord);

                        var pendingRes = CreateResult(
                            SecurityOperationKind.WinGetPackageUpdate,
                            pkg.PackageId,
                            $"{pkg.Name} ({pkg.PackageId})",
                            SecurityOperationStatus.PendingReconciliation,
                            started,
                            finished,
                            sw.ElapsedMilliseconds,
                            usedElevation: false,
                            exitCode: output.ExitCode,
                            verBefore: pkg.InstalledVersion,
                            verTarget: pkg.AvailableVersion,
                            verAfter: null,
                            restartRequired: false,
                            dataSource: FormatWinGetDataSource(pkg),
                            summary: $"Update for {pkg.PackageId} remains PendingReconciliation because installer descendant completion is active or unverifiable ({descSummary}).",
                            details:
                            [
                                reason,
                                "VERGIL will not start subsequent updates or infer completion while installer descendants are active or unverifiable."
                            ],
                            rawOutput: WinGetOutputParser.CleanTerminalOutput(CombineOutput(output.StdOut, output.StdErr)),
                            reconciliationState: SoftwareUpdateReconciliationState.IndeterminatePendingReconciliation);
                        RecordResult(pendingRes);
                        batchResults.Add(pendingRes);
                        halted = true;
                        stopReason = "descendants";
                        finalSummary = $"Stopped WinGet batch at {pkg.PackageId}: installer descendant completion is active or unverifiable.";
                        break;
                    }

                    // Branch 5: Confirmed terminal WinGet process exit with no active descendants.
                    // Obtain fresh package-version observation BEFORE reporting an installed version!
                    var classified = WinGetOutputParser.ClassifyWinGetUpgradeResult(
                        pkg.PackageId, pkg.AvailableVersion, output.ExitCode, output.StdOut, output.StdErr);
                    if (!string.IsNullOrWhiteSpace(output.LaunchError) && classified.AllowsNextPackage)
                    {
                        classified = new(SecurityOperationStatus.Failed, WindowsRestartDisposition.None,
                            $"Failed to run WinGet for {pkg.PackageId}: {output.LaunchError}", [output.LaunchError]);
                    }
                    if (classified.Restart == WindowsRestartDisposition.Deferred) deferred.Add(pkg.PackageId);
                    if (classified.Restart == WindowsRestartDisposition.Prerequisite) prerequisite = pkg.PackageId;
                    if (classified.Restart == WindowsRestartDisposition.Initiated) initiated = pkg.PackageId;
                    if (classified.InstallerBusy) busy = pkg.PackageId;

                    // Avoid even a read-only WinGet launch when a restart or competing install blocks dispatch.
                    InstalledPackageVersionObservation versionObs = new(false, false, null);
                    if (classified.AllowsNextPackage)
                    {
                        try
                        {
                            versionObs = _packageVersionProvider.QueryInstalledVersion(winGetExe, pkg.PackageId, pkg.Source);
                        }
                        catch (Exception ex)
                        {
                            versionObs = new InstalledPackageVersionObservation(false, false, null, ex.Message);
                        }
                    }

                    string? observedAfter = versionObs.QuerySucceeded && versionObs.PackageFound
                        ? versionObs.ObservedVersion
                        : null;

                    SecurityOperationStatus finalStatus = classified.Status;
                    string finalPkgSummary = classified.Summary;
                    var finalDetails = classified.Details.ToList();

                    if (classified.Status == SecurityOperationStatus.Completed)
                    {
                        if (!versionObs.QuerySucceeded || string.IsNullOrWhiteSpace(observedAfter))
                        {
                            // V-10: Never substitute TargetVersion for an unobserved installed version!
                            finalStatus = SecurityOperationStatus.Inconclusive;
                            observedAfter = null;
                            finalPkgSummary = $"{pkg.PackageId} exited cleanly, but fresh installed-version observation failed ({versionObs.ErrorMessage ?? "version unobserved"}).";
                            finalDetails.Add($"Version observation failed: {versionObs.ErrorMessage ?? "unable to confirm installed version"}. VERGIL did not substitute requested target '{pkg.AvailableVersion}'.");
                        }
                        else if (!string.Equals(observedAfter, pkg.AvailableVersion, StringComparison.OrdinalIgnoreCase))
                        {
                            // V-10: Observed installed version differs from requested target!
                            finalStatus = SecurityOperationStatus.Inconclusive;
                            finalPkgSummary = $"{pkg.PackageId} exited cleanly, but fresh inspection observed installed version {observedAfter} instead of requested target {pkg.AvailableVersion}.";
                            finalDetails.Add($"Observed installed version '{observedAfter}' differs from requested target '{pkg.AvailableVersion}'.");
                        }
                        else
                        {
                            finalDetails.Add($"WinGet reported installation success and fresh WinGet inspection observed installed version '{observedAfter}' (supporting evidence; VERGIL does not claim verification of every possible third-party installer side effect).");
                        }
                    }
                    else if (classified.Status == SecurityOperationStatus.RestartRequired
                        && !string.Equals(observedAfter, pkg.AvailableVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        finalStatus = SecurityOperationStatus.Inconclusive;
                        finalPkgSummary += $" Target version {pkg.AvailableVersion} is unverified. Check again after Windows restarts.";
                        finalDetails.Add(versionObs.ErrorMessage ?? $"Observed installed version: {observedAfter ?? "unobserved"}.");
                    }
                    else if (versionObs.QuerySucceeded && !string.IsNullOrWhiteSpace(observedAfter))
                    {
                        finalDetails.Add($"Fresh WinGet inspection observed installed version: {observedAfter}.");
                    }
                    else if (!versionObs.QuerySucceeded && !string.IsNullOrWhiteSpace(versionObs.ErrorMessage))
                    {
                        finalDetails.Add($"Fresh installed-version observation unavailable ({versionObs.ErrorMessage}).");
                    }

                    SoftwareUpdateReconciliationState terminalState = finalStatus switch
                    {
                        SecurityOperationStatus.Completed => SoftwareUpdateReconciliationState.Completed,
                        SecurityOperationStatus.RestartRequired => SoftwareUpdateReconciliationState.RestartRequired,
                        SecurityOperationStatus.Skipped => SoftwareUpdateReconciliationState.Skipped,
                        SecurityOperationStatus.Failed => SoftwareUpdateReconciliationState.Failed,
                        _ => SoftwareUpdateReconciliationState.Inconclusive
                    };

                    DurableSoftwareUpdateOperationRecord terminalRecord = currentRecord with
                    {
                        UpdatedAtUtc = DateTimeOffset.UtcNow,
                        ObservedInstalledVersionAfter = observedAfter,
                        ReconciliationState = terminalState,
                        IsResolved = true,
                        TerminalStatus = finalStatus,
                        ExitCode = output.ExitCode,
                        RestartRequired = classified.RestartRequired,
                        RestartDisposition = classified.Restart,
                        TerminalEvidence = $"Process exited with code {output.ExitCode}; fresh version observation: {observedAfter ?? "unobserved"}.",
                        Reason = finalPkgSummary
                    };

                    // V-10: Require durable terminal-state commitment BEFORE releasing incompatible-operation protection!
                    PersistenceWriteResult terminalCommit = TryCommitDurableUpdateTransition(terminalRecord);
                    if (!terminalCommit.Succeeded)
                    {
                        halted = true;
                        HandleTerminalPersistenceFailure(pkg, currentRecord with
                        {
                            ObservedInstalledVersionAfter = observedAfter,
                            ExitCode = output.ExitCode,
                            RestartRequired = classified.RestartRequired,
                            RestartDisposition = classified.Restart
                        }, started, finished, sw.ElapsedMilliseconds, terminalCommit.Error, batchResults);
                        stopReason = "terminalPersistence";
                        finalSummary = $"Stopped WinGet batch at {pkg.PackageId}: durable terminal persistence failed; incompatible-operation protection retained.";
                        break;
                    }

                    var res = CreateResult(
                        kind: SecurityOperationKind.WinGetPackageUpdate,
                        targetId: pkg.PackageId,
                        displayName: $"{pkg.Name} ({pkg.PackageId})",
                        status: finalStatus,
                        started: started,
                        completed: finished,
                        durationMs: sw.ElapsedMilliseconds,
                        usedElevation: false, // WinGet ALWAYS runs under standard user; trusted installers request UAC themselves.
                        exitCode: output.ExitCode,
                        verBefore: pkg.InstalledVersion,
                        verTarget: pkg.AvailableVersion,
                        verAfter: observedAfter,
                        restartRequired: classified.RestartRequired,
                        dataSource: FormatWinGetDataSource(pkg),
                        summary: finalPkgSummary,
                        details: finalDetails,
                        rawOutput: WinGetOutputParser.CleanTerminalOutput(CombineOutput(output.StdOut, output.StdErr)),
                        reconciliationState: terminalState) with { RestartDisposition = classified.Restart };

                    lock (_stateLock)
                    {
                        _outcomes.Insert(0, terminalRecord);
                    }
                    RecordResult(res);
                    batchResults.Add(res);
                    completed++;
                    if (!classified.AllowsNextPackage)
                    {
                        halted = true;
                        finalSummary = string.Empty;
                        break;
                    }
                }
                finally
                {
                    lock (_stateLock)
                    {
                        _activeUpdateInstanceIds.Remove(instanceId);
                    }
                }
            }

            if (!halted)
            {
                // Refresh installed/available versions via WinGet discovery only when batch finished cleanly without unresolved operations.
                UpdateProgress(completed, total, 95, "Refreshing available WinGet updates after installation...");
                try
                {
                    _ = DiscoverWinGetUpdates();
                    refreshed = true;
                }
                catch
                {
                    // Preserve completed batch results even if post-update refresh fails transiently.
                }
            }
        }
        catch (Exception ex)
        {
            halted = true;
            stopReason = "unexpected";
            finalSummary = $"WinGet update batch stopped unexpectedly: {ex.Message}";
        }
        finally
        {
            updateLease.Dispose();
            // Each processed package has one outcome, including a failed pre-launch guard.
            // Only the untouched tail of the sequential selection is withheld.
            var withheld = batch.Skip(batchResults.Count).Select(p => p.PackageId).ToArray();
            int Count(SecurityOperationStatus status) => batchResults.Count(r => r.Status == status);
            int verified = Count(SecurityOperationStatus.Completed) + Count(SecurityOperationStatus.RestartRequired);
            int failed = Count(SecurityOperationStatus.Failed);
            int skipped = Count(SecurityOperationStatus.Skipped);
            int inconclusive = Count(SecurityOperationStatus.Inconclusive);
            int pending = Count(SecurityOperationStatus.PendingReconciliation);
            string deferredIds = string.Join(", ", deferred);
            string withheldIds = string.Join(", ", withheld);
            var parameters = new Dictionary<string, string>
            {
                ["verified"] = verified.ToString(CultureInfo.InvariantCulture),
                ["failed"] = failed.ToString(CultureInfo.InvariantCulture),
                ["skipped"] = skipped.ToString(CultureInfo.InvariantCulture),
                ["inconclusive"] = inconclusive.ToString(CultureInfo.InvariantCulture),
                ["pending"] = pending.ToString(CultureInfo.InvariantCulture),
                ["deferred"] = deferredIds,
                ["prerequisite"] = prerequisite ?? "",
                ["initiated"] = initiated ?? "",
                ["busy"] = busy ?? "",
                ["withheld"] = withheldIds,
                ["withheldCount"] = withheld.Length.ToString(CultureInfo.InvariantCulture),
                ["stopReason"] = stopReason,
                ["stopPackage"] = halted ? batchResults.LastOrDefault()?.TargetId ?? "" : "",
                ["halted"] = halted ? "1" : "0"
            };
            if (installerActive) parameters["installerActive"] = "1";
            finalSummary = $"{verified} succeeded (verified), {failed} failed, {skipped} skipped, "
                + $"{inconclusive} inconclusive, {pending} pending reconciliation, {withheld.Length} withheld"
                + (withheld.Length > 0 ? $" ({withheldIds})" : "") + "."
                + (deferred.Count > 0 ? $" Windows restart required to finish installation of {deferredIds}." : "")
                + (prerequisite is not null ? $" Windows must restart before installation of {prerequisite}." : "")
                + (initiated is not null ? $" The installer for {initiated} initiated a Windows restart." : "")
                + (installerActive ? " Wait for the active installer to finish and verify update status again." : "")
                + (busy is not null ? $" Another installation is already in progress and blocked {busy}." : "")
                + (halted ? $" Batch stopped. {finalSummary}".TrimEnd() : "");

            try
            {
                _notificationService?.NotifyOperationCompleted(
                    $"security:winget:{batchId}", "notif.winget.title", "notif.winget.summary", parameters,
                    "WinGet update batch", finalSummary,
                    failed > 0 ? NotificationSeverity.Critical :
                    halted || verified < total || deferred.Count > 0 ? NotificationSeverity.Warning : NotificationSeverity.Info);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Unable to publish WinGet batch notification: {ex.Message}");
            }
            lock (_stateLock)
            {
                // Retire stale selections on an early stop or if automatic discovery threw.
                if (!refreshed && _latestWinGetDiscovery is { Succeeded: true } previous)
                    _latestWinGetDiscovery = ApplySelectionPolicy(previous);
                _progress = new SecurityOperationProgress(
                    IsRunning: false,
                    ActiveKind: null,
                    ActiveLabel: null,
                    CompletedCount: completed,
                    TotalCount: total,
                    ProgressPercent: !halted && verified == total ? 100 : null,
                    StatusMessage: finalSummary,
                    StartedAtUtc: _progress.StartedAtUtc,
                    BatchSummary: parameters);
            }
        }
    }

    private void HandleTerminalPersistenceFailure(
        WinGetAvailableUpdate pkg,
        DurableSoftwareUpdateOperationRecord currentRecord,
        DateTimeOffset started,
        DateTimeOffset finished,
        long durationMs,
        string? persistError,
        List<SecurityOperationResult> batchResults)
    {
        string err = persistError ?? "Failed to durably commit terminal software update state.";
        DurableSoftwareUpdateOperationRecord unresolved = currentRecord with
        {
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            ReconciliationState = SoftwareUpdateReconciliationState.IndeterminatePendingReconciliation,
            IsResolved = false,
            Reason = $"Terminal update state could not be durably persisted ({err}); retaining incompatible-operation protection until reconciled."
        };
        UpsertInMemoryUnresolved(unresolved);

        var pendingRes = CreateResult(
            SecurityOperationKind.WinGetPackageUpdate,
            pkg.PackageId,
            $"{pkg.Name} ({pkg.PackageId})",
            SecurityOperationStatus.PendingReconciliation,
            started,
            finished,
            durationMs,
            usedElevation: false,
            exitCode: currentRecord.ExitCode,
            verBefore: pkg.InstalledVersion,
            verTarget: pkg.AvailableVersion,
            verAfter: currentRecord.ObservedInstalledVersionAfter,
            restartRequired: currentRecord.RestartRequired,
            dataSource: FormatWinGetDataSource(pkg),
            summary: $"Update for {pkg.PackageId} could not durably commit terminal state ({err}); incompatible-operation protection remains active.",
            details: [err, "Run 'Verify Update Status' once local SQLite storage is healthy."],
            rawOutput: null,
            reconciliationState: SoftwareUpdateReconciliationState.IndeterminatePendingReconciliation)
            with { RestartDisposition = currentRecord.RestartDisposition };
        RecordResult(pendingRes);
        batchResults.Add(pendingRes);
    }

    private PersistenceWriteResult TryCommitDurableUpdateTransition(DurableSoftwareUpdateOperationRecord record)
    {
        if (_persistenceStore is null)
        {
            return _requireDurableUpdatePersistence
                ? new PersistenceWriteResult(false, "Durable persistence store is unavailable.")
                : new PersistenceWriteResult(true);
        }

        try
        {
            return _persistenceStore.SaveSoftwareUpdateOperationDurable(record);
        }
        catch (Exception ex)
        {
            return new PersistenceWriteResult(false, $"Durable software update persistence failed: {ex.Message}");
        }
    }

    private void UpsertInMemoryUnresolved(DurableSoftwareUpdateOperationRecord record)
    {
        lock (_stateLock)
        {
            int idx = _unresolvedUpdateOperations.FindIndex(r =>
                string.Equals(r.OperationInstanceId, record.OperationInstanceId, StringComparison.Ordinal));
            if (idx >= 0)
            {
                _unresolvedUpdateOperations[idx] = MergeUnresolvedOperationRecords(_unresolvedUpdateOperations[idx], record);
            }
            else
            {
                _unresolvedUpdateOperations.Add(record);
            }
        }
    }

    /// <summary>
    /// Conservatively merges two unresolved representations of the same operation (e.g., an older durable SQLite
    /// row and a newer in-memory observation after a failed durable write), preserving all known process
    /// identities, descendants, and monotonic historical uncertainty flags (011C-R4).
    /// </summary>
    internal static DurableSoftwareUpdateOperationRecord MergeUnresolvedOperationRecords(
        DurableSoftwareUpdateOperationRecord durable,
        DurableSoftwareUpdateOperationRecord inMemory)
    {
        bool inMemoryNewer = inMemory.UpdatedAtUtc >= durable.UpdatedAtUtc;
        int durableRank = GetUnresolvedStateProgressionRank(durable.ReconciliationState);
        int inMemoryRank = GetUnresolvedStateProgressionRank(inMemory.ReconciliationState);

        SoftwareUpdateReconciliationState mergedState =
            inMemoryRank > durableRank
                ? inMemory.ReconciliationState
                : durableRank > inMemoryRank
                    ? durable.ReconciliationState
                    : (inMemoryNewer ? inMemory.ReconciliationState : durable.ReconciliationState);

        DateTimeOffset mergedUpdatedUtc = inMemoryNewer ? inMemory.UpdatedAtUtc : durable.UpdatedAtUtc;
        DateTimeOffset? mergedDispatchedUtc = durable.DispatchedAtUtc ?? inMemory.DispatchedAtUtc;
        if (durable.DispatchedAtUtc.HasValue && inMemory.DispatchedAtUtc.HasValue && inMemory.DispatchedAtUtc.Value < durable.DispatchedAtUtc.Value)
        {
            mergedDispatchedUtc = inMemory.DispatchedAtUtc;
        }

        string? mergedReason = inMemoryNewer
            ? (string.IsNullOrWhiteSpace(inMemory.Reason) ? durable.Reason : inMemory.Reason)
            : (string.IsNullOrWhiteSpace(durable.Reason) ? inMemory.Reason : durable.Reason);

        return (inMemoryNewer ? inMemory : durable) with
        {
            CreatedAtUtc = durable.CreatedAtUtc <= inMemory.CreatedAtUtc ? durable.CreatedAtUtc : inMemory.CreatedAtUtc,
            DispatchedAtUtc = mergedDispatchedUtc,
            UpdatedAtUtc = mergedUpdatedUtc,
            ProcessId = durable.ProcessId ?? inMemory.ProcessId,
            ProcessCreationTime100ns = durable.ProcessCreationTime100ns ?? inMemory.ProcessCreationTime100ns,
            ProcessCreationTimeUtc = durable.ProcessCreationTimeUtc ?? inMemory.ProcessCreationTimeUtc,
            ExpectedExecutablePath = !string.IsNullOrWhiteSpace(durable.ExpectedExecutablePath)
                ? durable.ExpectedExecutablePath
                : inMemory.ExpectedExecutablePath,
            ObservedInstalledVersionAfter = inMemoryNewer
                ? (inMemory.ObservedInstalledVersionAfter ?? durable.ObservedInstalledVersionAfter)
                : (durable.ObservedInstalledVersionAfter ?? inMemory.ObservedInstalledVersionAfter),
            DescendantProcesses = MergeDescendants(durable.DescendantProcesses, inMemory.DescendantProcesses),
            ReconciliationState = mergedState,
            IsResolved = false,
            ExitCode = inMemoryNewer ? (inMemory.ExitCode ?? durable.ExitCode) : (durable.ExitCode ?? inMemory.ExitCode),
            RestartRequired = durable.RestartRequired || inMemory.RestartRequired,
            RestartDisposition = inMemory.RestartDisposition != WindowsRestartDisposition.None
                ? inMemory.RestartDisposition : durable.RestartDisposition,
            Reason = mergedReason,
            DescendantEvidenceCorrupted = durable.DescendantEvidenceCorrupted || inMemory.DescendantEvidenceCorrupted,
            ProcessTreeObservationIncomplete = durable.ProcessTreeObservationIncomplete || inMemory.ProcessTreeObservationIncomplete,
            BootId = durable.BootId ?? inMemory.BootId,
            RebootEvidenceRequired = durable.RebootEvidenceRequired || inMemory.RebootEvidenceRequired,
            RebootEvidenceEstablished = durable.RebootEvidenceEstablished && inMemory.RebootEvidenceEstablished
        };
    }

    private static int GetUnresolvedStateProgressionRank(SoftwareUpdateReconciliationState state) => state switch
    {
        SoftwareUpdateReconciliationState.IntentPersisted => 0,
        SoftwareUpdateReconciliationState.Dispatching => 1,
        SoftwareUpdateReconciliationState.Running => 2,
        SoftwareUpdateReconciliationState.TimedOutPendingReconciliation => 3,
        SoftwareUpdateReconciliationState.CommunicationOrObservationFailed => 3,
        SoftwareUpdateReconciliationState.IndeterminatePendingReconciliation => 3,
        _ => 3
    };

    private static IReadOnlyList<TrackedUpdateProcessIdentity> MergeDescendants(
        IReadOnlyList<TrackedUpdateProcessIdentity>? existing,
        IReadOnlyList<TrackedUpdateProcessIdentity>? discovered)
    {
        var map = new Dictionary<(int Pid, long CreationTime100ns), TrackedUpdateProcessIdentity>();
        if (existing is not null)
        {
            foreach (var d in existing) map[(d.ProcessId, d.CreationTime100ns)] = d;
        }
        if (discovered is not null)
        {
            foreach (var d in discovered) map[(d.ProcessId, d.CreationTime100ns)] = d;
        }
        return map.Values.ToList();
    }

    private static string FormatWinGetDataSource(WinGetAvailableUpdate pkg) =>
        $"Windows Package Manager (winget upgrade --id {pkg.PackageId} --exact --source {pkg.Source} --version {pkg.AvailableVersion})";

    private static WinGetCapabilityInfo BuildCapabilityFromIdentity(WinGetTrustedIdentityResult identity) =>
        identity.IsTrusted
            ? new WinGetCapabilityInfo(
                IsAvailable: true,
                Version: identity.PackageVersion,
                ExecutablePath: identity.VerifiedExecutablePath,
                ConfiguredSources: ["winget", "msstore"],
                UnavailableReason: null,
                PackageFullName: identity.PackageFullName,
                TrustVerificationSummary: identity.TrustSummary,
                RevocationCheckedOnline: identity.RevocationCheckedOnline,
                DirectExecutionWithheld: false)
            : new WinGetCapabilityInfo(
                IsAvailable: false,
                Version: null,
                ExecutablePath: null,
                ConfiguredSources: Array.Empty<string>(),
                UnavailableReason: identity.RejectionReason ?? "Verified Microsoft Windows Package Manager (winget.exe) was not detected on this system.",
                PackageFullName: null,
                TrustVerificationSummary: identity.TrustSummary,
                RevocationCheckedOnline: false,
                DirectExecutionWithheld: false);

    private void ProbeWinGetCapabilityLight()
    {
        WinGetTrustedIdentityResult identity = _runner.ResolveTrustedWinGetIdentity();
        lock (_stateLock)
        {
            _winGetCapability = BuildCapabilityFromIdentity(identity);
        }
    }

    private WinGetCapabilityInfo ProbeWinGetCapabilityDetailed()
    {
        WinGetTrustedIdentityResult identity = _runner.ResolveTrustedWinGetIdentity();
        if (!identity.IsTrusted || string.IsNullOrWhiteSpace(identity.VerifiedExecutablePath))
        {
            return BuildCapabilityFromIdentity(identity);
        }

        string exe = identity.VerifiedExecutablePath;
        string? version = identity.PackageVersion;
        if (string.IsNullOrWhiteSpace(version))
        {
            CommandExecutionOutput verOut = _runner.RunProcess(exe, ["--version"], TimeSpan.FromSeconds(10));
            if (!verOut.Started || verOut.TimedOut || verOut.ExitCode != 0)
            {
                return new WinGetCapabilityInfo(
                    IsAvailable: false,
                    Version: null,
                    ExecutablePath: exe,
                    ConfiguredSources: Array.Empty<string>(),
                    UnavailableReason: $"Unable to query WinGet version: {verOut.LaunchError ?? verOut.StdErr}",
                    PackageFullName: identity.PackageFullName,
                    TrustVerificationSummary: identity.TrustSummary,
                    RevocationCheckedOnline: identity.RevocationCheckedOnline,
                    DirectExecutionWithheld: false);
            }
            version = WinGetOutputParser.CleanTerminalOutput(verOut.StdOut).Split('\n').FirstOrDefault()?.Trim() ?? "Unknown";
        }

        return new WinGetCapabilityInfo(
            IsAvailable: true,
            Version: version,
            ExecutablePath: exe,
            ConfiguredSources: ["winget", "msstore"],
            UnavailableReason: null,
            PackageFullName: identity.PackageFullName,
            TrustVerificationSummary: identity.TrustSummary,
            RevocationCheckedOnline: identity.RevocationCheckedOnline,
            DirectExecutionWithheld: false);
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
        _ = RecordResultWithActivityStatus(result);
    }

    private PersistenceWriteResult RecordResultWithActivityStatus(
        SecurityOperationResult result,
        string? overrideEventType = null,
        string? overrideActivityTitle = null,
        string? overrideActivityDetails = null)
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
            if (_persistenceStore is not null)
            {
                PersistenceWriteResult writeRes = _persistenceStore.TryRecordSecurityUpdateResult(result);
                if (!writeRes.Succeeded)
                {
                    Trace.TraceWarning($"[VERGIL] Security/update result persistence rejected/failed for '{result.TargetId}': {writeRes.Error}");
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[VERGIL] Security/update result persistence threw for '{result.TargetId}': {ex.Message}");
        }

        // WinGet batches publish once in their finally block. Keep individual history and activity below.
        if (result.OperationKind != SecurityOperationKind.WinGetPackageUpdate || overrideEventType is not null)
        {
            NotificationSeverity notifSeverity = result.Status switch
            {
                SecurityOperationStatus.Failed => NotificationSeverity.Critical,
                SecurityOperationStatus.RestartRequired
                or SecurityOperationStatus.Inconclusive
                or SecurityOperationStatus.PartiallyCompleted
                or SecurityOperationStatus.PendingReconciliation => NotificationSeverity.Warning,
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
        }

        ActivitySeverity severity = result.Status switch
        {
            SecurityOperationStatus.Failed => ActivitySeverity.Critical,
            SecurityOperationStatus.RestartRequired
            or SecurityOperationStatus.Inconclusive
            or SecurityOperationStatus.PartiallyCompleted
            or SecurityOperationStatus.PendingReconciliation => ActivitySeverity.Warning,
            _ => ActivitySeverity.Info
        };

        ActivityResult actResult = result.Status switch
        {
            SecurityOperationStatus.Completed => ActivityResult.Success,
            SecurityOperationStatus.RestartRequired
            or SecurityOperationStatus.Inconclusive
            or SecurityOperationStatus.PartiallyCompleted
            or SecurityOperationStatus.PendingReconciliation => ActivityResult.Warning,
            SecurityOperationStatus.Failed => ActivityResult.Failed,
            _ => ActivityResult.Info
        };

        string eventType = overrideEventType ?? result.OperationKind switch
        {
            SecurityOperationKind.DefenderSignatureUpdate => "defender:signatureUpdate",
            SecurityOperationKind.DefenderQuickScan => "defender:quickScan",
            _ => "winget:packageUpdate"
        };

        IActivityEventSink? sink = _activitySink ?? _persistenceStore;
        if (sink is null)
        {
            return new PersistenceWriteResult(true);
        }

        try
        {
            PersistenceWriteResult actWrite = sink.TryRecordEvent(new ActivityEventCreateRequest(
                ActivityCategory.Security,
                severity,
                eventType,
                overrideActivityTitle ?? $"{result.DisplayName}: {result.Status}",
                result.Summary,
                actResult,
                overrideActivityDetails ?? $"Target={result.TargetId}; ExitCode={result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}; RestartRequired={result.RestartRequired}; ObservedAfter={result.InstalledVersionAfter ?? "unobserved"}"));
            if (!actWrite.Succeeded)
            {
                Trace.TraceWarning($"[VERGIL] Activity event persistence failed for '{eventType}' ({result.TargetId}): {actWrite.Error}");
            }
            return actWrite;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[VERGIL] Activity event persistence threw for '{eventType}' ({result.TargetId}): {ex.Message}");
            return new PersistenceWriteResult(false, ex.Message);
        }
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
                // The history table preserves the operation source but has no reconciliation-state column.
                _recentResults.AddRange(persisted.Select(r =>
                    r.OperationKind == SecurityOperationKind.WinGetPackageUpdate && r.DataSource == RecoveryDataSource
                        ? r with { ReconciliationState = SoftwareUpdateReconciliationState.UserAcknowledgedLockCleared }
                        : r));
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
        string? rawOutput,
        SoftwareUpdateReconciliationState? reconciliationState = null)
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
            RawOutputExcerpt: excerpt,
            ReconciliationState: reconciliationState);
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
        Task acceptedDefender;
        lock (_stateLock)
        {
            _disposed = true;
            acceptedDefender = _defenderTask;
        }
        // Production exit disposes services on a background thread before draining SQLite.
        acceptedDefender.GetAwaiter().GetResult();
    }
}
