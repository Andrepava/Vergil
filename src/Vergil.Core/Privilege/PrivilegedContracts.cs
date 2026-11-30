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
/// Arbitrary command execution, shell invocation, hardware tuning, and maintenance operations are never permitted.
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

    // Strictly allowlisted user-confirmed Windows maintenance/repair servicing operations (never /ResetBase or arbitrary commands).
    public const string MaintDismStartComponentCleanup = "maintenance:dismStartComponentCleanup";
    public const string MaintDismRestoreHealth = "maintenance:dismRestoreHealth";
    public const string MaintSfcScanNow = "maintenance:sfcScanNow";

    // Strictly allowlisted user-confirmed Microsoft Defender operations (fixed System32 commands only; never modifies AV settings).
    public const string SecDefenderUpdateSignatures = "security:defenderUpdateSignatures";
    public const string SecDefenderQuickScan = "security:defenderQuickScan";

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
        MaintDismStartComponentCleanup,
        MaintDismRestoreHealth,
        MaintSfcScanNow,
        SecDefenderUpdateSignatures,
        SecDefenderQuickScan
    };
}

/// <summary>
/// Strictly typed local IPC request sent from Vergil.Desktop (standard user) to Vergil.Elevated (administrator).
/// Contains zero arbitrary string command/path parameters.
/// </summary>
public sealed record PrivilegedRequest(
    string Operation,
    string RequestId,
    string AuthToken,
    bool AllowActiveGpuPolling = false,
    bool IncludeMotherboardFans = false,
    string? VolumeLetter = null,
    string? JobId = null);

public sealed record ElevatedDiagnosticJobStartPayload(
    string JobId,
    string Operation,
    bool IsServicingOperation,
    DateTimeOffset StartedAtUtc);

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
    int? ProgressPercent = null);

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
    string? PayloadJson = null);

public sealed record HelperCapabilitiesPayload(
    bool IsElevated,
    bool IsPawnIoInstalled,
    string? PawnIoVersion,
    bool IsPawnIoAccessible,
    IReadOnlyList<string> SupportedOperations);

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
    string DataSource);

public sealed record ElevatedStorageSmartReading(
    int DriveIndex,
    double? TemperatureC,
    double? WearPercent,
    double? PowerOnHours,
    double? ReadErrorsTotal,
    double? WriteErrorsTotal,
    string DataSource);

public sealed record ElevatedFanReading(
    string DeviceName,
    string SensorName,
    double Rpm,
    string DataSource);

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
    string? Error);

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
/// Validates local IPC requests against payload limits, JSON depth, constant-time session token authentication,
/// and the strict privileged operation allowlist.
/// </summary>
public static class PrivilegedRequestValidator
{
    public const int MaxMessageBytes = 16 * 1024;
    public const int MaxRequestIdLength = 64;

    private static readonly JsonSerializerOptions DeserializerOptions = PrivilegedJson.DeserializerOptions;

    public static PrivilegedValidationResult Validate(string? rawJson, string expectedAuthToken)
    {
        if (string.IsNullOrWhiteSpace(expectedAuthToken))
        {
            return new PrivilegedValidationResult(false, null, "IPC server authentication secret is not configured.");
        }

        if (string.IsNullOrWhiteSpace(rawJson) || Encoding.UTF8.GetByteCount(rawJson) > MaxMessageBytes)
        {
            return new PrivilegedValidationResult(false, null, "IPC request rejected: empty or exceeds maximum message size.");
        }

        PrivilegedRequest? req;
        try
        {
            req = JsonSerializer.Deserialize<PrivilegedRequest>(rawJson, DeserializerOptions);
        }
        catch (JsonException)
        {
            return new PrivilegedValidationResult(false, null, "IPC request rejected: malformed JSON payload.");
        }

        if (req is null)
        {
            return new PrivilegedValidationResult(false, null, "IPC request rejected: null request object.");
        }

        if (string.IsNullOrWhiteSpace(req.AuthToken) || !FixedTimeEquals(req.AuthToken, expectedAuthToken))
        {
            return new PrivilegedValidationResult(false, null, "IPC request rejected: unauthorized caller token.");
        }

        if (string.IsNullOrWhiteSpace(req.Operation) || !PrivilegedOperations.AllowedOperations.Contains(req.Operation))
        {
            return new PrivilegedValidationResult(false, null, $"IPC request rejected: operation '{req.Operation ?? string.Empty}' is not allowlisted.");
        }

        if (string.IsNullOrWhiteSpace(req.RequestId) || req.RequestId.Length > MaxRequestIdLength)
        {
            return new PrivilegedValidationResult(false, null, "IPC request rejected: invalid requestId.");
        }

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

        // Strict parameter validation for diagnostic job polling/cancellation (32-char hex jobId only).
        if (req.Operation is PrivilegedOperations.DiagPollJob or PrivilegedOperations.DiagCancelJob)
        {
            if (!IsValidHexJobId(req.JobId))
            {
                return new PrivilegedValidationResult(false, null, "IPC request rejected: invalid or missing diagnostic jobId.");
            }
        }
        else if (!string.IsNullOrEmpty(req.JobId))
        {
            return new PrivilegedValidationResult(false, null, "IPC request rejected: unexpected jobId parameter for this operation.");
        }

        return new PrivilegedValidationResult(true, req, null);
    }

    private static bool IsValidHexJobId(string? jobId)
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
