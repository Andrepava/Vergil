using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Vergil.Core.Diagnostics;
using Vergil.Core.Privilege;

namespace Vergil.Elevated;

/// <summary>
/// Strictly allowlisted, read-only elevated Windows diagnostic runner inside Vergil.Elevated.
/// - Resolves trusted Windows system binaries strictly from GetSystemDirectoryW (Environment.SystemDirectory).
/// - Uses fixed argument templates only (zero arbitrary commands, PowerShell, or repair flags).
/// - Serializes expensive diagnostic jobs so overlapping scans cannot conflict.
/// - Supports safe cancellation for non-servicing operations only; NEVER forcibly kills SFC or DISM servicing processes.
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
        public required DateTimeOffset StartedAtUtc { get; init; }
        public readonly object Sync = new();
        public Process? Process;
        public bool IsCompleted;
        public bool WasCancelled;
        public int? ExitCode;
        public string? StdOut;
        public string? StdErr;
        public long DurationMs;
        public string? Error;
    }

    private readonly object _activeSync = new();
    private readonly ConcurrentDictionary<string, JobState> _jobs = new(StringComparer.Ordinal);
    private JobState? _activeJob;
    private bool _disposed;

    public ElevatedDiagnosticJobStartPayload StartJob(string operation, string? volumeLetter)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        (string exePath, string arguments, bool isServicing, bool isUtf16Output) = ResolveFixedCommand(operation, volumeLetter);

        if (!File.Exists(exePath))
        {
            throw new InvalidOperationException($"Trusted Windows executable not found in System32: {Path.GetFileName(exePath)}.");
        }

        string jobId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        var state = new JobState
        {
            JobId = jobId,
            Operation = operation,
            IsServicingOperation = isServicing,
            StartedAtUtc = startedAt
        };

        lock (_activeSync)
        {
            if (_activeJob is not null && !_activeJob.IsCompleted)
            {
                throw new InvalidOperationException(
                    $"Another elevated diagnostic operation ('{_activeJob.Operation}') is already running. Wait for it to finish before starting another scan.");
            }
            _activeJob = state;
            _jobs[jobId] = state;
            PruneCompletedJobsLocked();
        }

        _ = Task.Run(() => ExecuteJobAsync(state, exePath, arguments, isUtf16Output));

        return new ElevatedDiagnosticJobStartPayload(jobId, operation, isServicing, startedAt);
    }

    public ElevatedDiagnosticJobStatusPayload PollJob(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out JobState? state))
        {
            throw new InvalidOperationException("Diagnostic job ID not found.");
        }

        lock (state.Sync)
        {
            long elapsed = state.IsCompleted
                ? state.DurationMs
                : (long)Math.Max(0, (DateTimeOffset.UtcNow - state.StartedAtUtc).TotalMilliseconds);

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
                Error: state.Error);
        }
    }

    public ElevatedDiagnosticCancelPayload CancelJob(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out JobState? state))
        {
            return new ElevatedDiagnosticCancelPayload(jobId, false, false, "Diagnostic job not found.");
        }

        lock (state.Sync)
        {
            if (state.IsCompleted)
            {
                return new ElevatedDiagnosticCancelPayload(jobId, false, false, "Diagnostic job has already completed.");
            }

            // Mandatory guardrail: NEVER forcibly terminate Windows servicing processes (SFC / DISM).
            if (state.IsServicingOperation)
            {
                return new ElevatedDiagnosticCancelPayload(
                    jobId,
                    Cancelled: false,
                    DeferredForServicing: true,
                    Message: "Windows servicing operations (SFC / DISM) cannot be forcibly terminated safely. VERGIL will let the active read-only servicing check finish cleanly.");
            }

            state.WasCancelled = true;
            try
            {
                if (state.Process is not null && !state.Process.HasExited)
                {
                    state.Process.Kill(entireProcessTree: false);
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

            default:
                throw new InvalidOperationException($"Diagnostic operation '{operation}' is not allowlisted.");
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

    private async Task ExecuteJobAsync(JobState state, string exePath, string arguments, bool isUtf16Output)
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
                StandardOutputEncoding = isUtf16Output ? Encoding.Unicode : Encoding.UTF8,
                StandardErrorEncoding = isUtf16Output ? Encoding.Unicode : Encoding.UTF8
            };

            using var process = new Process { StartInfo = psi };
            if (!process.Start())
            {
                throw new InvalidOperationException($"Failed to start {Path.GetFileName(exePath)}.");
            }

            lock (state.Sync)
            {
                state.Process = process;
                if (state.WasCancelled && !state.IsServicingOperation)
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
                state.Process = null;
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
                state.Process = null;
                state.DurationMs = sw.ElapsedMilliseconds;
                state.Error = ex.Message;
                state.IsCompleted = true;
            }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder();
        char[] buffer = new char[2048];
        bool truncated = false;

        while (true)
        {
            int read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            if (sb.Length < maxChars)
            {
                int toAppend = Math.Min(read, maxChars - sb.Length);
                sb.Append(buffer, 0, toAppend);
                if (toAppend < read)
                {
                    truncated = true;
                }
            }
            else
            {
                truncated = true;
            }
        }

        if (truncated)
        {
            sb.Append("\n[Output truncated at 32 KiB limit]");
        }

        return sb.ToString();
    }

    private void PruneCompletedJobsLocked()
    {
        if (_jobs.Count <= 16)
        {
            return;
        }

        foreach (var kv in _jobs.OrderBy(k => k.Value.StartedAtUtc))
        {
            if (kv.Value.IsCompleted && _jobs.Count > 16)
            {
                _jobs.TryRemove(kv.Key, out _);
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        // Never force-kill active Windows servicing processes on dispose; only release references.
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetDriveTypeW(string lpRootPathName);
}
