using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Vergil.Core.Diagnostics;
using Vergil.Core.Maintenance;
using Vergil.Core.Privilege;
using Vergil.Core.Security;

namespace Vergil.Elevated;

/// <summary>
/// Marks an InvalidOperationException as a proven pre-execution rejection thrown strictly BEFORE
/// a privileged job is accepted, registered, or launched (R-011A-03-R2). Preserves the exact
/// InvalidOperationException runtime type while allowing PrivilegedRequestDispatcher to distinguish
/// proven pre-execution rejections from uncertain post-dispatch/post-acceptance faults without
/// inspecting free-text error messages.
/// </summary>
internal static class PreExecutionRejectionMarker
{
    private const string DataKey = "Vergil.Elevated.ProvenPreExecutionRejection";

    public static InvalidOperationException Create(string message, Exception? innerException = null)
    {
        var ex = innerException is null
            ? new InvalidOperationException(message)
            : new InvalidOperationException(message, innerException);
        ex.Data[DataKey] = true;
        return ex;
    }

    public static bool IsMarked(Exception ex) =>
        ex is InvalidOperationException && ex.Data.Contains(DataKey) && ex.Data[DataKey] is true;
}

/// <summary>
/// Strictly allowlisted elevated runner inside Vergil.Elevated for:
/// - Read-only Windows diagnostics (SFC /verifyonly, DISM CheckHealth/ScanHealth/AnalyzeComponentStore, read-only CHKDSK, fsutil dirty query)
/// - Confirmed Windows maintenance/repair servicing (DISM /StartComponentCleanup, DISM /RestoreHealth, SFC /scannow)
///
/// Servicing Lifecycle Safety:
/// - All SFC/DISM operations are launched via ServicingProcessLauncher.StartDetached (CREATE_BREAKAWAY_FROM_JOB +
///   PROC_THREAD_ATTRIBUTE_HANDLE_LIST + file-backed stdout/stderr in ACL-protected ProgramData\VERGIL\servicing).
/// - Closing VERGIL, switching monitoring modes, IPC disconnect, or worker/launcher exit NEVER kills active servicing.
/// - Non-servicing operations (chkdsk.exe, fsutil.exe) do NOT break away and remain contained inside Vergil.Launcher's Job Object.
/// - Prevents overlapping servicing operations both in-process and against any active sfc.exe / dism.exe processes.
/// </summary>
internal sealed class ElevatedDiagnosticRunner : IDisposable
{
    private const int MaxCapturedOutputChars = 32 * 1024;
    private const uint DriveFixed = 3;

    private sealed class JobState
    {
        public required string JobId { get; init; }
        public required string Operation { get; init; }
        public required bool IsServicingOperation { get; init; }
        public required bool IsUtf16Output { get; init; }
        public required DateTimeOffset StartedAtUtc { get; init; }
        public readonly object Sync = new();
        public Process? ContainedProcess;
        public ServicingProcessLauncher.DetachedServicingHandle? DetachedServicing;
        public VerifiedServicingDirectory? VerifiedServicingDir;
        public int? DetachedProcessId;
        public string? ServicingOutputFilePath;
        public bool IsCompleted;
        public bool WasCancelled;
        public bool PendingReconciliation;
        public int? ExitCode;
        public string? StdOut;
        public string? StdErr;
        public long DurationMs;
        public string? Error;
    }

    private readonly object _activeSync = new();
    private readonly ConcurrentDictionary<string, JobState> _jobs = new(StringComparer.Ordinal);
    private readonly string _servicingLogDirectory;
    private readonly Func<bool> _externalServicingActiveCheck;
    private readonly IServicingOutputDirectoryProtector _directoryProtector;
    private readonly Func<string, string, string, string, string, VerifiedServicingDirectory?, ServicingProcessLauncher.DetachedServicingHandle> _detachedStarter;
    private readonly bool _applyRestrictiveCaptureFileAcl;
    private JobState? _activeJob;
    private bool _disposed;

    public ElevatedDiagnosticRunner(
        string? servicingLogDirectory = null,
        Func<bool>? externalServicingActiveCheck = null,
        Func<DefenderStatus>? defenderStatusCheck = null,
        IServicingOutputDirectoryProtector? directoryProtector = null,
        Func<string, string, string, string, string, ServicingProcessLauncher.DetachedServicingHandle>? detachedStarter = null,
        bool applyRestrictiveCaptureFileAcl = true)
    {
        _servicingLogDirectory = string.IsNullOrWhiteSpace(servicingLogDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "VERGIL",
                "servicing")
            : servicingLogDirectory;
        _externalServicingActiveCheck = externalServicingActiveCheck ?? IsExternalWindowsServicingRunning;
        _ = defenderStatusCheck; // Retained parameter for test/source compatibility; elevated Defender actions are withheld (V-06).
        _directoryProtector = directoryProtector ?? new WindowsServicingOutputDirectoryProtector();
        _applyRestrictiveCaptureFileAcl = applyRestrictiveCaptureFileAcl;
        _detachedStarter = detachedStarter is not null
            ? ((exe, args, cwd, outDir, id, _) => detachedStarter(exe, args, cwd, outDir, id))
            : ((exe, args, cwd, outDir, id, verifiedDir) =>
                ServicingProcessLauncher.StartDetached(exe, args, cwd, outDir, id, _applyRestrictiveCaptureFileAcl, verifiedDir));
    }

    public ElevatedDiagnosticJobStartPayload StartJob(string operation, string? volumeLetter)
    {
        if (_disposed)
        {
            throw PreExecutionRejectionMarker.Create("Elevated diagnostic runner has been disposed before job acceptance.");
        }

        // V-06: Elevated Defender PowerShell fallback is explicitly withheld until command-provider
        // provenance is independently verified under Windows integration testing.
        if (operation is PrivilegedOperations.SecDefenderUpdateSignatures or PrivilegedOperations.SecDefenderQuickScan)
        {
            throw PreExecutionRejectionMarker.Create(
                "Elevated Microsoft Defender actions are withheld in this release because PowerShell command-provider provenance cannot be established solely from fixed executable paths.");
        }

        (string exePath, string arguments, bool isServicing, bool isUtf16Output) = ResolveFixedCommand(operation, volumeLetter);

        if (!File.Exists(exePath))
        {
            throw PreExecutionRejectionMarker.Create($"Trusted Windows executable not found in System32: {Path.GetFileName(exePath)}.");
        }

        // V-05 / R-011A-01: Atomically provision and validate the servicing directory BEFORE allocating or starting any servicing process,
        // binding its (VolumeSerialNumber, FileIndex) object identity to the job.
        VerifiedServicingDirectory? verifiedDir = null;
        if (isServicing)
        {
            try
            {
                verifiedDir = _directoryProtector.EnsureAndValidateProtectedDirectory(_servicingLogDirectory);
            }
            catch (Exception ex)
            {
                throw PreExecutionRejectionMarker.Create(ex.Message, ex);
            }
        }

        string jobId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        var state = new JobState
        {
            JobId = jobId,
            Operation = operation,
            IsServicingOperation = isServicing,
            IsUtf16Output = isUtf16Output,
            StartedAtUtc = startedAt,
            VerifiedServicingDir = verifiedDir
        };

        lock (_activeSync)
        {
            if (_activeJob is not null && !_activeJob.IsCompleted)
            {
                throw PreExecutionRejectionMarker.Create(
                    $"Another elevated operation ('{_activeJob.Operation}') is already running. Wait for it to finish before starting another operation.");
            }

            if (isServicing && _externalServicingActiveCheck())
            {
                throw PreExecutionRejectionMarker.Create(
                    "Another Windows servicing process (sfc.exe or dism.exe) is currently active on this system. Wait for it to complete before starting a new servicing operation.");
            }

            _activeJob = state;
            _jobs[jobId] = state;
            PruneCompletedJobsLocked();
        }

        _ = Task.Run(() => isServicing
            ? ExecuteDetachedServicingJobAsync(state, exePath, arguments)
            : ExecuteContainedJobAsync(state, exePath, arguments));

        // Job is accepted/queued; detached servicing process creation is confirmed separately once StartDetached returns a PID.
        return new ElevatedDiagnosticJobStartPayload(
            jobId,
            operation,
            isServicing,
            startedAt,
            DetachedProcessStarted: false,
            DetachedProcessId: null);
    }

    public ElevatedDiagnosticJobStatusPayload PollJob(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out JobState? state))
        {
            throw new InvalidOperationException("Elevated job ID not found.");
        }

        lock (state.Sync)
        {
            long elapsed = state.IsCompleted
                ? state.DurationMs
                : (long)Math.Max(0, (DateTimeOffset.UtcNow - state.StartedAtUtc).TotalMilliseconds);

            int? progressPercent = null;
            if (state.IsCompleted)
            {
                progressPercent = state.ExitCode == 0 ? 100 : null;
            }
            else if (state.IsServicingOperation && !string.IsNullOrWhiteSpace(state.ServicingOutputFilePath))
            {
                string liveText = ServicingProcessLauncher.ReadBoundedCaptureFile(
                    state.ServicingOutputFilePath,
                    state.IsUtf16Output,
                    maxChars: 4096);
                progressPercent = MaintenanceOutputClassifier.TryParseServicingProgressPercent(liveText);
            }

            return new ElevatedDiagnosticJobStatusPayload(
                JobId: state.JobId,
                Operation: state.Operation,
                IsCompleted: state.IsCompleted,
                WasCancelled: state.WasCancelled,
                IsServicingOperation: state.IsServicingOperation,
                ExitCode: state.ExitCode,
                StdOut: state.StdOut,
                StdErr: state.StdErr,
                DurationMs: elapsed,
                Error: state.Error,
                ProgressPercent: progressPercent,
                DetachedProcessId: state.DetachedProcessId,
                CaptureFilePath: state.ServicingOutputFilePath,
                PendingReconciliation: state.PendingReconciliation);
        }
    }

    public ElevatedDiagnosticCancelPayload CancelJob(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out JobState? state))
        {
            return new ElevatedDiagnosticCancelPayload(jobId, false, false, "Elevated job not found.");
        }

        lock (state.Sync)
        {
            if (state.IsCompleted)
            {
                return new ElevatedDiagnosticCancelPayload(jobId, false, false, "Elevated job has already completed.");
            }

            // Mandatory guardrail: NEVER forcibly terminate Windows servicing processes (SFC / DISM).
            if (state.IsServicingOperation)
            {
                return new ElevatedDiagnosticCancelPayload(
                    jobId,
                    Cancelled: false,
                    DeferredForServicing: true,
                    Message: "Windows servicing operations (SFC / DISM) cannot be forcibly terminated safely. VERGIL will let the active servicing operation finish cleanly.");
            }

            state.WasCancelled = true;
            try
            {
                if (state.ContainedProcess is not null && !state.ContainedProcess.HasExited)
                {
                    state.ContainedProcess.Kill(entireProcessTree: false);
                }
            }
            catch
            {
                // Ignore race if process exited concurrently.
            }

            return new ElevatedDiagnosticCancelPayload(
                jobId,
                Cancelled: true,
                DeferredForServicing: false,
                Message: "Non-servicing read-only diagnostic check cancelled.");
        }
    }

    internal static (string ExePath, string Arguments, bool IsServicing, bool IsUtf16Output) ResolveFixedCommand(
        string operation,
        string? volumeLetter)
    {
        string sys32 = Environment.SystemDirectory;
        if (string.IsNullOrWhiteSpace(sys32))
        {
            throw new InvalidOperationException("Unable to resolve Windows System32 directory.");
        }

        switch (operation)
        {
            // Read-only Windows Diagnostics
            case PrivilegedOperations.DiagSfcVerifyOnly:
                return (Path.Combine(sys32, "sfc.exe"), "/verifyonly", true, true);

            case PrivilegedOperations.DiagDismCheckHealth:
                return (Path.Combine(sys32, "dism.exe"), "/Online /Cleanup-Image /CheckHealth", true, false);

            case PrivilegedOperations.DiagDismScanHealth:
                return (Path.Combine(sys32, "dism.exe"), "/Online /Cleanup-Image /ScanHealth", true, false);

            case PrivilegedOperations.DiagDismAnalyzeStore:
                return (Path.Combine(sys32, "dism.exe"), "/Online /Cleanup-Image /AnalyzeComponentStore", true, false);

            case PrivilegedOperations.DiagChkdskReadOnly:
            {
                string drive = ValidateLocalFixedVolume(volumeLetter);
                // Strictly read-only CHKDSK: NO /f, /r, /x, /scan, /spotfix, or /offlinescanandfix flags.
                return (Path.Combine(sys32, "chkdsk.exe"), drive, false, false);
            }

            case PrivilegedOperations.DiagQueryVolumeDirtyBit:
            {
                string drive = ValidateLocalFixedVolume(volumeLetter);
                return (Path.Combine(sys32, "fsutil.exe"), $"dirty query {drive}", false, false);
            }

            // Confirmed Windows Maintenance / Repair Servicing (NEVER /ResetBase, NEVER automatic restart)
            case PrivilegedOperations.MaintDismStartComponentCleanup:
                return (Path.Combine(sys32, "dism.exe"), "/Online /Cleanup-Image /StartComponentCleanup", true, false);

            case PrivilegedOperations.MaintDismRestoreHealth:
                return (Path.Combine(sys32, "dism.exe"), "/Online /Cleanup-Image /RestoreHealth", true, false);

            case PrivilegedOperations.MaintSfcScanNow:
                return (Path.Combine(sys32, "sfc.exe"), "/scannow", true, true);

            // V-06: Elevated Defender PowerShell commands are withheld until command provenance is verified.
            case PrivilegedOperations.SecDefenderUpdateSignatures:
            case PrivilegedOperations.SecDefenderQuickScan:
                throw new InvalidOperationException(
                    "Elevated Microsoft Defender actions are withheld in this release because PowerShell command-provider provenance is not independently verified.");

            default:
                throw new InvalidOperationException($"Privileged operation '{operation}' is not allowlisted.");
        }
    }

    internal static string ValidateLocalFixedVolume(string? rawVolume)
    {
        if (!DiagnosticCatalog.TryNormalizeVolumeLetter(rawVolume, out string drive))
        {
            throw new InvalidOperationException("Invalid volume letter. Provide a single local drive letter such as 'C:'.");
        }

        string root = drive + @"\";
        uint driveType = GetDriveTypeW(root);
        if (driveType != DriveFixed)
        {
            throw new InvalidOperationException($"Volume '{drive}' is not a local fixed disk (drive type {driveType}).");
        }

        return drive;
    }

    private Task ExecuteDetachedServicingJobAsync(JobState state, string exePath, string arguments)
    {
        var sw = Stopwatch.StartNew();
        ServicingProcessLauncher.DetachedServicingHandle? detached = null;
        try
        {
            // R-011A-01: Re-validate protected servicing directory and confirm object identity did not change since StartJob.
            VerifiedServicingDirectory rechecked = _directoryProtector.EnsureAndValidateProtectedDirectory(_servicingLogDirectory);
            if (state.VerifiedServicingDir is not null
                && (rechecked.VolumeSerialNumber != state.VerifiedServicingDir.VolumeSerialNumber
                    || rechecked.FileIndex != state.VerifiedServicingDir.FileIndex
                    || !rechecked.CanonicalPath.Equals(state.VerifiedServicingDir.CanonicalPath, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    "Servicing output directory object identity changed between validation and process startup (directory substitution detected).");
            }

            detached = _detachedStarter(
                exePath,
                arguments,
                Environment.SystemDirectory,
                _servicingLogDirectory,
                state.JobId,
                rechecked);

            lock (state.Sync)
            {
                state.DetachedServicing = detached;
                state.DetachedProcessId = detached.ProcessId;
                state.ServicingOutputFilePath = detached.OutputFilePath;
            }

            // Wait on handle without blocking ThreadPool unnecessarily (poll wait so Dispose exits cleanly WITHOUT killing child).
            while (!_disposed && !detached.WaitForExit(250))
            {
            }

            if (_disposed)
            {
                // Worker is shutting down while servicing continues independently in Windows.
                // Mark as PendingReconciliation (never completed!) and release only our handle —
                // NEVER terminate the detached servicing process or delete its active capture log!
                lock (state.Sync)
                {
                    state.DetachedServicing = null;
                    state.PendingReconciliation = true;
                    state.IsCompleted = false;
                }
                return Task.CompletedTask;
            }

            _ = detached.TryGetExitCode(out int exitCode);
            string captured = ServicingProcessLauncher.ReadBoundedCaptureFile(
                detached.OutputFilePath,
                state.IsUtf16Output,
                MaxCapturedOutputChars);
            sw.Stop();

            lock (state.Sync)
            {
                state.DetachedServicing = null;
                state.ExitCode = exitCode;
                state.StdOut = DiagnosticOutputClassifier.NormalizeConsoleOutput(captured);
                state.StdErr = null;
                state.DurationMs = sw.ElapsedMilliseconds;
                state.PendingReconciliation = false;
                state.IsCompleted = true;
            }

            TryDeleteFileQuietly(detached.OutputFilePath);
        }
        catch (Exception ex)
        {
            sw.Stop();
            lock (state.Sync)
            {
                state.DetachedServicing = null;
                state.DurationMs = sw.ElapsedMilliseconds;
                state.Error = ex.Message;
                state.IsCompleted = true;
            }
        }
        finally
        {
            detached?.Dispose();
        }

        return Task.CompletedTask;
    }

    private async Task ExecuteContainedJobAsync(JobState state, string exePath, string arguments)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                WorkingDirectory = Environment.SystemDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = state.IsUtf16Output ? Encoding.Unicode : Encoding.UTF8,
                StandardErrorEncoding = state.IsUtf16Output ? Encoding.Unicode : Encoding.UTF8
            };

            using var process = new Process { StartInfo = psi };
            if (!process.Start())
            {
                throw new InvalidOperationException($"Failed to start {Path.GetFileName(exePath)}.");
            }

            lock (state.Sync)
            {
                state.ContainedProcess = process;
                if (state.WasCancelled)
                {
                    try { process.Kill(entireProcessTree: false); } catch { }
                }
            }

            Task<string> stdOutTask = ReadBoundedAsync(process.StandardOutput, MaxCapturedOutputChars);
            Task<string> stdErrTask = ReadBoundedAsync(process.StandardError, MaxCapturedOutputChars);

            await process.WaitForExitAsync().ConfigureAwait(false);
            string stdout = await stdOutTask.ConfigureAwait(false);
            string stderr = await stdErrTask.ConfigureAwait(false);
            sw.Stop();

            lock (state.Sync)
            {
                state.ContainedProcess = null;
                state.ExitCode = process.ExitCode;
                state.StdOut = DiagnosticOutputClassifier.NormalizeConsoleOutput(stdout);
                state.StdErr = DiagnosticOutputClassifier.NormalizeConsoleOutput(stderr);
                state.DurationMs = sw.ElapsedMilliseconds;
                state.IsCompleted = true;
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            lock (state.Sync)
            {
                state.ContainedProcess = null;
                state.DurationMs = sw.ElapsedMilliseconds;
                state.Error = ex.Message;
                state.IsCompleted = true;
            }
        }
    }

    private static bool IsExternalWindowsServicingRunning()
    {
        try
        {
            if (Process.GetProcessesByName("sfc").Length > 0)
            {
                return true;
            }
            if (Process.GetProcessesByName("dism").Length > 0)
            {
                return true;
            }
        }
        catch
        {
            // Process enumeration best-effort.
        }
        return false;
    }

    internal static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        const string marker = DiagnosticOutputClassifier.MiddleTruncationMarker;
        int headLimit = Math.Max(1024, (int)(maxChars * 0.25));
        int tailLimit = Math.Max(1024, maxChars - headLimit - marker.Length);

        var head = new StringBuilder(Math.Min(headLimit, 4096));
        char[] tailRing = new char[tailLimit];
        int tailPos = 0;
        int tailCount = 0;
        bool overflowed = false;

        char[] buffer = new char[2048];
        while (true)
        {
            int read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
            if (read <= 0) break;

            int offset = 0;
            if (!overflowed && head.Length < headLimit)
            {
                int toHead = Math.Min(read, headLimit - head.Length);
                head.Append(buffer, 0, toHead);
                offset = toHead;
            }

            if (offset < read)
            {
                overflowed = true;
                for (int i = offset; i < read; i++)
                {
                    tailRing[tailPos] = buffer[i];
                    tailPos = (tailPos + 1) % tailLimit;
                    if (tailCount < tailLimit)
                    {
                        tailCount++;
                    }
                }
            }
        }

        if (!overflowed)
        {
            return head.ToString();
        }

        var result = new StringBuilder(head.Length + marker.Length + tailCount);
        result.Append(head);
        if (tailCount >= tailLimit)
        {
            result.Append(marker);
            int firstChunk = tailLimit - tailPos;
            result.Append(tailRing, tailPos, firstChunk);
            if (tailPos > 0)
            {
                result.Append(tailRing, 0, tailPos);
            }
        }
        else
        {
            result.Append(tailRing, 0, tailCount);
        }

        return result.ToString();
    }

    private void PruneCompletedJobsLocked()
    {
        if (_jobs.Count <= 16) return;
        foreach (var kv in _jobs.OrderBy(k => k.Value.StartedAtUtc))
        {
            if (kv.Value.IsCompleted && _jobs.Count > 16)
            {
                _jobs.TryRemove(kv.Key, out _);
            }
        }
    }

    private static void TryDeleteFileQuietly(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        _disposed = true;
        // Never force-kill active Windows servicing processes on dispose; detached servicing completes safely on its own.
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetDriveTypeW(string lpRootPathName);
}
