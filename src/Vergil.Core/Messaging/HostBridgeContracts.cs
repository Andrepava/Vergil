using System.Text.Json.Serialization;

namespace Vergil.Core.Messaging;

/// <summary>
/// Strongly typed enum of allowlisted inbound host bridge actions (V-24).
/// Dispatch and execution-lane routing strictly use this validated typed identifier,
/// never raw JSON substring matching.
/// </summary>
public enum HostBridgeActionKind
{
    GetMetadata,
    NavigationChanged,
    GetTelemetrySnapshot,
    GetTelemetryHistory,
    GetProcesses,
    GetMonitoringModeStatus,
    SetMonitoringMode,
    GetDefenderStatus,
    QueryActivityEvents,
    ExportActivityEvents,
    GetStorageStatistics,
    ClearStorageData,
    GetDiagnosticsState,
    StartDiagnosticsRun,
    CancelDiagnosticsRun,
    ExportBatteryReport,
    GetMaintenanceState,
    PreviewMaintenanceOperation,
    ExecuteMaintenanceOperation,
    ReconcileMaintenanceServicing,
    GetSecurityUpdatesState,
    RunDefenderAction,
    DiscoverWinGetUpdates,
    ExecuteWinGetUpdates,
    ReconcileSoftwareUpdates,
    RecoverInterruptedSoftwareUpdate,
    GetSettings,
    UpdateSettings,
    GetNotifications,
    MarkNotificationsRead,
    DismissNotification,
    ClearNotifications,
    OpenNativeWindowsTool
}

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
    public const string QueryActivityEvents = "activity:query";
    public const string ExportActivityEvents = "activity:export";
    public const string GetStorageStatistics = "storage:getStats";
    public const string ClearStorageData = "storage:clearData";
    public const string GetDiagnosticsState = "diagnostics:getState";
    public const string StartDiagnosticsRun = "diagnostics:startRun";
    public const string CancelDiagnosticsRun = "diagnostics:cancelRun";
    public const string ExportBatteryReport = "diagnostics:exportBatteryReport";
    public const string GetMaintenanceState = "maintenance:getState";
    public const string PreviewMaintenanceOperation = "maintenance:preview";
    public const string ExecuteMaintenanceOperation = "maintenance:execute";
    public const string ReconcileMaintenanceServicing = "maintenance:reconcile";
    public const string GetSecurityUpdatesState = "security:getState";
    public const string RunDefenderAction = "security:runDefenderAction";
    public const string DiscoverWinGetUpdates = "updates:discover";
    public const string ExecuteWinGetUpdates = "updates:installSelected";
    public const string ReconcileSoftwareUpdates = "updates:reconcile";
    public const string RecoverInterruptedSoftwareUpdate = "updates:recoverInterrupted";
    public const string GetSettings = "settings:get";
    public const string UpdateSettings = "settings:update";
    public const string GetNotifications = "notifications:get";
    public const string MarkNotificationsRead = "notifications:markRead";
    public const string DismissNotification = "notifications:dismiss";
    public const string ClearNotifications = "notifications:clearAll";
    public const string OpenNativeWindowsTool = "system:openNativeTool";

    // Host-pushed event actions (not accepted as inbound client requests)
    public const string TelemetrySnapshotEvent = "telemetry:snapshot";
    public const string NotificationsUpdatedEvent = "notifications:updated";
    public const string OpenNotificationsUiEvent = "ui:openNotifications";

    public static readonly IReadOnlyDictionary<string, HostBridgeActionKind> ActionMap =
        new Dictionary<string, HostBridgeActionKind>(StringComparer.Ordinal)
        {
            [GetMetadata] = HostBridgeActionKind.GetMetadata,
            [NavigationChanged] = HostBridgeActionKind.NavigationChanged,
            [GetTelemetrySnapshot] = HostBridgeActionKind.GetTelemetrySnapshot,
            [GetTelemetryHistory] = HostBridgeActionKind.GetTelemetryHistory,
            [GetProcesses] = HostBridgeActionKind.GetProcesses,
            [GetMonitoringModeStatus] = HostBridgeActionKind.GetMonitoringModeStatus,
            [SetMonitoringMode] = HostBridgeActionKind.SetMonitoringMode,
            [GetDefenderStatus] = HostBridgeActionKind.GetDefenderStatus,
            [QueryActivityEvents] = HostBridgeActionKind.QueryActivityEvents,
            [ExportActivityEvents] = HostBridgeActionKind.ExportActivityEvents,
            [GetStorageStatistics] = HostBridgeActionKind.GetStorageStatistics,
            [ClearStorageData] = HostBridgeActionKind.ClearStorageData,
            [GetDiagnosticsState] = HostBridgeActionKind.GetDiagnosticsState,
            [StartDiagnosticsRun] = HostBridgeActionKind.StartDiagnosticsRun,
            [CancelDiagnosticsRun] = HostBridgeActionKind.CancelDiagnosticsRun,
            [ExportBatteryReport] = HostBridgeActionKind.ExportBatteryReport,
            [GetMaintenanceState] = HostBridgeActionKind.GetMaintenanceState,
            [PreviewMaintenanceOperation] = HostBridgeActionKind.PreviewMaintenanceOperation,
            [ExecuteMaintenanceOperation] = HostBridgeActionKind.ExecuteMaintenanceOperation,
            [ReconcileMaintenanceServicing] = HostBridgeActionKind.ReconcileMaintenanceServicing,
            [GetSecurityUpdatesState] = HostBridgeActionKind.GetSecurityUpdatesState,
            [RunDefenderAction] = HostBridgeActionKind.RunDefenderAction,
            [DiscoverWinGetUpdates] = HostBridgeActionKind.DiscoverWinGetUpdates,
            [ExecuteWinGetUpdates] = HostBridgeActionKind.ExecuteWinGetUpdates,
            [ReconcileSoftwareUpdates] = HostBridgeActionKind.ReconcileSoftwareUpdates,
            [RecoverInterruptedSoftwareUpdate] = HostBridgeActionKind.RecoverInterruptedSoftwareUpdate,
            [GetSettings] = HostBridgeActionKind.GetSettings,
            [UpdateSettings] = HostBridgeActionKind.UpdateSettings,
            [GetNotifications] = HostBridgeActionKind.GetNotifications,
            [MarkNotificationsRead] = HostBridgeActionKind.MarkNotificationsRead,
            [DismissNotification] = HostBridgeActionKind.DismissNotification,
            [ClearNotifications] = HostBridgeActionKind.ClearNotifications,
            [OpenNativeWindowsTool] = HostBridgeActionKind.OpenNativeWindowsTool
        };

    public static bool TryParseAction(string? action, out HostBridgeActionKind kind)
    {
        if (string.IsNullOrWhiteSpace(action))
        {
            kind = default;
            return false;
        }

        return ActionMap.TryGetValue(action, out kind);
    }

    public static readonly IReadOnlySet<string> AllowedRequests = new HashSet<string>(ActionMap.Keys, StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> AllowedNativeWindowsTools = new HashSet<string>(StringComparer.Ordinal)
    {
        NativeWindowsToolTargets.VolumeProperties,
        NativeWindowsToolTargets.EventViewer,
        NativeWindowsToolTargets.TaskManagerStartup,
        NativeWindowsToolTargets.WindowsUpdate,
        NativeWindowsToolTargets.RecycleBin,
        NativeWindowsToolTargets.WindowsSecurity,
        NativeWindowsToolTargets.StorageSettings,
        NativeWindowsToolTargets.MicrosoftStoreUpdates
    };

    public static readonly IReadOnlySet<string> AllowedExportFormats = new HashSet<string>(StringComparer.Ordinal)
    {
        "csv",
        "txt",
        "html"
    };

    public static readonly IReadOnlySet<string> AllowedClearTargets = new HashSet<string>(StringComparer.Ordinal)
    {
        "telemetry",
        "activity"
    };

    public static readonly IReadOnlySet<string> AllowedActivityRanges = new HashSet<string>(StringComparer.Ordinal)
    {
        "24h",
        "7d",
        "90d",
        "all"
    };

    public static readonly IReadOnlySet<string> AllowedActivityCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "all",
        "system",
        "monitoring",
        "diagnostics",
        "maintenance",
        "security",
        "persistence"
    };

    public static readonly IReadOnlySet<string> AllowedActivitySeverities = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "all",
        "info",
        "warning",
        "critical"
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
    [property: JsonPropertyName("keyword")] string? Keyword = null,
    [property: JsonPropertyName("category")] string? Category = null,
    [property: JsonPropertyName("severity")] string? Severity = null,
    [property: JsonPropertyName("page")] int? Page = null,
    [property: JsonPropertyName("pageSize")] int? PageSize = null,
    [property: JsonPropertyName("format")] string? Format = null,
    [property: JsonPropertyName("target")] string? Target = null,
    [property: JsonPropertyName("confirmed")] bool? Confirmed = null,
    [property: JsonPropertyName("checkIds")] IReadOnlyList<string>? CheckIds = null,
    [property: JsonPropertyName("volumeLetter")] string? VolumeLetter = null,
    [property: JsonPropertyName("operationId")] string? OperationId = null,
    [property: JsonPropertyName("operationInstanceId")] string? OperationInstanceId = null,
    [property: JsonPropertyName("previewId")] string? PreviewId = null,
    [property: JsonPropertyName("selectedCandidateIds")] IReadOnlyList<string>? SelectedCandidateIds = null,
    [property: JsonPropertyName("packages")] IReadOnlyList<Vergil.Core.Security.WinGetSelectedPackageRequest>? Packages = null,
    [property: JsonPropertyName("settings")] Vergil.Core.Settings.AppSettingsUpdateRequest? Settings = null,
    [property: JsonPropertyName("notificationId")] long? NotificationId = null,
    [property: JsonPropertyName("toolTarget")] string? ToolTarget = null,
    [property: JsonPropertyName("requestId")] string? RequestId = null);

/// <summary>
/// Strictly allowlisted native Windows utility navigation targets.
/// Never accepts arbitrary executables, paths, shell commands, or repair flags.
/// </summary>
public static class NativeWindowsToolTargets
{
    public const string VolumeProperties = "volumeProperties";
    public const string EventViewer = "eventViewer";
    public const string TaskManagerStartup = "taskManagerStartup";
    public const string WindowsUpdate = "windowsUpdate";
    public const string RecycleBin = "recycleBin";
    public const string WindowsSecurity = "windowsSecurity";
    public const string StorageSettings = "storageSettings";
    public const string MicrosoftStoreUpdates = "microsoftStoreUpdates";
}

public sealed record NativeWindowsToolOpenResult(
    bool Opened,
    string ToolTarget,
    string? VolumeLetter,
    bool UsedFallback,
    string Message,
    string? FollowUpInstructions = null);

public interface INativeWindowsToolLauncher
{
    NativeWindowsToolOpenResult OpenTool(string toolTarget, string? volumeLetter = null);
}

/// <summary>
/// Outgoing typed response or push event sent from the WPF host back to the WebView2 frontend.
/// </summary>
public sealed record HostBridgeResponse(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("payload")] object? Payload = null,
    [property: JsonPropertyName("error")] string? Error = null,
    [property: JsonPropertyName("requestId")] string? RequestId = null);
