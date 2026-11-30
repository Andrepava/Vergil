using System.Text.Json;
using System.Text.Json.Serialization;
using Vergil.Core.Privilege;
using Vergil.Core.Security;

namespace Vergil.Elevated;

internal interface IElevatedOperationHandlers
{
    HelperCapabilitiesPayload GetCapabilities();
    AdvancedSensorSnapshotPayload SampleAdvancedSensors(bool allowActiveGpuPolling, bool includeMotherboardFans);
    DefenderStatus GetDefenderStatus();
    ElevatedDiagnosticJobStartPayload StartDiagnosticJob(string operation, string? volumeLetter);
    ElevatedDiagnosticJobStatusPayload PollDiagnosticJob(string jobId);
    ElevatedDiagnosticCancelPayload CancelDiagnosticJob(string jobId);
    void RequestShutdown();
}

/// <summary>
/// Strictly allowlisted, authenticated dispatcher for Vergil.Elevated local IPC.
/// Validates caller PID, payload bounds, JSON depth, constant-time session token, and operation allowlist.
/// </summary>
internal sealed class PrivilegedRequestDispatcher
{
    private static readonly JsonSerializerOptions SerializerOptions = PrivilegedJson.SerializerOptions;

    private readonly string _expectedAuthToken;
    private readonly int _expectedCallerPid;
    private readonly IElevatedOperationHandlers _handlers;
    private int _handshakeCompleted;

    public bool IsHandshakeCompleted => Volatile.Read(ref _handshakeCompleted) == 1;

    public PrivilegedRequestDispatcher(
        string expectedAuthToken,
        int expectedCallerPid,
        IElevatedOperationHandlers handlers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAuthToken);
        ArgumentNullException.ThrowIfNull(handlers);

        _expectedAuthToken = expectedAuthToken;
        _expectedCallerPid = expectedCallerPid;
        _handlers = handlers;
    }

    public string HandleRawMessage(string? rawJson, int actualCallerPid)
    {
        if (actualCallerPid <= 0 || actualCallerPid != _expectedCallerPid)
        {
            return Serialize(new PrivilegedResponse(
                Operation: "unknown",
                Ok: false,
                Error: "IPC request rejected: caller process identity mismatch."));
        }

        PrivilegedValidationResult validation = PrivilegedRequestValidator.Validate(rawJson, _expectedAuthToken);
        if (!validation.IsValid || validation.Request is null)
        {
            // Fail closed on initial handshake authentication failure from the launching caller process
            // so Vergil.Elevated (and parent Vergil.Launcher) terminate immediately instead of lingering.
            if (!IsHandshakeCompleted)
            {
                _handlers.RequestShutdown();
            }

            return Serialize(new PrivilegedResponse(
                Operation: "unknown",
                Ok: false,
                Error: validation.Error ?? "IPC request rejected."));
        }

        PrivilegedRequest req = validation.Request;
        Interlocked.Exchange(ref _handshakeCompleted, 1);

        try
        {
            return req.Operation switch
            {
                PrivilegedOperations.Ping => Serialize(new PrivilegedResponse(
                    Operation: PrivilegedOperations.Ping,
                    Ok: true,
                    RequestId: req.RequestId,
                    PayloadJson: "{\"status\":\"alive\"}")),

                PrivilegedOperations.GetCapabilities => Serialize(new PrivilegedResponse(
                    Operation: PrivilegedOperations.GetCapabilities,
                    Ok: true,
                    RequestId: req.RequestId,
                    PayloadJson: JsonSerializer.Serialize(_handlers.GetCapabilities(), SerializerOptions))),

                PrivilegedOperations.SampleAdvancedSensors => Serialize(new PrivilegedResponse(
                    Operation: PrivilegedOperations.SampleAdvancedSensors,
                    Ok: true,
                    RequestId: req.RequestId,
                    PayloadJson: JsonSerializer.Serialize(
                        _handlers.SampleAdvancedSensors(req.AllowActiveGpuPolling, req.IncludeMotherboardFans),
                        SerializerOptions))),

                PrivilegedOperations.GetDefenderStatus => Serialize(new PrivilegedResponse(
                    Operation: PrivilegedOperations.GetDefenderStatus,
                    Ok: true,
                    RequestId: req.RequestId,
                    PayloadJson: JsonSerializer.Serialize(_handlers.GetDefenderStatus(), SerializerOptions))),

                PrivilegedOperations.DiagSfcVerifyOnly
                or PrivilegedOperations.DiagDismCheckHealth
                or PrivilegedOperations.DiagDismScanHealth
                or PrivilegedOperations.DiagDismAnalyzeStore
                or PrivilegedOperations.DiagChkdskReadOnly
                or PrivilegedOperations.DiagQueryVolumeDirtyBit
                or PrivilegedOperations.MaintDismStartComponentCleanup
                or PrivilegedOperations.MaintDismRestoreHealth
                or PrivilegedOperations.MaintSfcScanNow
                or PrivilegedOperations.SecDefenderUpdateSignatures
                or PrivilegedOperations.SecDefenderQuickScan => Serialize(new PrivilegedResponse(
                    Operation: req.Operation,
                    Ok: true,
                    RequestId: req.RequestId,
                    PayloadJson: JsonSerializer.Serialize(
                        _handlers.StartDiagnosticJob(req.Operation, req.VolumeLetter),
                        SerializerOptions))),

                PrivilegedOperations.DiagPollJob => Serialize(new PrivilegedResponse(
                    Operation: PrivilegedOperations.DiagPollJob,
                    Ok: true,
                    RequestId: req.RequestId,
                    PayloadJson: JsonSerializer.Serialize(
                        _handlers.PollDiagnosticJob(req.JobId!),
                        SerializerOptions))),

                PrivilegedOperations.DiagCancelJob => Serialize(new PrivilegedResponse(
                    Operation: PrivilegedOperations.DiagCancelJob,
                    Ok: true,
                    RequestId: req.RequestId,
                    PayloadJson: JsonSerializer.Serialize(
                        _handlers.CancelDiagnosticJob(req.JobId!),
                        SerializerOptions))),

                PrivilegedOperations.Shutdown => HandleShutdown(req.RequestId),

                _ => Serialize(new PrivilegedResponse(
                    Operation: req.Operation,
                    Ok: false,
                    RequestId: req.RequestId,
                    Error: "Operation rejected: not allowlisted."))
            };
        }
        catch (Exception ex)
        {
            return Serialize(new PrivilegedResponse(
                Operation: req.Operation,
                Ok: false,
                RequestId: req.RequestId,
                Error: $"Privileged operation failed: {ex.Message}"));
        }
    }

    private string HandleShutdown(string requestId)
    {
        _handlers.RequestShutdown();
        return Serialize(new PrivilegedResponse(
            Operation: PrivilegedOperations.Shutdown,
            Ok: true,
            RequestId: requestId,
            PayloadJson: "{\"shuttingDown\":true}"));
    }

    private static string Serialize(PrivilegedResponse response) =>
        JsonSerializer.Serialize(response, SerializerOptions);
}
