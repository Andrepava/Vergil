using System.IO;
using System.Runtime.InteropServices;
using Vergil.Core.Contracts;
using Vergil.Core.Maintenance;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;

namespace Vergil.Infrastructure.Maintenance;

public enum ServicingProcessInspectionStatus
{
    RunningMatchingProcess,
    PidReusedByDifferentProcess,
    ProcessNotFound,
    AccessDeniedOrUnverifiable
}

public sealed record ServicingProcessInspectionResult(
    ServicingProcessInspectionStatus Status,
    int ProcessId,
    long? ObservedCreationTime100ns = null,
    string? ObservedImagePath = null,
    string? Detail = null);

public interface IServicingProcessInspector
{
    ServicingProcessInspectionResult InspectProcess(
        int processId,
        long expectedCreationTime100ns,
        string? expectedExecutableName);
}

/// <summary>
/// Real Windows process identity verifier using OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION),
/// GetProcessTimes (64-bit 100ns FILETIME creation timestamp), QueryFullProcessImageNameW, and
/// GetExitCodeProcess. Never relies on PID alone and never terminates processes (V-15).
/// </summary>
public sealed class WindowsServicingProcessInspector : IServicingProcessInspector
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint StillActive = 259u;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidParameter = 87;

    private readonly bool _requireSystem32ForServicingExecutables;

    public WindowsServicingProcessInspector(bool requireSystem32ForServicingExecutables = true)
    {
        _requireSystem32ForServicingExecutables = requireSystem32ForServicingExecutables;
    }

    public ServicingProcessInspectionResult InspectProcess(
        int processId,
        long expectedCreationTime100ns,
        string? expectedExecutableName)
    {
        if (processId <= 0 || expectedCreationTime100ns <= 0)
        {
            return new ServicingProcessInspectionResult(
                ServicingProcessInspectionStatus.AccessDeniedOrUnverifiable,
                processId,
                Detail: "Persisted process identity is incomplete (missing PID or creation time).");
        }

        IntPtr hProc = OpenProcess(ProcessQueryLimitedInformation, false, unchecked((uint)processId));
        if (hProc == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == ErrorInvalidParameter)
            {
                return new ServicingProcessInspectionResult(
                    ServicingProcessInspectionStatus.ProcessNotFound,
                    processId,
                    Detail: $"Process PID {processId} does not currently exist.");
            }

            if (err == ErrorAccessDenied)
            {
                return new ServicingProcessInspectionResult(
                    ServicingProcessInspectionStatus.AccessDeniedOrUnverifiable,
                    processId,
                    Detail: $"Access denied inspecting PID {processId}; active execution cannot be excluded.");
            }

            return new ServicingProcessInspectionResult(
                ServicingProcessInspectionStatus.AccessDeniedOrUnverifiable,
                processId,
                Detail: $"OpenProcess failed for PID {processId} (Win32 error {err}).");
        }

        try
        {
            if (!GetProcessTimes(hProc, out System.Runtime.InteropServices.ComTypes.FILETIME creation, out _, out _, out _))
            {
                int err = Marshal.GetLastWin32Error();
                return new ServicingProcessInspectionResult(
                    ServicingProcessInspectionStatus.AccessDeniedOrUnverifiable,
                    processId,
                    Detail: $"GetProcessTimes failed for PID {processId} (Win32 error {err}).");
            }

            long actualCreationTime100ns = (((long)creation.dwHighDateTime) << 32) | unchecked((uint)creation.dwLowDateTime);
            if (actualCreationTime100ns != expectedCreationTime100ns)
            {
                return new ServicingProcessInspectionResult(
                    ServicingProcessInspectionStatus.PidReusedByDifferentProcess,
                    processId,
                    ObservedCreationTime100ns: actualCreationTime100ns,
                    Detail: $"PID {processId} creation time mismatch (expected {expectedCreationTime100ns}, observed {actualCreationTime100ns}); PID was reused by a different process.");
            }

            if (GetExitCodeProcess(hProc, out uint exitCode) && exitCode != StillActive)
            {
                return new ServicingProcessInspectionResult(
                    ServicingProcessInspectionStatus.ProcessNotFound,
                    processId,
                    ObservedCreationTime100ns: actualCreationTime100ns,
                    Detail: $"Process PID {processId} is no longer running (handle observed exit).");
            }

            string? observedImage = TryQueryFullProcessImageName(hProc);
            if (!string.IsNullOrWhiteSpace(expectedExecutableName))
            {
                if (string.IsNullOrWhiteSpace(observedImage))
                {
                    return new ServicingProcessInspectionResult(
                        ServicingProcessInspectionStatus.AccessDeniedOrUnverifiable,
                        processId,
                        ObservedCreationTime100ns: actualCreationTime100ns,
                        Detail: $"Unable to verify executable image path for PID {processId}.");
                }

                string actualFileName = Path.GetFileName(observedImage);
                if (!actualFileName.Equals(expectedExecutableName, StringComparison.OrdinalIgnoreCase))
                {
                    return new ServicingProcessInspectionResult(
                        ServicingProcessInspectionStatus.PidReusedByDifferentProcess,
                        processId,
                        ObservedCreationTime100ns: actualCreationTime100ns,
                        ObservedImagePath: observedImage,
                        Detail: $"PID {processId} image mismatch (expected '{expectedExecutableName}', observed '{actualFileName}').");
                }

                bool isWindowsServicingBinary = expectedExecutableName.Equals("sfc.exe", StringComparison.OrdinalIgnoreCase)
                    || expectedExecutableName.Equals("dism.exe", StringComparison.OrdinalIgnoreCase);

                if (_requireSystem32ForServicingExecutables && isWindowsServicingBinary)
                {
                    string expectedDir = Path.GetFullPath(Environment.SystemDirectory).TrimEnd(Path.DirectorySeparatorChar);
                    string actualDir = Path.GetDirectoryName(Path.GetFullPath(observedImage))?.TrimEnd(Path.DirectorySeparatorChar) ?? string.Empty;
                    if (!actualDir.Equals(expectedDir, StringComparison.OrdinalIgnoreCase))
                    {
                        return new ServicingProcessInspectionResult(
                            ServicingProcessInspectionStatus.PidReusedByDifferentProcess,
                            processId,
                            ObservedCreationTime100ns: actualCreationTime100ns,
                            ObservedImagePath: observedImage,
                            Detail: $"PID {processId} executable is outside System32 ('{observedImage}').");
                    }
                }
            }

            return new ServicingProcessInspectionResult(
                ServicingProcessInspectionStatus.RunningMatchingProcess,
                processId,
                ObservedCreationTime100ns: actualCreationTime100ns,
                ObservedImagePath: observedImage,
                Detail: $"Confirmed active matching process PID {processId} ({observedImage ?? expectedExecutableName ?? "verified"}).");
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    internal static bool TryReadCurrentProcessCreationTime(int processId, out long creationTime100ns)
    {
        creationTime100ns = 0;
        IntPtr hProc = OpenProcess(ProcessQueryLimitedInformation, false, unchecked((uint)processId));
        if (hProc == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            if (!GetProcessTimes(hProc, out System.Runtime.InteropServices.ComTypes.FILETIME creation, out _, out _, out _))
            {
                return false;
            }

            creationTime100ns = (((long)creation.dwHighDateTime) << 32) | unchecked((uint)creation.dwLowDateTime);
            return creationTime100ns > 0;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static string? TryQueryFullProcessImageName(IntPtr hProc)
    {
        char[] buf = new char[1024];
        uint len = (uint)buf.Length;
        if (!QueryFullProcessImageNameW(hProc, 0, buf, ref len) || len == 0)
        {
            return null;
        }
        return new string(buf, 0, (int)len);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        IntPtr hProcess,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpCreationTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpExitTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpKernelTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpUserTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}

public enum ServicingWorkerEvidenceState
{
    Unknown = 0,
    FailedBeforeLaunch = 1,
    Launched = 2,
    Completed = 3,
    AcceptedPendingLaunch = 4,
    WorkerExitedWhileRunning = 5,
    UncertainAfterLaunch = 6
}

public sealed record ServicingTerminalEvidence(
    string? JobId,
    string? RequestId,
    string PrivilegedOperation,
    ServicingWorkerEvidenceState State,
    int? ProcessId = null,
    long? ProcessCreationTime100ns = null,
    DateTimeOffset? ProcessCreationTimeUtc = null,
    int? ExitCode = null,
    string? StdOut = null,
    string? StdErr = null,
    DateTimeOffset? ObservedAtUtc = null,
    string? Error = null,
    string? CaptureFileName = null,
    uint? CaptureFileVolumeSerial = null,
    ulong? CaptureFileIndex = null);

/// <summary>
/// Trusted evidence source (production read-only authenticated elevated query or controlled test fixture)
/// for recovering process identity or verified terminal exit evidence across restarts (V-15 / R-011B-01).
/// Implementations must NEVER treat user-writable SQLite strings as arbitrary elevated paths or commands.
/// </summary>
public interface IServicingReconciliationEvidenceProvider
{
    ServicingTerminalEvidence? TryGetTrustedEvidence(DurableServicingOperationRecord record);

    /// <summary>
    /// Queries trusted worker-side evidence. When <paramref name="allowInteractiveElevation"/> is false
    /// (e.g., during application startup), implementations MUST NOT trigger interactive UAC prompts.
    /// </summary>
    ServicingTerminalEvidence? TryGetTrustedEvidence(DurableServicingOperationRecord record, bool allowInteractiveElevation) =>
        TryGetTrustedEvidence(record);
}

/// <summary>
/// Production reconciliation evidence provider backed by VERGIL's authenticated, read-only elevated IPC channel (R-011B-01).
/// - Uses strictly ReadOnlyMonitoringAndDiagnostics scope (never executes servicing mutations).
/// - Never triggers UAC silently during startup (only prompts when allowInteractiveElevation == true).
/// - Passes only strictly validated allowlisted operation and correlation identifiers; never filesystem paths.
/// - Preserves PendingReconciliation whenever elevation is declined or evidence is missing, invalid, or ambiguous.
/// </summary>
public sealed class ElevatedServicingEvidenceProvider : IServicingReconciliationEvidenceProvider
{
    private readonly IElevatedDiagnosticsClient _elevatedClient;

    public ElevatedServicingEvidenceProvider(IElevatedDiagnosticsClient elevatedClient)
    {
        _elevatedClient = elevatedClient ?? throw new ArgumentNullException(nameof(elevatedClient));
    }

    public ServicingTerminalEvidence? TryGetTrustedEvidence(DurableServicingOperationRecord record) =>
        TryGetTrustedEvidence(record, allowInteractiveElevation: false);

    public ServicingTerminalEvidence? TryGetTrustedEvidence(
        DurableServicingOperationRecord record,
        bool allowInteractiveElevation)
    {
        if (record is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(record.PrivilegedOperation)
            || !PrivilegedOperations.IsMutatingOperation(record.PrivilegedOperation))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(record.RequestId)
            || !PrivilegedRequestValidator.IsValidRequestId(record.RequestId))
        {
            return null;
        }

        string? validatedJobId = null;
        if (!string.IsNullOrWhiteSpace(record.JobId))
        {
            if (!PrivilegedRequestValidator.IsValidHexJobId(record.JobId))
            {
                return null;
            }
            validatedJobId = record.JobId;
        }

        if (!_elevatedClient.IsElevatedHelperConnected)
        {
            if (!allowInteractiveElevation)
            {
                // Mandatory guardrail: never trigger UAC silently on application startup.
                return null;
            }

            if (!_elevatedClient.EnsureElevatedForDiagnostics(out _))
            {
                return null;
            }
        }

        if (!_elevatedClient.TryQueryServicingEvidence(
                record.PrivilegedOperation,
                record.RequestId,
                validatedJobId,
                out ElevatedServicingEvidencePayload? payload,
                out _)
            || payload is null
            || !payload.Found
            || payload.Ambiguous)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(payload.Operation)
            || !string.Equals(payload.Operation, record.PrivilegedOperation, StringComparison.Ordinal))
        {
            return null;
        }

        ServicingWorkerEvidenceState state = ParseEvidenceState(payload.State);
        if (state == ServicingWorkerEvidenceState.Unknown)
        {
            return null;
        }

        return new ServicingTerminalEvidence(
            JobId: payload.JobId,
            RequestId: payload.RequestId,
            PrivilegedOperation: payload.Operation,
            State: state,
            ProcessId: payload.ProcessId,
            ProcessCreationTime100ns: payload.ProcessCreationTime100ns,
            ProcessCreationTimeUtc: payload.ProcessCreationTimeUtc,
            ExitCode: payload.ExitCode,
            StdOut: payload.StdOutExcerpt,
            StdErr: null,
            ObservedAtUtc: payload.UpdatedAtUtc,
            Error: payload.Error,
            CaptureFileName: payload.CaptureFileName,
            CaptureFileVolumeSerial: payload.CaptureFileVolumeSerial,
            CaptureFileIndex: payload.CaptureFileIndex);
    }

    private static ServicingWorkerEvidenceState ParseEvidenceState(string? state) => state switch
    {
        "FailedBeforeLaunch" => ServicingWorkerEvidenceState.FailedBeforeLaunch,
        "Launched" => ServicingWorkerEvidenceState.Launched,
        "Completed" => ServicingWorkerEvidenceState.Completed,
        "AcceptedPendingLaunch" => ServicingWorkerEvidenceState.AcceptedPendingLaunch,
        "WorkerExitedWhileRunning" => ServicingWorkerEvidenceState.WorkerExitedWhileRunning,
        "UncertainAfterLaunch" => ServicingWorkerEvidenceState.UncertainAfterLaunch,
        _ => ServicingWorkerEvidenceState.Unknown
    };
}

/// <summary>
/// Concurrency-safe coordinator shared across MaintenanceService and DiagnosticsService to prevent
/// overlapping Windows servicing execution and to enforce durable unresolved-operation blocking (V-15).
/// </summary>
public interface IServicingOperationCoordinator
{
    bool HasBlockingCondition(out string? blockingReason);
    bool TryReserveServicing(string owner, string operationId, out IDisposable? lease, out string? blockingReason);
    void RegisterInMemoryUnresolvedCheck(Func<IReadOnlyList<DetachedServicingReconciliationRecord>> unresolvedProvider);
}

public sealed class ServicingOperationCoordinator : IServicingOperationCoordinator
{
    private readonly object _gate = new();
    private readonly IPersistenceStore? _persistenceStore;
    private Func<IReadOnlyList<DetachedServicingReconciliationRecord>>? _inMemoryUnresolvedProvider;
    private ActiveLease? _activeLease;

    public ServicingOperationCoordinator(IPersistenceStore? persistenceStore = null)
    {
        _persistenceStore = persistenceStore;
    }

    public void RegisterInMemoryUnresolvedCheck(Func<IReadOnlyList<DetachedServicingReconciliationRecord>> unresolvedProvider)
    {
        lock (_gate)
        {
            _inMemoryUnresolvedProvider = unresolvedProvider;
        }
    }

    public bool HasBlockingCondition(out string? blockingReason)
    {
        lock (_gate)
        {
            return IsBlockedLocked(out blockingReason);
        }
    }

    public bool TryReserveServicing(string owner, string operationId, out IDisposable? lease, out string? blockingReason)
    {
        lease = null;
        lock (_gate)
        {
            if (IsBlockedLocked(out blockingReason))
            {
                return false;
            }

            var created = new ActiveLease(this, owner, operationId);
            _activeLease = created;
            lease = created;
            blockingReason = null;
            return true;
        }
    }

    private bool IsBlockedLocked(out string? blockingReason)
    {
        if (_activeLease is not null)
        {
            blockingReason = $"Another Windows servicing operation ('{_activeLease.OperationId}', owned by {_activeLease.Owner}) is already reserved or running. Wait for it to finish before starting another servicing operation.";
            return true;
        }

        if (_inMemoryUnresolvedProvider is not null)
        {
            try
            {
                IReadOnlyList<DetachedServicingReconciliationRecord> inMem = _inMemoryUnresolvedProvider();
                if (inMem.Count > 0)
                {
                    DetachedServicingReconciliationRecord activePending = inMem[^1];
                    blockingReason = FormatUnresolvedBlockingMessage(activePending.OperationId, activePending.ReconciliationState, activePending.DetachedProcessId);
                    return true;
                }
            }
            catch (Exception ex)
            {
                blockingReason = $"Unable to verify unresolved servicing operations state ({ex.Message}); blocking incompatible Windows servicing operations conservatively.";
                return true;
            }
        }

        if (_persistenceStore is not null)
        {
            try
            {
                IReadOnlyList<DurableServicingOperationRecord> durableUnresolved = _persistenceStore.QueryUnresolvedServicingOperations();
                if (durableUnresolved.Count > 0)
                {
                    DurableServicingOperationRecord latest = durableUnresolved[^1];
                    blockingReason = FormatUnresolvedBlockingMessage(latest.OperationId, latest.ReconciliationState, latest.ProcessId);
                    return true;
                }
            }
            catch (Exception ex)
            {
                // Fail closed: if durable safety records cannot be verified, block incompatible servicing.
                blockingReason = $"Unable to read durable Windows servicing safety records ({ex.Message}); incompatible Windows servicing operations are blocked until local storage is accessible.";
                return true;
            }
        }

        blockingReason = null;
        return false;
    }

    private static string FormatUnresolvedBlockingMessage(
        string operationId,
        ServicingReconciliationState state,
        int? pid)
    {
        if (state == ServicingReconciliationState.RunningDetached && pid.HasValue)
        {
            return $"A detached Windows servicing operation ('{operationId}', PID {pid.Value}) is still actively running in the background. Additional Windows servicing operations and servicing diagnostics are blocked until it finishes.";
        }

        return $"A previous Windows servicing operation ('{operationId}') is in {state} state and its completion cannot be excluded. Additional Windows servicing operations and servicing diagnostics are blocked until trustworthy terminal evidence is verified.";
    }

    private void ReleaseLease(ActiveLease lease)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_activeLease, lease))
            {
                _activeLease = null;
            }
        }
    }

    private sealed class ActiveLease(ServicingOperationCoordinator ownerCoord, string owner, string operationId) : IDisposable
    {
        private int _released;
        public string Owner { get; } = owner;
        public string OperationId { get; } = operationId;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                ownerCoord.ReleaseLease(this);
            }
        }
    }
}
