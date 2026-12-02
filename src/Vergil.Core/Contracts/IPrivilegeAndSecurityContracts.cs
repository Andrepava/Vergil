using Vergil.Core.Privilege;
using Vergil.Core.Security;

namespace Vergil.Core.Contracts;

/// <summary>
/// Coordinates switching between Standard Monitoring (default) and Advanced Monitoring (opt-in elevated helper),
/// while enforcing trusted deployment validation and graceful fallback on denied elevation or missing prerequisites.
/// </summary>
public interface IMonitoringModeController : IDisposable
{
    MonitoringModeStatus GetStatus();
    MonitoringModeStatus SetMode(MonitoringModeChangeRequest request);
    AdvancedSensorSnapshotPayload? TrySampleAdvancedSensors();
    DefenderStatus? TryQueryElevatedDefenderStatus();
}

/// <summary>
/// Native desktop host authorization gate for privileged system-modifying operations (V-13).
/// Ensures a frontend-supplied confirmation boolean is never treated as sole proof of user consent.
/// </summary>
public interface IPrivilegedMutationAuthorizer
{
    bool ConfirmPrivilegedMutation(string operationId, string displayName, string exactCommandOrScope, string consequences);

    /// <summary>
    /// Native desktop host confirmation gate for clearing an interrupted WinGet update lock (011C-R3).
    /// Fails closed (returns false) unless explicitly authorized by the user through the native desktop UI.
    /// </summary>
    bool ConfirmInterruptedUpdateRecovery(
        string operationInstanceId,
        string packageId,
        string packageName,
        string targetVersion,
        bool rebootEvidenceRequired,
        bool rebootEvidenceEstablished,
        string? bootSessionDetail = null) => false;
}

/// <summary>
/// Structured startup result for a scoped privileged mutating operation (R-011A-03).
/// </summary>
public sealed record PrivilegedOperationStartResult(
    PrivilegedOperationStartOutcome Outcome,
    string Operation,
    string RequestId,
    DateTimeOffset AttemptedAtUtc,
    IElevatedScopedOperationSession? Session = null,
    ElevatedDiagnosticJobStartPayload? Payload = null,
    string? Error = null,
    bool RequestTransmissionAttempted = false);

/// <summary>
/// Authenticated, scope-restricted elevated operation client backed by Vergil.Elevated.
/// Read-only diagnostics share the ReadOnlyMonitoringAndDiagnostics scope; mutating maintenance
/// servicing operations MUST use an explicit single-operation-scoped elevated session (V-13 / R-011A-02).
/// No permissive default fallback to read-only diagnostic sessions is permitted.
/// </summary>
public interface IElevatedDiagnosticsClient
{
    bool IsElevatedHelperConnected { get; }

    /// <summary>
    /// Ensures the trusted Vergil.Elevated helper is running in ReadOnlyMonitoringAndDiagnostics scope.
    /// Reuses an existing read-only connected session without prompting again; never alters Standard Monitoring mode,
    /// and never authorizes mutating maintenance operations.
    /// </summary>
    bool EnsureElevatedForDiagnostics(out string? failureReason);

    bool TryStartDiagnosticJob(
        string operation,
        string? volumeLetter,
        out ElevatedDiagnosticJobStartPayload? payload,
        out string? error);

    bool TryPollDiagnosticJob(
        string jobId,
        out ElevatedDiagnosticJobStatusPayload? payload,
        out string? error);

    bool TryCancelDiagnosticJob(
        string jobId,
        out ElevatedDiagnosticCancelPayload? payload,
        out string? error);

    /// <summary>
    /// Launches a dedicated, single-operation-scoped elevated session for an explicitly authorized
    /// mutating Windows servicing operation (never reusing or falling back to a read-only session).
    /// Returns a structured NotStarted / Started / Indeterminate startup outcome (R-011A-03).
    /// </summary>
    PrivilegedOperationStartResult StartScopedMutatingOperation(string operation);

    /// <summary>
    /// Overload allowing the caller to bind a pre-persisted durable RequestId to the IPC request (V-15).
    /// </summary>
    PrivilegedOperationStartResult StartScopedMutatingOperation(string operation, string? explicitRequestId) =>
        StartScopedMutatingOperation(operation);

    /// <summary>
    /// Strictly read-only authenticated query for protected worker-side servicing evidence (R-011B-01).
    /// Runs only in ReadOnlyMonitoringAndDiagnostics scope; never executes mutations or arbitrary file reads.
    /// </summary>
    bool TryQueryServicingEvidence(
        string targetOperation,
        string targetRequestId,
        string? jobId,
        out ElevatedServicingEvidencePayload? payload,
        out string? error)
    {
        payload = null;
        error = "Elevated servicing evidence queries are not supported by this client.";
        return false;
    }
}

/// <summary>
/// Dedicated single-operation elevated session for an authorized mutating maintenance operation (V-13).
/// </summary>
public interface IElevatedScopedOperationSession : IDisposable
{
    ElevatedSessionScope Scope { get; }
    bool TryPollJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error);
    bool TryCancelJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error);
}

/// <summary>
/// Strictly read-only Microsoft Defender status provider (standard user first, elevated helper fallback only when necessary).
/// </summary>
public interface IDefenderStatusProvider
{
    DefenderStatus GetDefenderStatus();
}
