using System.Text.Json.Serialization;

namespace Vergil.Core.Messaging;

/// <summary>
/// Defines the strictly allowlisted IPC action names accepted by the WPF host
/// and host-pushed event action names sent to the local React UI.
/// </summary>
public static class HostBridgeActions
{
    public const string GetMetadata = "app:getMetadata";
    public const string NavigationChanged = "app:navigationChanged";
    public const string GetTelemetrySnapshot = "telemetry:getSnapshot";
    public const string GetTelemetryHistory = "telemetry:getHistory";
    public const string GetProcesses = "telemetry:getProcesses";
    public const string GetMonitoringModeStatus = "monitoring:getModeStatus";
    public const string SetMonitoringMode = "monitoring:setMode";
    public const string GetDefenderStatus = "security:getDefenderStatus";

    // Host-pushed event action (not accepted as an inbound client request)
    public const string TelemetrySnapshotEvent = "telemetry:snapshot";

    public static readonly IReadOnlySet<string> AllowedRequests = new HashSet<string>(StringComparer.Ordinal)
    {
        GetMetadata,
        NavigationChanged,
        GetTelemetrySnapshot,
        GetTelemetryHistory,
        GetProcesses,
        GetMonitoringModeStatus,
        SetMonitoringMode,
        GetDefenderStatus
    };

    public static readonly IReadOnlySet<string> AllowedMonitoringModes = new HashSet<string>(StringComparer.Ordinal)
    {
        "Standard",
        "Advanced"
    };

    public static readonly IReadOnlySet<string> AllowedSections = new HashSet<string>(StringComparer.Ordinal)
    {
        "dashboard",
        "hardware",
        "diagnostics",
        "maintenance",
        "security",
        "activity",
        "settings"
    };

    public static readonly IReadOnlySet<string> AllowedHistoryRanges = new HashSet<string>(StringComparer.Ordinal)
    {
        "5m",
        "15m",
        "1h",
        "24h",
        "7d"
    };
}

/// <summary>
/// Narrowly scoped incoming message from the WebView2 frontend to the WPF host.
/// </summary>
public sealed record HostBridgeRequest(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("section")] string? Section = null,
    [property: JsonPropertyName("range")] string? Range = null,
    [property: JsonPropertyName("mode")] string? Mode = null,
    [property: JsonPropertyName("allowActiveGpuPolling")] bool? AllowActiveGpuPolling = null,
    [property: JsonPropertyName("requestId")] string? RequestId = null);

/// <summary>
/// Outgoing typed response or push event sent from the WPF host back to the WebView2 frontend.
/// </summary>
public sealed record HostBridgeResponse(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("payload")] object? Payload = null,
    [property: JsonPropertyName("error")] string? Error = null,
    [property: JsonPropertyName("requestId")] string? RequestId = null);
