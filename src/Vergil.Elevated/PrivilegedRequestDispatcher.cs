using System.Text.Json;
using Vergil.Core.Privilege;
using Vergil.Core.Security;

namespace Vergil.Elevated;

internal interface IElevatedOperationHandlers
{
    HelperCapabilitiesPayload GetCapabilities();
    AdvancedSensorSnapshotPayload SampleAdvancedSensors(bool allowActiveGpuPolling, bool includeMotherboardFans);
    DefenderStatus GetDefenderStatus();
    ElevatedDiagnosticJobStartPayload StartDiagnosticJob(string operation, string? volumeLetter);
    ElevatedDiagnosticJobStartPayload StartDiagnosticJob(string operation, string? volumeLetter, string? requestId) =>
        StartDiagnosticJob(operation, volumeLetter);
    ElevatedDiagnosticJobStatusPayload PollDiagnosticJob(string jobId);
    ElevatedDiagnosticCancelPayload CancelDiagnosticJob(string jobId);
    ElevatedServicingEvidencePayload QueryServicingEvidence(string targetOperation, string targetRequestId, string? jobId) =>
        new(Found: false, RejectionReason: "Servicing evidence queries are not supported by this handler.");
    void RequestShutdown();
}

/// <summary>
/// Strictly allowlisted, scope-bound, mutually authenticated dispatcher for Vergil.Elevated local IPC (V-06, V-13).
/// Enforces:
/// - Expected caller PID verification (paired with early peer verification in ElevatedPipeServer).
/// - Bounded JSON validation &amp; constant-time HMAC-SHA256 request verification.
/// - Withheld-operation blocking (V-06).
/// - Strict session authorization scope (read-only sessions cannot invoke mutating maintenance actions).
/// - Duplicate mutating requestId protection and single-mutation execution enforcement per scoped session.
/// - Session expiration/termination enforcement (rejects requests after shutdown/termination).
/// - Mutual HMAC-SHA256 ServerAuthProof + ServerPid on every response.
/// </summary>
internal sealed class PrivilegedRequestDispatcher
{
    private const int MaxTrackedMutatingRequestIds = 128;

    private static readonly JsonSerializerOptions SerializerOptions = PrivilegedJson.SerializerOptions;

    private readonly string _expectedAuthToken;
    private readonly int _expectedCallerPid;
    private readonly ElevatedSessionScope _sessionScope;
    private readonly IElevatedOperationHandlers _handlers;
    private readonly int _serverPid;
    private readonly Func<object, string> _payloadSerializer;
    private readonly object _mutationSync = new();
    private readonly HashSet<string> _processedMutatingRequestIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _processedMutatingRequestOrder = new();
    private bool _scopedMutationAlreadyExecuted;
    private int _handshakeCompleted;
    private int _sessionTerminated;

    public bool IsHandshakeCompleted => Volatile.Read(ref _handshakeCompleted) == 1;
    public bool IsSessionTerminated => Volatile.Read(ref _sessionTerminated) == 1;
    public int ExpectedCallerPid => _expectedCallerPid;
    public ElevatedSessionScope SessionScope => _sessionScope;

    public PrivilegedRequestDispatcher(
        string expectedAuthToken,
        int expectedCallerPid,
        IElevatedOperationHandlers handlers,
        ElevatedSessionScope sessionScope = ElevatedSessionScope.ReadOnlyMonitoringAndDiagnostics,
        int? serverPid = null,
        Func<object, string>? payloadSerializer = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAuthToken);
        ArgumentNullException.ThrowIfNull(handlers);

        _expectedAuthToken = expectedAuthToken;
        _expectedCallerPid = expectedCallerPid;
        _handlers = handlers;
        _sessionScope = sessionScope;
        _serverPid = serverPid ?? Environment.ProcessId;
        _payloadSerializer = payloadSerializer ?? (payload => JsonSerializer.Serialize(payload, SerializerOptions));
    }

    public void MarkSessionTerminated()
    {
        Interlocked.Exchange(ref _sessionTerminated, 1);
    }

    public string HandleRawMessage(string? rawJson, int actualCallerPid)
    {
        if (actualCallerPid <= 0 || actualCallerPid != _expectedCallerPid)
        {
            return SignAndSerialize(
                operation: "unknown",
                ok: false,
                requestId: null,
                error: "IPC request rejected: caller process identity mismatch.");
        }

        if (IsSessionTerminated)
        {
            return SignAndSerialize(
                operation: "unknown",
                ok: false,
                requestId: null,
                error: "IPC request rejected: elevated session has expired or terminated.");
        }

        PrivilegedValidationResult validation = PrivilegedRequestValidator.Validate(
            rawJson,
            _expectedAuthToken,
            _sessionScope);

        if (!validation.IsValid || validation.Request is null)
        {
            // Fail closed on initial handshake authentication failure from the launching caller process
            // so Vergil.Elevated (and parent Vergil.Launcher) terminate immediately instead of lingering.
            if (!IsHandshakeCompleted && validation.IsAuthenticationFailure)
            {
                MarkSessionTerminated();
                _handlers.RequestShutdown();
            }

            return SignAndSerialize(
                operation: "unknown",
                ok: false,
                requestId: null,
                error: validation.Error ?? "IPC request rejected.");
        }

        PrivilegedRequest req = validation.Request;
        Interlocked.Exchange(ref _handshakeCompleted, 1);

        // Enforce idempotency / duplicate-execution protection and single-use mutation budget for mutating operations.
        if (PrivilegedOperations.IsMutatingOperation(req.Operation))
        {
            lock (_mutationSync)
            {
                if (_processedMutatingRequestIds.Contains(req.RequestId))
                {
                    // R-011A-03-R2: Duplicate-request rejection MUST NOT assert NotDispatched because the
                    // original request carrying this RequestId was already accepted or dispatched.
                    return SignAndSerialize(
                        operation: req.Operation,
                        ok: false,
                        requestId: req.RequestId,
                        error: "IPC request rejected: duplicate mutating requestId (re-execution prevented).",
                        executionDisposition: PrivilegedExecutionDisposition.Indeterminate);
                }

                if (_scopedMutationAlreadyExecuted)
                {
                    // Distinct new RequestId rejected strictly BEFORE handler dispatch because this single-use
                    // scoped session already consumed its one authorized operation.
                    return SignAndSerialize(
                        operation: req.Operation,
                        ok: false,
                        requestId: req.RequestId,
                        error: "IPC request rejected: this scoped maintenance session already executed its single authorized operation.",
                        executionDisposition: PrivilegedExecutionDisposition.NotDispatched);
                }

                _processedMutatingRequestIds.Add(req.RequestId);
                _processedMutatingRequestOrder.Enqueue(req.RequestId);
                while (_processedMutatingRequestOrder.Count > MaxTrackedMutatingRequestIds)
                {
                    string oldest = _processedMutatingRequestOrder.Dequeue();
                    _processedMutatingRequestIds.Remove(oldest);
                }

                _scopedMutationAlreadyExecuted = true;
            }
        }

        bool operationAccepted = false;
        try
        {
            switch (req.Operation)
            {
                case PrivilegedOperations.Ping:
                    return SignAndSerialize(
                        operation: PrivilegedOperations.Ping,
                        ok: true,
                        requestId: req.RequestId,
                        payloadJson: "{\"status\":\"alive\"}",
                        executionDisposition: PrivilegedExecutionDisposition.Accepted);

                case PrivilegedOperations.GetCapabilities:
                {
                    HelperCapabilitiesPayload caps = _handlers.GetCapabilities();
                    operationAccepted = true;
                    return SignAndSerialize(
                        operation: PrivilegedOperations.GetCapabilities,
                        ok: true,
                        requestId: req.RequestId,
                        payloadJson: _payloadSerializer(caps),
                        executionDisposition: PrivilegedExecutionDisposition.Accepted);
                }

                case PrivilegedOperations.SampleAdvancedSensors:
                {
                    AdvancedSensorSnapshotPayload sample = _handlers.SampleAdvancedSensors(req.AllowActiveGpuPolling, req.IncludeMotherboardFans);
                    operationAccepted = true;
                    return SignAndSerialize(
                        operation: PrivilegedOperations.SampleAdvancedSensors,
                        ok: true,
                        requestId: req.RequestId,
                        payloadJson: _payloadSerializer(sample),
                        executionDisposition: PrivilegedExecutionDisposition.Accepted);
                }

                case PrivilegedOperations.GetDefenderStatus:
                {
                    DefenderStatus defender = _handlers.GetDefenderStatus();
                    operationAccepted = true;
                    return SignAndSerialize(
                        operation: PrivilegedOperations.GetDefenderStatus,
                        ok: true,
                        requestId: req.RequestId,
                        payloadJson: _payloadSerializer(defender),
                        executionDisposition: PrivilegedExecutionDisposition.Accepted);
                }

                case PrivilegedOperations.DiagSfcVerifyOnly:
                case PrivilegedOperations.DiagDismCheckHealth:
                case PrivilegedOperations.DiagDismScanHealth:
                case PrivilegedOperations.DiagDismAnalyzeStore:
                case PrivilegedOperations.DiagChkdskReadOnly:
                case PrivilegedOperations.DiagQueryVolumeDirtyBit:
                case PrivilegedOperations.MaintDismStartComponentCleanup:
                case PrivilegedOperations.MaintDismRestoreHealth:
                case PrivilegedOperations.SecDefenderQuickScan:
                case PrivilegedOperations.SecDefenderUpdateSignatures:
                case PrivilegedOperations.MaintSfcScanNow:
                {
                    ElevatedDiagnosticJobStartPayload startPayload = _handlers.StartDiagnosticJob(req.Operation, req.VolumeLetter, req.RequestId);
                    operationAccepted = true;
                    string payloadJson = _payloadSerializer(startPayload);
                    return SignAndSerialize(
                        operation: req.Operation,
                        ok: true,
                        requestId: req.RequestId,
                        payloadJson: payloadJson,
                        executionDisposition: PrivilegedExecutionDisposition.Accepted);
                }

                case PrivilegedOperations.DiagPollJob:
                {
                    ElevatedDiagnosticJobStatusPayload pollPayload = _handlers.PollDiagnosticJob(req.JobId!);
                    operationAccepted = true;
                    return SignAndSerialize(
                        operation: PrivilegedOperations.DiagPollJob,
                        ok: true,
                        requestId: req.RequestId,
                        payloadJson: _payloadSerializer(pollPayload),
                        executionDisposition: PrivilegedExecutionDisposition.Accepted);
                }

                case PrivilegedOperations.DiagCancelJob:
                {
                    ElevatedDiagnosticCancelPayload cancelPayload = _handlers.CancelDiagnosticJob(req.JobId!);
                    operationAccepted = true;
                    return SignAndSerialize(
                        operation: PrivilegedOperations.DiagCancelJob,
                        ok: true,
                        requestId: req.RequestId,
                        payloadJson: _payloadSerializer(cancelPayload),
                        executionDisposition: PrivilegedExecutionDisposition.Accepted);
                }

                case PrivilegedOperations.DiagQueryServicingEvidence:
                {
                    ElevatedServicingEvidencePayload evidencePayload = _handlers.QueryServicingEvidence(
                        req.TargetOperation!,
                        req.TargetRequestId!,
                        req.JobId);
                    operationAccepted = true;
                    return SignAndSerialize(
                        operation: PrivilegedOperations.DiagQueryServicingEvidence,
                        ok: true,
                        requestId: req.RequestId,
                        payloadJson: _payloadSerializer(evidencePayload),
                        executionDisposition: PrivilegedExecutionDisposition.Accepted);
                }

                case PrivilegedOperations.Shutdown:
                    return HandleShutdown(req.RequestId);

                default:
                    return SignAndSerialize(
                        operation: req.Operation,
                        ok: false,
                        requestId: req.RequestId,
                        error: "Operation rejected: not allowlisted.",
                        executionDisposition: PrivilegedExecutionDisposition.NotDispatched);
            }
        }
        catch (Exception ex) when (!operationAccepted && PreExecutionRejectionMarker.IsMarked(ex))
        {
            // Explicitly proven pre-execution rejection (before job acceptance or process launch).
            return SignAndSerialize(
                operation: req.Operation,
                ok: false,
                requestId: req.RequestId,
                error: $"Privileged operation rejected before execution: {ex.Message}",
                executionDisposition: PrivilegedExecutionDisposition.NotDispatched);
        }
        catch (Exception ex)
        {
            // R-011A-03-R2: Any untyped handler exception (including a handler that accepted/started an operation
            // and then threw) or any post-acceptance response serialization error MUST be classified Indeterminate.
            string errorMessage = operationAccepted
                ? $"Privileged operation was accepted, but response serialization failed: {ex.Message}"
                : $"Privileged operation failed with indeterminate execution state: {ex.Message}";

            return SignAndSerialize(
                operation: req.Operation,
                ok: false,
                requestId: req.RequestId,
                error: errorMessage,
                executionDisposition: PrivilegedExecutionDisposition.Indeterminate);
        }
    }

    private string HandleShutdown(string requestId)
    {
        MarkSessionTerminated();
        _handlers.RequestShutdown();
        return SignAndSerialize(
            operation: PrivilegedOperations.Shutdown,
            ok: true,
            requestId: requestId,
            payloadJson: "{\"shuttingDown\":true}",
            executionDisposition: PrivilegedExecutionDisposition.Accepted);
    }

    private string SignAndSerialize(
        string operation,
        bool ok,
        string? requestId,
        string? error = null,
        string? payloadJson = null,
        PrivilegedExecutionDisposition executionDisposition = PrivilegedExecutionDisposition.Unknown)
    {
        string proof = PrivilegedIpcAuthenticator.ComputeResponseProof(
            _expectedAuthToken,
            operation,
            ok,
            requestId,
            error,
            payloadJson,
            _serverPid,
            executionDisposition);

        var response = new PrivilegedResponse(
            Operation: operation,
            Ok: ok,
            RequestId: requestId,
            Error: error,
            PayloadJson: payloadJson,
            ServerPid: _serverPid,
            ServerAuthProof: proof,
            ExecutionDisposition: executionDisposition);

        return JsonSerializer.Serialize(response, SerializerOptions);
    }
}
