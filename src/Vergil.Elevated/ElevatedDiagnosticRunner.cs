using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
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

    public static void Mark(Exception ex)
    {
        ex.Data[DataKey] = true;
    }

    public static bool IsMarked(Exception ex) =>
        ex.Data.Contains(DataKey) && ex.Data[DataKey] is true;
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
    internal const int MaxEvidenceFileBytes = 64 * 1024;
    internal const int MaxEvidenceFilesToScan = 64;
    internal const int MaxEvidenceEntriesToInspect = 256;
    private const uint DriveFixed = 3;

    private sealed class JobState
    {
        public required string JobId { get; init; }
        public required string Operation { get; init; }
        public string? RequestId { get; init; }
        public required bool IsServicingOperation { get; init; }
        public required bool IsUtf16Output { get; init; }
        public required DateTimeOffset StartedAtUtc { get; init; }
        public readonly object Sync = new();
        public Process? ContainedProcess;
        public ServicingProcessLauncher.DetachedServicingHandle? DetachedServicing;
        public VerifiedServicingDirectory? VerifiedServicingDir;
        public int? DetachedProcessId;
        public long? ProcessCreationTime100ns;
        public DateTimeOffset? ProcessCreationTimeUtc;
        public string? ServicingOutputFilePath;
        public string? CaptureFileName;
        public uint? CaptureFileVolumeSerial;
        public ulong? CaptureFileIndex;
        public bool IsCompleted;
        public bool WasCancelled;
        public bool PendingReconciliation;
        public bool ConfirmedFailedBeforeLaunch;
        public int? ExitCode;
        public string? StdOut;
        public string? StdErr;
        public long DurationMs;
        public string? Error;
    }

    internal sealed record WorkerServicingEvidenceRecord(
        string JobId,
        string? RequestId,
        string Operation,
        string State,
        DateTimeOffset UpdatedAtUtc,
        int? ProcessId,
        long? ProcessCreationTime100ns,
        DateTimeOffset? ProcessCreationTimeUtc,
        string? CaptureFileName,
        uint? CaptureFileVolumeSerial,
        ulong? CaptureFileIndex,
        int? ExitCode,
        string? StdOutExcerpt,
        string? Error);

    private readonly Func<DefenderStatus> _defenderStatus;
    private readonly Func<ElevatedDefenderProvider.Method, int> _invokeDefender;
    private readonly object _activeSync = new();
    private readonly ConcurrentDictionary<string, JobState> _jobs = new(StringComparer.Ordinal);
    private readonly string _servicingLogDirectory;
    private readonly Func<bool> _externalServicingActiveCheck;
    private readonly IServicingOutputDirectoryProtector _directoryProtector;
    private readonly Func<string, string, string, string, string, VerifiedServicingDirectory?, ServicingProcessLauncher.DetachedServicingHandle> _detachedStarter;
    private readonly bool _applyRestrictiveCaptureFileAcl;
    private readonly int _maxEvidenceFilesToScan;
    private readonly int _maxEvidenceEntriesToInspect;
    private JobState? _activeJob;
    private bool _disposed;

    public ElevatedDiagnosticRunner(
        string? servicingLogDirectory = null,
        Func<bool>? externalServicingActiveCheck = null,
        Func<DefenderStatus>? defenderStatusCheck = null,
        IServicingOutputDirectoryProtector? directoryProtector = null,
        Func<string, string, string, string, string, ServicingProcessLauncher.DetachedServicingHandle>? detachedStarter = null,
        bool applyRestrictiveCaptureFileAcl = true,
        int maxEvidenceFilesToScan = MaxEvidenceFilesToScan,
        int maxEvidenceEntriesToInspect = MaxEvidenceEntriesToInspect,
        Func<ElevatedDefenderProvider.Method, int>? invokeDefender = null)
    {
        _servicingLogDirectory = string.IsNullOrWhiteSpace(servicingLogDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "VERGIL",
                "servicing")
            : servicingLogDirectory;
        _externalServicingActiveCheck = externalServicingActiveCheck ?? (() => IsExternalWindowsServicingRunning(Process.GetProcessesByName));
        _defenderStatus = defenderStatusCheck ?? ElevatedDefenderProvider.QueryReadOnly;
        _invokeDefender = invokeDefender ?? ElevatedDefenderProvider.Invoke;
        _directoryProtector = directoryProtector ?? new WindowsServicingOutputDirectoryProtector();
        _applyRestrictiveCaptureFileAcl = applyRestrictiveCaptureFileAcl;
        _maxEvidenceFilesToScan = Math.Max(1, maxEvidenceFilesToScan);
        _maxEvidenceEntriesToInspect = Math.Max(_maxEvidenceFilesToScan, maxEvidenceEntriesToInspect);
        _detachedStarter = detachedStarter is not null
            ? ((exe, args, cwd, outDir, id, _) => detachedStarter(exe, args, cwd, outDir, id))
            : ((exe, args, cwd, outDir, id, verifiedDir) =>
                ServicingProcessLauncher.StartDetached(exe, args, cwd, outDir, id, _applyRestrictiveCaptureFileAcl, verifiedDir));
    }

    public ElevatedDiagnosticJobStartPayload StartJob(string operation, string? volumeLetter, string? requestId = null)
    {
        if (_disposed)
        {
            throw PreExecutionRejectionMarker.Create("Elevated diagnostic runner has been disposed before job acceptance.");
        }

        DefenderStatus? beforeDefender = null;
        ElevatedDefenderProvider.Method? defender = null;
        string? exePath = null;
        string arguments = "";
        bool isServicing = false, isUtf16Output = false;
        if (PrivilegedOperations.IsDefenderMutation(operation))
        {
            if (volumeLetter != null) throw PreExecutionRejectionMarker.Create("Defender operations accept no volume argument.");
            beforeDefender = _defenderStatus();
            var availability = SecurityUpdateValidator.EvaluateDefenderAvailability(beforeDefender);
            if (!availability.ElevatedFallbackAvailable)
                throw PreExecutionRejectionMarker.Create(availability.DisabledReason ?? "Active Defender protection could not be verified.");
            defender = ElevatedDefenderProvider.ResolveMethod(operation);
        }
        else
        {
            (exePath, arguments, isServicing, isUtf16Output) = ResolveFixedCommand(operation, volumeLetter);
            if (!File.Exists(exePath))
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
            RequestId = requestId,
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

            if (isServicing)
            {
                bool active;
                try
                {
                    active = _externalServicingActiveCheck();
                }
                catch (Exception ex)
                {
                    throw PreExecutionRejectionMarker.Create(
                        "Unable to enumerate SFC and DISM processes. No servicing operation was started. Retry when process enumeration is available.", ex);
                }
                if (active)
                    throw PreExecutionRejectionMarker.Create(
                        "Another Windows servicing process (sfc.exe or dism.exe) is currently active on this system. Wait for it to complete before starting a new servicing operation.");
            }

            _activeJob = state;
            _jobs[jobId] = state;
            PruneCompletedJobsLocked();
        }

        // R-011B-01: Align worker-side evidence lifecycle with the durable state model by recording
        // AcceptedPendingLaunch in the protected servicing directory before process launch begins.
        if (isServicing && verifiedDir is not null)
        {
            _ = TryWriteProtectedEvidence(
                verifiedDir,
                new WorkerServicingEvidenceRecord(
                    JobId: jobId,
                    RequestId: requestId,
                    Operation: operation,
                    State: "AcceptedPendingLaunch",
                    UpdatedAtUtc: startedAt,
                    ProcessId: null,
                    ProcessCreationTime100ns: null,
                    ProcessCreationTimeUtc: null,
                    CaptureFileName: null,
                    CaptureFileVolumeSerial: null,
                    CaptureFileIndex: null,
                    ExitCode: null,
                    StdOutExcerpt: null,
                    Error: null));
        }

        if (defender is not null)
            _ = Task.Run(() => ExecuteDefenderMethod(state, defender, beforeDefender!));
        else
            _ = Task.Run(() => isServicing
                ? ExecuteDetachedServicingJobAsync(state, exePath!, arguments)
                : ExecuteContainedJobAsync(state, exePath!, arguments));

        // Job is accepted/queued; detached servicing process creation is confirmed separately once StartDetached returns a PID.
        return new ElevatedDiagnosticJobStartPayload(
            jobId,
            operation,
            isServicing,
            startedAt,
            DetachedProcessStarted: false,
            DetachedProcessId: null);
    }

    private void ExecuteDefenderMethod(JobState state, ElevatedDefenderProvider.Method method, DefenderStatus before)
    {
        int? result = null;
        string? error = null;
        try
        {
            result = _invokeDefender(method);
            if (result == 0 && !SecurityUpdateValidator.HasDefenderCompletionEvidence(method.ScanType.HasValue,
                before, _defenderStatus(), state.StartedAtUtc))
                error = method.ScanType.HasValue
                    ? "Defender accepted Quick Scan. A new scan completion time could not be verified."
                    : "Defender returned success. No new signature version or update timestamp was observed. Definitions may already be current.";
        }
        catch (Exception ex) { error = ex.Message; }
        lock (state.Sync)
        {
            state.ExitCode = result;
            state.Error = error;
            state.DurationMs = (long)(DateTimeOffset.UtcNow - state.StartedAtUtc).TotalMilliseconds;
            state.IsCompleted = true;
        }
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
                PendingReconciliation: state.PendingReconciliation,
                ProcessCreationTime100ns: state.ProcessCreationTime100ns,
                ProcessCreationTimeUtc: state.ProcessCreationTimeUtc,
                CaptureFileName: state.CaptureFileName,
                CaptureFileVolumeSerial: state.CaptureFileVolumeSerial,
                CaptureFileIndex: state.CaptureFileIndex,
                ConfirmedFailedBeforeLaunch: state.ConfirmedFailedBeforeLaunch);
        }
    }

    /// <summary>
    /// R-011B-01: Narrowly scoped, read-only query for protected worker-side servicing evidence.
    /// Derives evidence paths strictly inside the verified protected servicing directory, validates
    /// handle-bound file security/reparse/size/canonical path, and requires unambiguous correlation.
    /// </summary>
    public ElevatedServicingEvidencePayload QueryServicingEvidence(
        string targetOperation,
        string targetRequestId,
        string? jobId)
    {
        if (string.IsNullOrWhiteSpace(targetOperation) || !PrivilegedOperations.IsServicingMutation(targetOperation))
        {
            return new ElevatedServicingEvidencePayload(
                Found: false,
                RejectionReason: "Evidence query rejected: targetOperation must be an allowlisted servicing mutation.");
        }

        if (string.IsNullOrWhiteSpace(targetRequestId) || !PrivilegedRequestValidator.IsValidRequestId(targetRequestId))
        {
            return new ElevatedServicingEvidencePayload(
                Found: false,
                RejectionReason: "Evidence query rejected: targetRequestId is missing or invalid.");
        }

        bool hasJobId = !string.IsNullOrWhiteSpace(jobId);
        string? normalizedJobId = null;
        if (hasJobId)
        {
            if (!PrivilegedRequestValidator.IsValidHexJobId(jobId))
            {
                return new ElevatedServicingEvidencePayload(
                    Found: false,
                    RejectionReason: "Evidence query rejected: malformed jobId.");
            }
            normalizedJobId = jobId!.ToLowerInvariant();
        }

        VerifiedServicingDirectory verifiedDir;
        try
        {
            verifiedDir = _directoryProtector.EnsureAndValidateProtectedDirectory(_servicingLogDirectory);
        }
        catch (Exception ex)
        {
            return new ElevatedServicingEvidencePayload(
                Found: false,
                RejectionReason: $"Protected servicing directory validation failed: {ex.Message}");
        }

        if (hasJobId)
        {
            string expectedFileName = $"servicing-evidence-{normalizedJobId}.json";
            string fullPath = Path.Combine(verifiedDir.CanonicalPath, expectedFileName);
            return ReadAndCorrelateSingleEvidenceFile(
                fullPath,
                expectedJobIdFromFilename: normalizedJobId!,
                verifiedDir,
                targetOperation,
                targetRequestId,
                expectedJobId: normalizedJobId);
        }

        // JobId unknown: bounded top-directory scan of strictly named servicing-evidence-<32hex>.json files,
        // correlating uniquely by (targetOperation, targetRequestId).
        // R-011B-01-R2: Bound BOTH total enumerated entries (including malformed names) AND parsed valid candidates.
        // An incomplete search interrupted by either bound CANNOT establish uniqueness and MUST NOT return a match.
        List<ElevatedServicingEvidencePayload> matches = new();
        int enumeratedEntries = 0;
        int parsedValidCandidates = 0;
        bool searchIncomplete = false;
        string? lastRejection = null;

        IEnumerable<string> candidates;
        try
        {
            candidates = Directory.EnumerateFiles(verifiedDir.CanonicalPath, "servicing-evidence-*.json", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex)
        {
            return new ElevatedServicingEvidencePayload(
                Found: false,
                RejectionReason: $"Unable to enumerate protected servicing evidence directory: {ex.Message}");
        }

        foreach (string candidatePath in candidates)
        {
            if (enumeratedEntries >= _maxEvidenceEntriesToInspect)
            {
                searchIncomplete = true;
                break;
            }
            enumeratedEntries++;

            string fileName = Path.GetFileName(candidatePath);
            if (!TryExtractJobIdFromEvidenceFileName(fileName, out string fileJobId))
            {
                continue;
            }

            if (parsedValidCandidates >= _maxEvidenceFilesToScan)
            {
                searchIncomplete = true;
                break;
            }

            parsedValidCandidates++;
            ElevatedServicingEvidencePayload candidate = ReadAndCorrelateSingleEvidenceFile(
                candidatePath,
                expectedJobIdFromFilename: fileJobId,
                verifiedDir,
                targetOperation,
                targetRequestId,
                expectedJobId: null);

            if (candidate.Found)
            {
                matches.Add(candidate);
                if (matches.Count > 1)
                {
                    return new ElevatedServicingEvidencePayload(
                        Found: false,
                        Ambiguous: true,
                        RejectionReason: $"Multiple protected evidence records matched RequestId '{targetRequestId}'; rejecting ambiguous correlation.");
                }
            }
            else if (!string.IsNullOrWhiteSpace(candidate.RejectionReason))
            {
                lastRejection = candidate.RejectionReason;
            }
        }

        if (searchIncomplete)
        {
            return new ElevatedServicingEvidencePayload(
                Found: false,
                Ambiguous: matches.Count > 0,
                RejectionReason: $"Protected servicing evidence search reached bounded limit ({_maxEvidenceFilesToScan} valid files / {_maxEvidenceEntriesToInspect} directory entries) before exhausting candidates; uniqueness could not be established without a valid JobId.");
        }

        if (matches.Count == 1)
        {
            return matches[0];
        }

        return new ElevatedServicingEvidencePayload(
            Found: false,
            RejectionReason: lastRejection ?? "No matching protected servicing evidence record was found.");
    }

    private ElevatedServicingEvidencePayload ReadAndCorrelateSingleEvidenceFile(
        string fullPath,
        string expectedJobIdFromFilename,
        VerifiedServicingDirectory verifiedDir,
        string targetOperation,
        string targetRequestId,
        string? expectedJobId)
    {
        VerifiedEvidenceFileReadResult read = Win32ServicingDirectoryFileSystem.ReadVerifiedEvidenceFile(
            fullPath,
            verifiedDir,
            MaxEvidenceFileBytes,
            enforceTrustedAcl: _applyRestrictiveCaptureFileAcl);

        if (!read.Succeeded || read.ContentBytes is null)
        {
            return new ElevatedServicingEvidencePayload(
                Found: false,
                RejectionReason: read.NotFound ? null : read.Error);
        }

        WorkerServicingEvidenceRecord? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<WorkerServicingEvidenceRecord>(read.ContentBytes, PrivilegedJson.DeserializerOptions);
        }
        catch (Exception ex)
        {
            return new ElevatedServicingEvidencePayload(
                Found: false,
                RejectionReason: $"Protected evidence JSON is invalid: {ex.Message}");
        }

        if (parsed is null)
        {
            return new ElevatedServicingEvidencePayload(Found: false, RejectionReason: "Protected evidence JSON deserialized to null.");
        }

        if (string.IsNullOrWhiteSpace(parsed.JobId)
            || !PrivilegedRequestValidator.IsValidHexJobId(parsed.JobId)
            || !parsed.JobId.Equals(expectedJobIdFromFilename, StringComparison.OrdinalIgnoreCase))
        {
            return new ElevatedServicingEvidencePayload(
                Found: false,
                RejectionReason: "Protected evidence JobId is missing or does not match its filename.");
        }

        if (!string.Equals(parsed.Operation, targetOperation, StringComparison.Ordinal))
        {
            return new ElevatedServicingEvidencePayload(Found: false);
        }

        if (string.IsNullOrWhiteSpace(parsed.RequestId)
            || !string.Equals(parsed.RequestId, targetRequestId, StringComparison.Ordinal))
        {
            return new ElevatedServicingEvidencePayload(Found: false);
        }

        if (expectedJobId is not null
            && !parsed.JobId.Equals(expectedJobId, StringComparison.OrdinalIgnoreCase))
        {
            return new ElevatedServicingEvidencePayload(Found: false);
        }

        return new ElevatedServicingEvidencePayload(
            Found: true,
            Ambiguous: false,
            RejectionReason: null,
            JobId: parsed.JobId.ToLowerInvariant(),
            RequestId: parsed.RequestId,
            Operation: parsed.Operation,
            State: parsed.State,
            UpdatedAtUtc: parsed.UpdatedAtUtc,
            ProcessId: parsed.ProcessId,
            ProcessCreationTime100ns: parsed.ProcessCreationTime100ns,
            ProcessCreationTimeUtc: parsed.ProcessCreationTimeUtc,
            CaptureFileName: parsed.CaptureFileName,
            CaptureFileVolumeSerial: parsed.CaptureFileVolumeSerial,
            CaptureFileIndex: parsed.CaptureFileIndex,
            ExitCode: parsed.ExitCode,
            StdOutExcerpt: parsed.StdOutExcerpt,
            Error: parsed.Error);
    }

    private static bool TryExtractJobIdFromEvidenceFileName(string fileName, out string jobId)
    {
        const string prefix = "servicing-evidence-";
        const string suffix = ".json";
        jobId = string.Empty;

        if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string candidate = fileName.Substring(prefix.Length, fileName.Length - prefix.Length - suffix.Length);
        if (!PrivilegedRequestValidator.IsValidHexJobId(candidate))
        {
            return false;
        }

        jobId = candidate.ToLowerInvariant();
        return true;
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
        VerifiedServicingDirectory? lastVerifiedDir = state.VerifiedServicingDir;
        bool processLaunchAttempted = false;
        try
        {
            // R-011A-01: Re-validate protected servicing directory and confirm object identity did not change since StartJob.
            VerifiedServicingDirectory rechecked = _directoryProtector.EnsureAndValidateProtectedDirectory(_servicingLogDirectory);
            lastVerifiedDir = rechecked;
            if (state.VerifiedServicingDir is not null
                && (rechecked.VolumeSerialNumber != state.VerifiedServicingDir.VolumeSerialNumber
                    || rechecked.FileIndex != state.VerifiedServicingDir.FileIndex
                    || !rechecked.CanonicalPath.Equals(state.VerifiedServicingDir.CanonicalPath, StringComparison.OrdinalIgnoreCase)))
            {
                throw PreExecutionRejectionMarker.Create(
                    "Servicing output directory object identity changed between validation and process startup (directory substitution detected).");
            }

            processLaunchAttempted = true;
            detached = _detachedStarter(
                exePath,
                arguments,
                Environment.SystemDirectory,
                _servicingLogDirectory,
                state.JobId,
                rechecked);

            string? captureName = string.IsNullOrWhiteSpace(detached.OutputFilePath)
                ? null
                : Path.GetFileName(detached.OutputFilePath);

            lock (state.Sync)
            {
                state.DetachedServicing = detached;
                state.DetachedProcessId = detached.ProcessId;
                state.ProcessCreationTime100ns = detached.ProcessCreationTime100ns;
                state.ProcessCreationTimeUtc = detached.ProcessCreationTimeUtc;
                state.ServicingOutputFilePath = detached.OutputFilePath;
                state.CaptureFileName = captureName;
                state.CaptureFileVolumeSerial = detached.CaptureFileVolumeSerial;
                state.CaptureFileIndex = detached.CaptureFileIndex;
            }

            _ = TryWriteProtectedEvidence(
                rechecked,
                new WorkerServicingEvidenceRecord(
                    JobId: state.JobId,
                    RequestId: state.RequestId,
                    Operation: state.Operation,
                    State: "Launched",
                    UpdatedAtUtc: DateTimeOffset.UtcNow,
                    ProcessId: detached.ProcessId,
                    ProcessCreationTime100ns: detached.ProcessCreationTime100ns,
                    ProcessCreationTimeUtc: detached.ProcessCreationTimeUtc,
                    CaptureFileName: captureName,
                    CaptureFileVolumeSerial: detached.CaptureFileVolumeSerial,
                    CaptureFileIndex: detached.CaptureFileIndex,
                    ExitCode: null,
                    StdOutExcerpt: null,
                    Error: null));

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

                _ = TryWriteProtectedEvidence(
                    rechecked,
                    new WorkerServicingEvidenceRecord(
                        JobId: state.JobId,
                        RequestId: state.RequestId,
                        Operation: state.Operation,
                        State: "WorkerExitedWhileRunning",
                        UpdatedAtUtc: DateTimeOffset.UtcNow,
                        ProcessId: detached.ProcessId,
                        ProcessCreationTime100ns: detached.ProcessCreationTime100ns,
                        ProcessCreationTimeUtc: detached.ProcessCreationTimeUtc,
                        CaptureFileName: captureName,
                        CaptureFileVolumeSerial: detached.CaptureFileVolumeSerial,
                        CaptureFileIndex: detached.CaptureFileIndex,
                        ExitCode: null,
                        StdOutExcerpt: null,
                        Error: "Worker exited while detached servicing remained active."));
                return Task.CompletedTask;
            }

            bool gotExitCode = detached.TryGetExitCode(out int exitCode);
            string captured = ServicingProcessLauncher.ReadBoundedCaptureFile(
                detached.OutputFilePath,
                state.IsUtf16Output,
                MaxCapturedOutputChars);
            string normalizedOutput = DiagnosticOutputClassifier.NormalizeConsoleOutput(captured);
            sw.Stop();

            lock (state.Sync)
            {
                state.DetachedServicing = null;
                state.ExitCode = gotExitCode ? exitCode : null;
                state.StdOut = normalizedOutput;
                state.StdErr = null;
                state.DurationMs = sw.ElapsedMilliseconds;
                state.PendingReconciliation = !gotExitCode;
                state.IsCompleted = gotExitCode;
                state.ConfirmedFailedBeforeLaunch = false;
                if (!gotExitCode)
                {
                    state.Error = "Detached servicing process exited but its exit code could not be read.";
                }
            }

            if (gotExitCode)
            {
                bool evidenceWritten = TryWriteProtectedEvidence(
                    rechecked,
                    new WorkerServicingEvidenceRecord(
                        JobId: state.JobId,
                        RequestId: state.RequestId,
                        Operation: state.Operation,
                        State: "Completed",
                        UpdatedAtUtc: DateTimeOffset.UtcNow,
                        ProcessId: detached.ProcessId,
                        ProcessCreationTime100ns: detached.ProcessCreationTime100ns,
                        ProcessCreationTimeUtc: detached.ProcessCreationTimeUtc,
                        CaptureFileName: captureName,
                        CaptureFileVolumeSerial: detached.CaptureFileVolumeSerial,
                        CaptureFileIndex: detached.CaptureFileIndex,
                        ExitCode: exitCode,
                        StdOutExcerpt: normalizedOutput.Length > 4096 ? normalizedOutput[^4096..] : normalizedOutput,
                        Error: null));

                // R-011B-02: Only delete the capture file once protected terminal evidence has been durably written
                // and carries non-empty captured output; otherwise preserve it for recovery.
                if (evidenceWritten && !string.IsNullOrWhiteSpace(normalizedOutput))
                {
                    TryDeleteFileQuietly(detached.OutputFilePath);
                }
            }
            else
            {
                // Preserve capture file and record explicit uncertainty when exit code could not be read.
                _ = TryWriteProtectedEvidence(
                    rechecked,
                    new WorkerServicingEvidenceRecord(
                        JobId: state.JobId,
                        RequestId: state.RequestId,
                        Operation: state.Operation,
                        State: "UncertainAfterLaunch",
                        UpdatedAtUtc: DateTimeOffset.UtcNow,
                        ProcessId: detached.ProcessId,
                        ProcessCreationTime100ns: detached.ProcessCreationTime100ns,
                        ProcessCreationTimeUtc: detached.ProcessCreationTimeUtc,
                        CaptureFileName: captureName,
                        CaptureFileVolumeSerial: detached.CaptureFileVolumeSerial,
                        CaptureFileIndex: detached.CaptureFileIndex,
                        ExitCode: null,
                        StdOutExcerpt: normalizedOutput.Length > 4096 ? normalizedOutput[^4096..] : normalizedOutput,
                        Error: "Detached servicing process exit code could not be read; completion remains unverified."));
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            // R-011B-02: ONLY classify as confirmed failure before process creation when we can PROVE
            // CreateProcessW never launched the servicing process. Any exception during/after process
            // creation without pre-execution proof MUST retain PendingReconciliation (never IsCompleted=true!).
            bool confirmedBeforeLaunch = detached is null
                && (!processLaunchAttempted || PreExecutionRejectionMarker.IsMarked(ex));

            int? preservedPid;
            long? preservedCtime100ns;
            DateTimeOffset? preservedCtimeUtc;
            string? preservedCaptureName;
            uint? preservedCaptureVol;
            ulong? preservedCaptureIdx;

            lock (state.Sync)
            {
                state.DetachedServicing = null;
                state.DurationMs = sw.ElapsedMilliseconds;
                state.Error = ex.Message;
                state.ConfirmedFailedBeforeLaunch = confirmedBeforeLaunch;
                state.IsCompleted = confirmedBeforeLaunch;
                state.PendingReconciliation = !confirmedBeforeLaunch;
                preservedPid = state.DetachedProcessId;
                preservedCtime100ns = state.ProcessCreationTime100ns;
                preservedCtimeUtc = state.ProcessCreationTimeUtc;
                preservedCaptureName = state.CaptureFileName;
                preservedCaptureVol = state.CaptureFileVolumeSerial;
                preservedCaptureIdx = state.CaptureFileIndex;
            }

            if (lastVerifiedDir is not null)
            {
                _ = TryWriteProtectedEvidence(
                    lastVerifiedDir,
                    new WorkerServicingEvidenceRecord(
                        JobId: state.JobId,
                        RequestId: state.RequestId,
                        Operation: state.Operation,
                        State: confirmedBeforeLaunch ? "FailedBeforeLaunch" : "UncertainAfterLaunch",
                        UpdatedAtUtc: DateTimeOffset.UtcNow,
                        ProcessId: confirmedBeforeLaunch ? null : preservedPid,
                        ProcessCreationTime100ns: confirmedBeforeLaunch ? null : preservedCtime100ns,
                        ProcessCreationTimeUtc: confirmedBeforeLaunch ? null : preservedCtimeUtc,
                        CaptureFileName: confirmedBeforeLaunch ? null : preservedCaptureName,
                        CaptureFileVolumeSerial: confirmedBeforeLaunch ? null : preservedCaptureVol,
                        CaptureFileIndex: confirmedBeforeLaunch ? null : preservedCaptureIdx,
                        ExitCode: null,
                        StdOutExcerpt: null,
                        Error: ex.Message));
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

    internal static bool IsExternalWindowsServicingRunning(Func<string, Process[]> enumerate)
    {
        foreach (string name in new[] { "sfc", "dism" })
        {
            Process[] processes = enumerate(name);
            foreach (Process process in processes)
                process.Dispose();
            if (processes.Length > 0) return true;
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

    private bool TryWriteProtectedEvidence(VerifiedServicingDirectory verifiedDir, WorkerServicingEvidenceRecord record)
    {
        try
        {
            // Re-verify directory security before writing worker-side evidence; never follow arbitrary paths.
            VerifiedServicingDirectory current = _directoryProtector.EnsureAndValidateProtectedDirectory(_servicingLogDirectory);
            if (current.VolumeSerialNumber != verifiedDir.VolumeSerialNumber
                || current.FileIndex != verifiedDir.FileIndex
                || !current.CanonicalPath.Equals(verifiedDir.CanonicalPath, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string targetPath = Path.Combine(current.CanonicalPath, $"servicing-evidence-{record.JobId}.json");
            string tempPath = Path.Combine(current.CanonicalPath, $".servicing-evidence-{record.JobId}.{Guid.NewGuid():N}.tmp");
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(record, PrivilegedJson.SerializerOptions);

            try
            {
                ServicingProcessLauncher.WriteProtectedFileExclusive(tempPath, bytes, _applyRestrictiveCaptureFileAcl);
                File.Move(tempPath, targetPath, overwrite: true);
                return true;
            }
            catch
            {
                TryDeleteFileQuietly(tempPath);
                return false;
            }
        }
        catch
        {
            // Best-effort worker-side evidence must never disrupt or terminate active Windows servicing.
            return false;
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
