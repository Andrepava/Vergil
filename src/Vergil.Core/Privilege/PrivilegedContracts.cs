using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vergil.Core.Privilege;

public enum MonitoringMode
{
    Standard,
    Advanced
}

public enum ElevationState
{
    Inactive,
    PendingUac,
    Connected,
    DeniedByUser,
    BlockedUntrustedLocation,
    Unavailable,
    Error
}

/// <summary>
/// Explicit authorization scope bound at UAC launch time via Vergil.Launcher (--scope).
/// Prevents read-only monitoring or diagnostic elevation from silently expanding into
/// system-modifying maintenance operations (V-13).
/// </summary>
public enum ElevatedSessionScope
{
    ReadOnlyMonitoringAndDiagnostics,
    MaintenanceDismStartComponentCleanup,
    MaintenanceDismRestoreHealth,
    MaintenanceSfcScanNow,
    DefenderQuickScan,
    DefenderSignatureUpdate
}

/// <summary>
/// Explicit startup outcome for privileged mutating operations (R-011A-03).
/// Distinguishes confirmed non-execution, confirmed authenticated startup, and indeterminate
/// dispatch where the worker may have started the operation despite communication failure.
/// </summary>
public enum PrivilegedOperationStartOutcome
{
    /// <summary>Sufficient evidence establishes that the privileged operation was NOT started.</summary>
    NotStarted,

    /// <summary>An authenticated, correlated worker response confirmed the operation started.</summary>
    Started,

    /// <summary>
    /// Request transmission may have begun or reached the worker, but no authenticated correlated
    /// confirmation or rejection was received; execution cannot be excluded.
    /// </summary>
    Indeterminate
}

/// <summary>
/// Cryptographically signed execution-state disposition returned by Vergil.Elevated on IPC responses (R-011A-03-R2).
/// Separates response authenticity from proof of non-execution so negative responses occurring after
/// operation dispatch/acceptance or response serialization failures are never misclassified as NotStarted.
/// </summary>
public enum PrivilegedExecutionDisposition
{
    /// <summary>Execution state cannot be established from this response (conservative default).</summary>
    Unknown = 0,

    /// <summary>
    /// Server proves that this exact RequestId and Operation were rejected strictly BEFORE
    /// any mutating operation was accepted or dispatched. Never emitted for duplicate-request
    /// rejections, post-dispatch handler exceptions, or post-acceptance serialization failures.
    /// </summary>
    NotDispatched = 1,

    /// <summary>Server confirmed the operation was accepted/dispatched.</summary>
    Accepted = 2,

    /// <summary>
    /// Request reached handler dispatch, matched a previously seen mutating RequestId (duplicate),
    /// or failed after acceptance/during response serialization; execution cannot be excluded.
    /// </summary>
    Indeterminate = 3
}

public sealed record MonitoringModeStatus(
    MonitoringMode ActiveMode,
    MonitoringMode RequestedMode,
    bool ActiveGpuPollingOptIn,
    ElevationState ElevationState,
    bool IsElevatedHelperRunning,
    bool IsTrustedDeploymentLocation,
    bool IsPawnIoInstalled,
    string? PawnIoVersion,
    string StatusMessage,
    IReadOnlyList<string> MissingPrerequisites,
    string? TrustedLocationGuidance = null);

public sealed record MonitoringModeChangeRequest(
    MonitoringMode Mode,
    bool AllowActiveGpuPolling = false);

/// <summary>
/// Strictly allowlisted operations accepted by the isolated Vergil.Elevated helper process.
/// Arbitrary command execution, shell invocation, hardware tuning, and unverified operations are never permitted.
/// </summary>
public static class PrivilegedOperations
{
    public const string Ping = "helper:ping";
    public const string Shutdown = "helper:shutdown";
    public const string GetCapabilities = "helper:getCapabilities";
    public const string SampleAdvancedSensors = "sensors:sampleAdvanced";
    public const string GetDefenderStatus = "security:getDefenderStatus";

    // Strictly allowlisted read-only Windows diagnostic operations (never repair, dismount, or arbitrary command execution).
    public const string DiagSfcVerifyOnly = "diagnostics:sfcVerifyOnly";
    public const string DiagDismCheckHealth = "diagnostics:dismCheckHealth";
    public const string DiagDismScanHealth = "diagnostics:dismScanHealth";
    public const string DiagDismAnalyzeStore = "diagnostics:dismAnalyzeStore";
    public const string DiagChkdskReadOnly = "diagnostics:chkdskReadOnly";
    public const string DiagQueryVolumeDirtyBit = "diagnostics:queryVolumeDirtyBit";
    public const string DiagPollJob = "diagnostics:pollJob";
    public const string DiagCancelJob = "diagnostics:cancelJob";
    public const string DiagQueryServicingEvidence = "diagnostics:queryServicingEvidence";

    // Strictly allowlisted user-confirmed Windows maintenance/repair servicing operations (never /ResetBase or arbitrary commands).
    public const string MaintDismStartComponentCleanup = "maintenance:dismStartComponentCleanup";
    public const string MaintDismRestoreHealth = "maintenance:dismRestoreHealth";
    public const string MaintSfcScanNow = "maintenance:sfcScanNow";

    // Single-operation scopes for the fixed local Defender WMI methods.
    public const string SecDefenderUpdateSignatures = "security:defenderUpdateSignatures";
    public const string SecDefenderQuickScan = "security:defenderQuickScan";

    public const string ScopeTokenReadOnly = "readonly";
    public const string ScopeTokenMaintDismCleanup = "maint-dism-cleanup";
    public const string ScopeTokenMaintDismRestore = "maint-dism-restore";
    public const string ScopeTokenMaintSfcScanNow = "maint-sfc-scannow";

    private const string ScopeTokenDefenderScan = "defender-quick-scan";
    private const string ScopeTokenDefenderUpdate = "defender-signature-update";

    public static readonly IReadOnlySet<string> WithheldOperations = new HashSet<string>(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> ReadOnlyOperations = new HashSet<string>(StringComparer.Ordinal)
    {
        Ping,
        Shutdown,
        GetCapabilities,
        SampleAdvancedSensors,
        GetDefenderStatus,
        DiagSfcVerifyOnly,
        DiagDismCheckHealth,
        DiagDismScanHealth,
        DiagDismAnalyzeStore,
        DiagChkdskReadOnly,
        DiagQueryVolumeDirtyBit,
        DiagPollJob,
        DiagCancelJob,
        DiagQueryServicingEvidence
    };

    public static readonly IReadOnlySet<string> MutatingOperations = new HashSet<string>(StringComparer.Ordinal)
    {
        MaintDismStartComponentCleanup,
        MaintDismRestoreHealth,
        MaintSfcScanNow,
        SecDefenderQuickScan,
        SecDefenderUpdateSignatures
    };

    /// <summary>
    /// Enabled allowlisted operations across all scopes (explicitly excludes withheld operations).
    /// </summary>
    public static readonly IReadOnlySet<string> AllowedOperations = new HashSet<string>(StringComparer.Ordinal)
    {
        Ping,
        Shutdown,
        GetCapabilities,
        SampleAdvancedSensors,
        GetDefenderStatus,
        DiagSfcVerifyOnly,
        DiagDismCheckHealth,
        DiagDismScanHealth,
        DiagDismAnalyzeStore,
        DiagChkdskReadOnly,
        DiagQueryVolumeDirtyBit,
        DiagPollJob,
        DiagCancelJob,
        DiagQueryServicingEvidence,
        MaintDismStartComponentCleanup,
        MaintDismRestoreHealth,
        MaintSfcScanNow,
        SecDefenderQuickScan,
        SecDefenderUpdateSignatures
    };

    public static bool IsServicingMutation(string? operation) =>
        operation is MaintDismStartComponentCleanup or MaintDismRestoreHealth or MaintSfcScanNow;

    public static bool IsDefenderMutation(string? operation) =>
        operation is SecDefenderQuickScan or SecDefenderUpdateSignatures;

    public static bool IsMutatingOperation(string? operation) =>
        !string.IsNullOrWhiteSpace(operation) && MutatingOperations.Contains(operation);

    public static bool IsWithheldOperation(string? operation) =>
        !string.IsNullOrWhiteSpace(operation) && WithheldOperations.Contains(operation);

    public static string ToCliScopeToken(ElevatedSessionScope scope) => scope switch
    {
        ElevatedSessionScope.ReadOnlyMonitoringAndDiagnostics => ScopeTokenReadOnly,
        ElevatedSessionScope.MaintenanceDismStartComponentCleanup => ScopeTokenMaintDismCleanup,
        ElevatedSessionScope.MaintenanceDismRestoreHealth => ScopeTokenMaintDismRestore,
        ElevatedSessionScope.MaintenanceSfcScanNow => ScopeTokenMaintSfcScanNow,
        ElevatedSessionScope.DefenderQuickScan => ScopeTokenDefenderScan,
        ElevatedSessionScope.DefenderSignatureUpdate => ScopeTokenDefenderUpdate,
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown elevated session scope.")
    };

    public static bool TryParseCliScopeToken(string? token, out ElevatedSessionScope scope)
    {
        switch (token)
        {
            case ScopeTokenReadOnly:
                scope = ElevatedSessionScope.ReadOnlyMonitoringAndDiagnostics;
                return true;
            case ScopeTokenMaintDismCleanup:
                scope = ElevatedSessionScope.MaintenanceDismStartComponentCleanup;
                return true;
            case ScopeTokenMaintDismRestore:
                scope = ElevatedSessionScope.MaintenanceDismRestoreHealth;
                return true;
            case ScopeTokenDefenderScan:
                scope = ElevatedSessionScope.DefenderQuickScan;
                return true;
            case ScopeTokenDefenderUpdate:
                scope = ElevatedSessionScope.DefenderSignatureUpdate;
                return true;
            case ScopeTokenMaintSfcScanNow:
                scope = ElevatedSessionScope.MaintenanceSfcScanNow;
                return true;
            default:
                scope = default;
                return false;
        }
    }

    public static bool TryGetRequiredScopeForOperation(string operation, out ElevatedSessionScope scope)
    {
        switch (operation)
        {
            case MaintDismStartComponentCleanup:
                scope = ElevatedSessionScope.MaintenanceDismStartComponentCleanup;
                return true;
            case MaintDismRestoreHealth:
                scope = ElevatedSessionScope.MaintenanceDismRestoreHealth;
                return true;
            case SecDefenderQuickScan:
                scope = ElevatedSessionScope.DefenderQuickScan;
                return true;
            case SecDefenderUpdateSignatures:
                scope = ElevatedSessionScope.DefenderSignatureUpdate;
                return true;
            case MaintSfcScanNow:
                scope = ElevatedSessionScope.MaintenanceSfcScanNow;
                return true;
            default:
                if (ReadOnlyOperations.Contains(operation))
                {
                    scope = ElevatedSessionScope.ReadOnlyMonitoringAndDiagnostics;
                    return true;
                }
                scope = default;
                return false;
        }
    }

    public static bool IsAllowedInScope(string? operation, ElevatedSessionScope scope)
    {
        if (string.IsNullOrWhiteSpace(operation) || WithheldOperations.Contains(operation) || !AllowedOperations.Contains(operation))
        {
            return false;
        }

        return scope switch
        {
            ElevatedSessionScope.ReadOnlyMonitoringAndDiagnostics => ReadOnlyOperations.Contains(operation),
            ElevatedSessionScope.MaintenanceDismStartComponentCleanup => operation is Ping or Shutdown or GetCapabilities or MaintDismStartComponentCleanup or DiagPollJob or DiagCancelJob,
            ElevatedSessionScope.MaintenanceDismRestoreHealth => operation is Ping or Shutdown or GetCapabilities or MaintDismRestoreHealth or DiagPollJob or DiagCancelJob,
            ElevatedSessionScope.DefenderQuickScan => operation is Ping or Shutdown or GetCapabilities or SecDefenderQuickScan or DiagPollJob,
            ElevatedSessionScope.DefenderSignatureUpdate => operation is Ping or Shutdown or GetCapabilities or SecDefenderUpdateSignatures or DiagPollJob,
            ElevatedSessionScope.MaintenanceSfcScanNow => operation is Ping or Shutdown or GetCapabilities or MaintSfcScanNow or DiagPollJob or DiagCancelJob,
            _ => false
        };
    }

    public static IReadOnlyList<string> GetOperationsForScope(ElevatedSessionScope scope) =>
        AllowedOperations.Where(op => IsAllowedInScope(op, scope)).OrderBy(op => op, StringComparer.Ordinal).ToList();
}

/// <summary>
/// Strictly typed local IPC request sent from Vergil.Desktop (standard user) to Vergil.Elevated (administrator).
/// AuthToken carries a per-request HMAC-SHA256 proof ("hmac256:&lt;hex&gt;") derived from the bootstrap session secret
/// so the raw secret is never transmitted over the named pipe.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PrivilegedRequest(
    string Operation,
    string RequestId,
    string AuthToken,
    bool AllowActiveGpuPolling = false,
    bool IncludeMotherboardFans = false,
    string? VolumeLetter = null,
    string? JobId = null,
    string? TargetOperation = null,
    string? TargetRequestId = null);

public sealed record ElevatedDiagnosticJobStartPayload(
    string JobId,
    string Operation,
    bool IsServicingOperation,
    DateTimeOffset StartedAtUtc,
    bool DetachedProcessStarted = false,
    int? DetachedProcessId = null,
    long? ProcessCreationTime100ns = null,
    DateTimeOffset? ProcessCreationTimeUtc = null,
    string? CaptureFileName = null,
    uint? CaptureFileVolumeSerial = null,
    ulong? CaptureFileIndex = null);

public sealed record ElevatedDiagnosticJobStatusPayload(
    string JobId,
    string Operation,
    bool IsCompleted,
    bool WasCancelled,
    bool IsServicingOperation,
    int? ExitCode,
    string? StdOut,
    string? StdErr,
    long DurationMs,
    string? Error = null,
    int? ProgressPercent = null,
    int? DetachedProcessId = null,
    string? CaptureFilePath = null,
    bool PendingReconciliation = false,
    long? ProcessCreationTime100ns = null,
    DateTimeOffset? ProcessCreationTimeUtc = null,
    string? CaptureFileName = null,
    uint? CaptureFileVolumeSerial = null,
    ulong? CaptureFileIndex = null,
    bool ConfirmedFailedBeforeLaunch = false);

/// <summary>
/// Authenticated read-only response payload for querying protected worker-side servicing evidence (R-011B-01).
/// Never exposes arbitrary filesystem paths or contents outside the verified servicing directory.
/// </summary>
public sealed record ElevatedServicingEvidencePayload(
    bool Found,
    bool Ambiguous = false,
    string? RejectionReason = null,
    string? JobId = null,
    string? RequestId = null,
    string? Operation = null,
    string? State = null,
    DateTimeOffset? UpdatedAtUtc = null,
    int? ProcessId = null,
    long? ProcessCreationTime100ns = null,
    DateTimeOffset? ProcessCreationTimeUtc = null,
    string? CaptureFileName = null,
    uint? CaptureFileVolumeSerial = null,
    ulong? CaptureFileIndex = null,
    int? ExitCode = null,
    string? StdOutExcerpt = null,
    string? Error = null);

public sealed record ElevatedDiagnosticCancelPayload(
    string JobId,
    bool Cancelled,
    bool DeferredForServicing,
    string Message);

public sealed record PrivilegedResponse(
    string Operation,
    bool Ok,
    string? RequestId = null,
    string? Error = null,
    string? PayloadJson = null,
    int? ServerPid = null,
    string? ServerAuthProof = null,
    PrivilegedExecutionDisposition ExecutionDisposition = PrivilegedExecutionDisposition.Unknown);

public sealed record HelperCapabilitiesPayload(
    bool IsElevated,
    bool IsPawnIoInstalled,
    string? PawnIoVersion,
    bool IsPawnIoAccessible,
    IReadOnlyList<string> SupportedOperations,
    string? SessionScope = null,
    IReadOnlyList<string>? WithheldOperations = null);

public sealed record ElevatedGpuSensorReading(
    string Name,
    string Vendor,
    bool IsDedicated,
    bool WasSkippedAsAsleep,
    double? TemperatureC,
    double? HotspotTemperatureC,
    double? UtilizationPercent,
    double? CoreClockMHz,
    double? MemoryClockMHz,
    double? PowerW,
    double? FanSpeedRpm,
    string DataSource,
    string? PnpDeviceId = null,
    string? PciBusId = null,
    string? AdapterUuid = null,
    uint? PciVendorId = null,
    uint? PciDeviceId = null,
    double? CriticalTemperatureC = null,
    string? CriticalTemperatureSource = null);

public sealed record ElevatedStorageSmartReading(
    int DriveIndex,
    double? TemperatureC,
    double? WearPercent,
    double? PowerOnHours,
    double? ReadErrorsTotal,
    double? WriteErrorsTotal,
    string DataSource,
    bool HasNvmeHealthLog = false,
    byte? NvmeCriticalWarning = null,
    double? NvmeAvailableSparePercent = null,
    double? NvmeAvailableSpareThresholdPercent = null,
    double? NvmePercentageUsed = null,
    double? NvmeMediaErrors = null,
    bool NvmeMediaErrorsApproximate = false,
    string? TemperatureSource = null,
    string? PowerOnHoursSource = null);

public sealed record ElevatedFanReading(
    string DeviceName,
    string SensorName,
    double Rpm,
    string DataSource,
    bool IsMeasuredTachometer = true,
    double? DesiredSpeedRpm = null);

public sealed record AdvancedSensorSnapshotPayload(
    DateTimeOffset CapturedAtUtc,
    bool IsPawnIoAvailable,
    double? CpuTemperatureC,
    string? CpuTemperatureSource,
    double? CpuPackagePowerW,
    string? CpuPowerSource,
    bool? CpuThermalThrottling,
    IReadOnlyList<ElevatedGpuSensorReading> Gpus,
    IReadOnlyList<ElevatedStorageSmartReading> StorageSmart,
    IReadOnlyList<ElevatedFanReading> Fans,
    IReadOnlyList<string> DiagnosticsNotes);

public sealed record PrivilegedValidationResult(
    bool IsValid,
    PrivilegedRequest? Request,
    string? Error,
    bool IsAuthenticationFailure = false);

/// <summary>
/// Canonical JSON serialization options shared by Vergil.Desktop (client) and Vergil.Elevated (server).
/// </summary>
public static class PrivilegedJson
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public static readonly JsonSerializerOptions DeserializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 8,
        Converters = { new JsonStringEnumConverter() }
    };
}

/// <summary>
/// Mutual HMAC-SHA256 request and response authentication derived from the 256-bit bootstrap session secret (V-13).
/// Ensures:
/// 1. Raw bootstrap session secrets are never transmitted over the named pipe.
/// 2. Requests cryptographically bind operation, requestId, and parameters.
/// 3. Responses cryptographically prove server identity and bind requestId, operation, outcome, serverPid, and payload.
/// </summary>
public static class PrivilegedIpcAuthenticator
{
    public const string ProofPrefix = "hmac256:";

    public static PrivilegedRequest CreateSignedRequest(
        string sessionSecret,
        string operation,
        string requestId,
        bool allowActiveGpuPolling = false,
        bool includeMotherboardFans = false,
        string? volumeLetter = null,
        string? jobId = null,
        string? targetOperation = null,
        string? targetRequestId = null)
    {
        string proof = ComputeRequestProof(
            sessionSecret,
            operation,
            requestId,
            allowActiveGpuPolling,
            includeMotherboardFans,
            volumeLetter,
            jobId,
            targetOperation,
            targetRequestId);

        return new PrivilegedRequest(
            Operation: operation,
            RequestId: requestId,
            AuthToken: proof,
            AllowActiveGpuPolling: allowActiveGpuPolling,
            IncludeMotherboardFans: includeMotherboardFans,
            VolumeLetter: volumeLetter,
            JobId: jobId,
            TargetOperation: targetOperation,
            TargetRequestId: targetRequestId);
    }

    public static string ComputeRequestProof(
        string sessionSecret,
        string operation,
        string requestId,
        bool allowActiveGpuPolling,
        bool includeMotherboardFans,
        string? volumeLetter,
        string? jobId,
        string? targetOperation = null,
        string? targetRequestId = null)
    {
        string canonical = string.Join(
            '|',
            "VERGIL-IPC-REQ-V1",
            operation ?? string.Empty,
            requestId ?? string.Empty,
            allowActiveGpuPolling ? "1" : "0",
            includeMotherboardFans ? "1" : "0",
            volumeLetter ?? string.Empty,
            jobId ?? string.Empty,
            targetOperation ?? string.Empty,
            targetRequestId ?? string.Empty);

        return ComputePrefixedHmac(sessionSecret, canonical);
    }

    public static bool VerifyRequestProof(string sessionSecret, PrivilegedRequest request)
    {
        if (string.IsNullOrWhiteSpace(sessionSecret)
            || request is null
            || string.IsNullOrWhiteSpace(request.AuthToken)
            || !request.AuthToken.StartsWith(ProofPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string expected = ComputeRequestProof(
            sessionSecret,
            request.Operation,
            request.RequestId,
            request.AllowActiveGpuPolling,
            request.IncludeMotherboardFans,
            request.VolumeLetter,
            request.JobId,
            request.TargetOperation,
            request.TargetRequestId);

        return PrivilegedRequestValidator.FixedTimeEquals(request.AuthToken, expected);
    }

    public static string ComputeResponseProof(
        string sessionSecret,
        string operation,
        bool ok,
        string? requestId,
        string? error,
        string? payloadJson,
        int? serverPid,
        PrivilegedExecutionDisposition executionDisposition = PrivilegedExecutionDisposition.Unknown)
    {
        string payloadHash = ComputeSha256Hex(payloadJson ?? string.Empty);
        string errorHash = ComputeSha256Hex(error ?? string.Empty);
        string canonical = string.Join(
            '|',
            "VERGIL-IPC-RESP-V1",
            operation ?? string.Empty,
            ok ? "1" : "0",
            requestId ?? string.Empty,
            serverPid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            payloadHash,
            errorHash,
            ((int)executionDisposition).ToString(System.Globalization.CultureInfo.InvariantCulture));

        return ComputePrefixedHmac(sessionSecret, canonical);
    }

    public static bool VerifyResponseProof(
        string sessionSecret,
        PrivilegedResponse response,
        string expectedOperation,
        string expectedRequestId,
        int? expectedServerPid = null)
    {
        if (string.IsNullOrWhiteSpace(sessionSecret)
            || response is null
            || string.IsNullOrWhiteSpace(response.ServerAuthProof)
            || !response.ServerAuthProof.StartsWith(ProofPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(response.Operation, expectedOperation, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(response.RequestId, expectedRequestId, StringComparison.Ordinal))
        {
            return false;
        }

        if (expectedServerPid.HasValue && response.ServerPid != expectedServerPid.Value)
        {
            return false;
        }

        string expected = ComputeResponseProof(
            sessionSecret,
            response.Operation,
            response.Ok,
            response.RequestId,
            response.Error,
            response.PayloadJson,
            response.ServerPid,
            response.ExecutionDisposition);

        return PrivilegedRequestValidator.FixedTimeEquals(response.ServerAuthProof, expected);
    }

    private static string ComputePrefixedHmac(string secret, string canonicalData)
    {
        byte[] key = Encoding.UTF8.GetBytes(secret);
        byte[] data = Encoding.UTF8.GetBytes(canonicalData);
        using var hmac = new HMACSHA256(key);
        byte[] hash = hmac.ComputeHash(data);
        return ProofPrefix + Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string ComputeSha256Hex(string input)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
}

/// <summary>
/// Validates local IPC requests against payload limits, JSON depth, constant-time HMAC-SHA256 authentication,
/// strict operation allowlisting, withheld-operation blocking, and session authorization scope.
/// </summary>
public static class PrivilegedRequestValidator
{
    public const int MaxMessageBytes = PrivilegedIpcFraming.MaxRequestBytes;
    public const int MaxRequestIdLength = 64;

    private static readonly JsonSerializerOptions DeserializerOptions = PrivilegedJson.DeserializerOptions;

    public static PrivilegedValidationResult Validate(
        string? rawJson,
        string expectedAuthToken,
        ElevatedSessionScope? sessionScope = null)
    {
        if (string.IsNullOrWhiteSpace(expectedAuthToken))
        {
            return new PrivilegedValidationResult(false, null, "IPC server authentication secret is not configured.", IsAuthenticationFailure: true);
        }

        if (string.IsNullOrWhiteSpace(rawJson) || Encoding.UTF8.GetByteCount(rawJson) > MaxMessageBytes)
        {
            return new PrivilegedValidationResult(false, null, "IPC request rejected: empty or exceeds maximum message size.", IsAuthenticationFailure: true);
        }

        PrivilegedRequest? req;
        try
        {
            req = JsonSerializer.Deserialize<PrivilegedRequest>(rawJson, DeserializerOptions);
        }
        catch (JsonException)
        {
            return new PrivilegedValidationResult(false, null, "IPC request rejected: malformed JSON payload.", IsAuthenticationFailure: true);
        }

        if (req is null)
        {
            return new PrivilegedValidationResult(false, null, "IPC request rejected: null request object.", IsAuthenticationFailure: true);
        }

        if (!PrivilegedIpcAuthenticator.VerifyRequestProof(expectedAuthToken, req))
        {
            return new PrivilegedValidationResult(false, null, "IPC request rejected: unauthorized caller token.", IsAuthenticationFailure: true);
        }

        if (string.IsNullOrWhiteSpace(req.RequestId)
            || req.RequestId.Length > MaxRequestIdLength
            || !IsValidRequestId(req.RequestId))
        {
            return new PrivilegedValidationResult(false, null, "IPC request rejected: invalid requestId.");
        }

        if (PrivilegedOperations.IsWithheldOperation(req.Operation))
        {
            return new PrivilegedValidationResult(
                false,
                null,
                $"IPC request rejected: operation '{req.Operation}' is withheld in this release pending verified command-provider provenance.");
        }

        if (string.IsNullOrWhiteSpace(req.Operation) || !PrivilegedOperations.AllowedOperations.Contains(req.Operation))
        {
            return new PrivilegedValidationResult(false, null, $"IPC request rejected: operation '{req.Operation ?? string.Empty}' is not allowlisted.");
        }

        if (sessionScope.HasValue && !PrivilegedOperations.IsAllowedInScope(req.Operation, sessionScope.Value))
        {
            return new PrivilegedValidationResult(
                false,
                null,
                $"IPC request rejected: operation '{req.Operation}' is outside the authorized session scope '{PrivilegedOperations.ToCliScopeToken(sessionScope.Value)}'.");
        }

        if (PrivilegedOperations.IsDefenderMutation(req.Operation) && (req.AllowActiveGpuPolling || req.IncludeMotherboardFans))
            return new(false, null, "Unexpected sensor options for a Defender operation.");

        // Strict parameter validation for volume-targeted diagnostic operations (single ASCII drive letter A-Z only).
        if (req.Operation is PrivilegedOperations.DiagChkdskReadOnly or PrivilegedOperations.DiagQueryVolumeDirtyBit)
        {
            if (!Vergil.Core.Diagnostics.DiagnosticCatalog.TryNormalizeVolumeLetter(req.VolumeLetter, out _))
            {
                return new PrivilegedValidationResult(false, null, "IPC request rejected: invalid or missing volume letter (expected single local drive letter such as 'C:').");
            }
        }
        else if (!string.IsNullOrEmpty(req.VolumeLetter))
        {
            return new PrivilegedValidationResult(false, null, "IPC request rejected: unexpected volumeLetter parameter for this operation.");
        }

        // Strict parameter validation for diagnostic job polling/cancellation and protected servicing evidence queries.
        if (req.Operation is PrivilegedOperations.DiagPollJob or PrivilegedOperations.DiagCancelJob)
        {
            if (!IsValidHexJobId(req.JobId))
            {
                return new PrivilegedValidationResult(false, null, "IPC request rejected: invalid or missing diagnostic jobId.");
            }
            if (!string.IsNullOrEmpty(req.TargetOperation) || !string.IsNullOrEmpty(req.TargetRequestId))
            {
                return new PrivilegedValidationResult(false, null, "IPC request rejected: unexpected correlation parameters for this operation.");
            }
        }
        else if (req.Operation == PrivilegedOperations.DiagQueryServicingEvidence)
        {
            // R-011B-01: Require strict allowlisted mutating operation + valid RequestId; optional 32-hex JobId.
            // Missing correlation identifiers MUST NEVER act as unrestricted wildcards.
            if (string.IsNullOrWhiteSpace(req.TargetOperation) || !PrivilegedOperations.IsServicingMutation(req.TargetOperation))
            {
                return new PrivilegedValidationResult(false, null, "IPC request rejected: invalid or non-servicing targetOperation for evidence query.");
            }

            if (string.IsNullOrWhiteSpace(req.TargetRequestId)
                || req.TargetRequestId.Length > MaxRequestIdLength
                || !IsValidRequestId(req.TargetRequestId))
            {
                return new PrivilegedValidationResult(false, null, "IPC request rejected: invalid or missing targetRequestId for evidence query.");
            }

            if (!string.IsNullOrEmpty(req.JobId) && !IsValidHexJobId(req.JobId))
            {
                return new PrivilegedValidationResult(false, null, "IPC request rejected: malformed jobId for evidence query.");
            }
        }
        else
        {
            if (!string.IsNullOrEmpty(req.JobId))
            {
                return new PrivilegedValidationResult(false, null, "IPC request rejected: unexpected jobId parameter for this operation.");
            }
            if (!string.IsNullOrEmpty(req.TargetOperation) || !string.IsNullOrEmpty(req.TargetRequestId))
            {
                return new PrivilegedValidationResult(false, null, "IPC request rejected: unexpected correlation parameters for this operation.");
            }
        }

        return new PrivilegedValidationResult(true, req, null);
    }

    public static bool IsValidRequestId(string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > MaxRequestIdLength)
        {
            return false;
        }
        foreach (char c in requestId)
        {
            bool ok = (c >= '0' && c <= '9')
                || (c >= 'a' && c <= 'z')
                || (c >= 'A' && c <= 'Z')
                || c == '-'
                || c == '_';
            if (!ok) return false;
        }
        return true;
    }

    public static bool IsValidHexJobId(string? jobId)
    {
        if (string.IsNullOrEmpty(jobId) || jobId.Length != 32)
        {
            return false;
        }
        foreach (char c in jobId)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return true;
    }

    public static bool FixedTimeEquals(string a, string b)
    {
        byte[] aBytes = Encoding.UTF8.GetBytes(a);
        byte[] bBytes = Encoding.UTF8.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
    }
}
