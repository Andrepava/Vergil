using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vergil.Core.Contracts;
using Vergil.Core.Diagnostics;
using Vergil.Core.Maintenance;
using Vergil.Core.Messaging;
using Vergil.Core.Notifications;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Core.Settings;
using Vergil.Core.Telemetry;

namespace Vergil.Desktop.Services;

/// <summary>
/// Enforces origin validation, URI allowlisting, payload size limits, request rate limiting,
/// and strict typed message dispatch between the local WebView2 frontend and the WPF desktop host.
/// </summary>
public sealed class WebViewHostSecurity
{
    public const string VirtualHostName = "app.vergil.local";
    public const string AllowedOriginPrefix = "https://app.vergil.local/";
    public const string EntryPointUrl = "https://app.vergil.local/index.html";

    public const int MaxIncomingMessageBytes = 4096;
    public const int MaxRequestsPerWindow = 40;
    public static readonly TimeSpan RateLimitWindow = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions DeserializerOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        MaxDepth = 8
    };

    private readonly IApplicationMetadataProvider _metadataProvider;
    private readonly IHardwareMonitoringService? _monitoringService;
    private readonly IMonitoringModeController? _modeController;
    private readonly IDefenderStatusProvider? _defenderProvider;
    private readonly IPersistenceStore? _persistenceStore;
    private readonly IDiagnosticsService? _diagnosticsService;
    private readonly IMaintenanceService? _maintenanceService;
    private readonly ISecurityUpdateService? _securityUpdateService;
    private readonly IAppSettingsStore? _settingsStore;
    private readonly IWindowsStartupRegistrar? _startupRegistrar;
    private readonly INotificationService? _notificationService;
    private readonly INativeWindowsToolLauncher? _nativeToolLauncher;
    private readonly Action<AppSettings>? _onSettingsApplied;
    private readonly Action<MonitoringMode>? _onMonitoringModeChanged;
    private readonly Func<string, string, string?>? _selectExportDestination;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _rateSync = new();
    private readonly Queue<DateTimeOffset> _requestTimestamps = new();

    public WebViewHostSecurity(
        IApplicationMetadataProvider metadataProvider,
        IHardwareMonitoringService? monitoringService = null,
        IMonitoringModeController? modeController = null,
        IDefenderStatusProvider? defenderProvider = null,
        Func<DateTimeOffset>? clock = null,
        IPersistenceStore? persistenceStore = null,
        Func<string, string, string?>? selectExportDestination = null,
        IDiagnosticsService? diagnosticsService = null,
        IMaintenanceService? maintenanceService = null,
        ISecurityUpdateService? securityUpdateService = null,
        IAppSettingsStore? settingsStore = null,
        IWindowsStartupRegistrar? startupRegistrar = null,
        INotificationService? notificationService = null,
        Action<AppSettings>? onSettingsApplied = null,
        Action<MonitoringMode>? onMonitoringModeChanged = null,
        INativeWindowsToolLauncher? nativeToolLauncher = null)
    {
        _metadataProvider = metadataProvider;
        _monitoringService = monitoringService;
        _modeController = modeController;
        _defenderProvider = defenderProvider;
        _persistenceStore = persistenceStore;
        _diagnosticsService = diagnosticsService;
        _maintenanceService = maintenanceService;
        _securityUpdateService = securityUpdateService;
        _settingsStore = settingsStore;
        _startupRegistrar = startupRegistrar;
        _notificationService = notificationService;
        _nativeToolLauncher = nativeToolLauncher;
        _onSettingsApplied = onSettingsApplied;
        _onMonitoringModeChanged = onMonitoringModeChanged;
        _selectExportDestination = selectExportDestination;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public static bool IsAllowedNavigationUri(string? uriString)
    {
        if (string.IsNullOrWhiteSpace(uriString))
        {
            return false;
        }

        if (!Uri.TryCreate(uriString, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && uri.Host.Equals(VirtualHostName, StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort;
    }

    public static bool IsAllowedMessageOrigin(string? sourceUri) =>
        !string.IsNullOrWhiteSpace(sourceUri)
        && sourceUri.StartsWith(AllowedOriginPrefix, StringComparison.OrdinalIgnoreCase);

    public string SerializeTelemetryPushEvent(TelemetrySnapshotEnvelope snapshot) =>
        SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.TelemetrySnapshotEvent,
            Ok: true,
            Payload: snapshot));

    public string SerializeNotificationsPushEvent(NotificationCenterSnapshot snapshot) =>
        SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.NotificationsUpdatedEvent,
            Ok: true,
            Payload: snapshot));

    public string SerializeOpenNotificationsEvent() =>
        SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.OpenNotificationsUiEvent,
            Ok: true,
            Payload: new { open = true }));

    public string HandleWebMessage(string? sourceUri, string rawJson)
    {
        if (!IsAllowedMessageOrigin(sourceUri))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: "unknown",
                Ok: false,
                Error: "Message rejected: untrusted origin."));
        }

        if (string.IsNullOrWhiteSpace(rawJson) || Encoding.UTF8.GetByteCount(rawJson) > MaxIncomingMessageBytes)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: "unknown",
                Ok: false,
                Error: "Message rejected: payload empty or exceeds maximum allowed size."));
        }

        if (!TryConsumeRateLimitToken())
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: "unknown",
                Ok: false,
                Error: "Message rejected: request frequency limit exceeded."));
        }

        HostBridgeRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<HostBridgeRequest>(rawJson, DeserializerOptions);
        }
        catch (JsonException)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: "unknown",
                Ok: false,
                Error: "Message rejected: invalid JSON payload."));
        }

        if (request is null
            || string.IsNullOrWhiteSpace(request.Action)
            || !HostBridgeActions.AllowedRequests.Contains(request.Action))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: request?.Action ?? "unknown",
                Ok: false,
                Error: "Action rejected: unsupported or unauthorized host action.",
                RequestId: SanitizeRequestId(request?.RequestId)));
        }

        string? requestId = SanitizeRequestId(request.RequestId);

        return request.Action switch
        {
            HostBridgeActions.GetMetadata => SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetMetadata,
                Ok: true,
                Payload: _metadataProvider.GetApplicationMetadata(),
                RequestId: requestId)),

            HostBridgeActions.NavigationChanged => HandleNavigationChanged(request.Section, requestId),

            HostBridgeActions.GetTelemetrySnapshot => HandleGetTelemetrySnapshot(requestId),

            HostBridgeActions.GetTelemetryHistory => HandleGetTelemetryHistory(request.Range, requestId),

            HostBridgeActions.GetProcesses => HandleGetProcesses(requestId),

            HostBridgeActions.GetMonitoringModeStatus => HandleGetMonitoringModeStatus(requestId),

            HostBridgeActions.SetMonitoringMode => HandleSetMonitoringMode(request.Mode, request.AllowActiveGpuPolling, requestId),

            HostBridgeActions.GetDefenderStatus => HandleGetDefenderStatus(requestId),

            HostBridgeActions.QueryActivityEvents => HandleQueryActivityEvents(request, requestId),

            HostBridgeActions.ExportActivityEvents => HandleExportActivityEvents(request, requestId),

            HostBridgeActions.GetStorageStatistics => HandleGetStorageStatistics(requestId),

            HostBridgeActions.ClearStorageData => HandleClearStorageData(request.Target, request.Confirmed, requestId),

            HostBridgeActions.GetDiagnosticsState => HandleGetDiagnosticsState(requestId),

            HostBridgeActions.StartDiagnosticsRun => HandleStartDiagnosticsRun(request.CheckIds, request.VolumeLetter, requestId),

            HostBridgeActions.CancelDiagnosticsRun => HandleCancelDiagnosticsRun(requestId),

            HostBridgeActions.ExportBatteryReport => HandleExportBatteryReport(requestId),

            HostBridgeActions.GetMaintenanceState => HandleGetMaintenanceState(requestId),

            HostBridgeActions.PreviewMaintenanceOperation => HandlePreviewMaintenanceOperation(request.OperationId, requestId),

            HostBridgeActions.ExecuteMaintenanceOperation => HandleExecuteMaintenanceOperation(request.OperationId, request.Confirmed, request.PreviewId, requestId),

            HostBridgeActions.GetSecurityUpdatesState => HandleGetSecurityUpdatesState(requestId),

            HostBridgeActions.RunDefenderAction => HandleRunDefenderAction(request.OperationId, request.Confirmed, requestId),

            HostBridgeActions.DiscoverWinGetUpdates => HandleDiscoverWinGetUpdates(requestId),

            HostBridgeActions.ExecuteWinGetUpdates => HandleExecuteWinGetUpdates(request.Packages, request.Confirmed, requestId),

            HostBridgeActions.GetSettings => HandleGetSettings(requestId),

            HostBridgeActions.UpdateSettings => HandleUpdateSettings(request.Settings, requestId),

            HostBridgeActions.GetNotifications => HandleGetNotifications(requestId),

            HostBridgeActions.MarkNotificationsRead => HandleMarkNotificationsRead(request.NotificationId, requestId),

            HostBridgeActions.DismissNotification => HandleDismissNotification(request.NotificationId, requestId),

            HostBridgeActions.ClearNotifications => HandleClearNotifications(requestId),

            HostBridgeActions.OpenNativeWindowsTool => HandleOpenNativeWindowsTool(request.ToolTarget, request.VolumeLetter, requestId),

            _ => SerializeResponse(new HostBridgeResponse(
                Action: request.Action,
                Ok: false,
                Error: "Action rejected.",
                RequestId: requestId))
        };
    }

    private string HandleNavigationChanged(string? section, string? requestId)
    {
        if (string.IsNullOrWhiteSpace(section) || !HostBridgeActions.AllowedSections.Contains(section))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.NavigationChanged,
                Ok: false,
                Error: "Navigation rejected: unrecognized section identifier.",
                RequestId: requestId));
        }

        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.NavigationChanged,
            Ok: true,
            Payload: new { section },
            RequestId: requestId));
    }

    private string HandleGetTelemetrySnapshot(string? requestId)
    {
        if (_monitoringService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetTelemetrySnapshot,
                Ok: false,
                Error: "Monitoring service is not initialized.",
                RequestId: requestId));
        }

        TelemetrySnapshotEnvelope? snapshot = _monitoringService.GetLatestSnapshot();
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.GetTelemetrySnapshot,
            Ok: true,
            Payload: snapshot,
            RequestId: requestId));
    }

    private string HandleGetTelemetryHistory(string? range, string? requestId)
    {
        if (_monitoringService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetTelemetryHistory,
                Ok: false,
                Error: "Monitoring service is not initialized.",
                RequestId: requestId));
        }

        string normalized = (range ?? string.Empty).Trim().ToLowerInvariant();
        if (!HostBridgeActions.AllowedHistoryRanges.Contains(normalized))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetTelemetryHistory,
                Ok: false,
                Error: "History request rejected: invalid range parameter.",
                RequestId: requestId));
        }

        TelemetryHistoryResponse history = _monitoringService.GetHistory(normalized);
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.GetTelemetryHistory,
            Ok: true,
            Payload: history,
            RequestId: requestId));
    }

    private string HandleGetProcesses(string? requestId)
    {
        if (_monitoringService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetProcesses,
                Ok: false,
                Error: "Monitoring service is not initialized.",
                RequestId: requestId));
        }

        ProcessTelemetry? processes = _monitoringService.GetLatestProcesses();
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.GetProcesses,
            Ok: true,
            Payload: processes,
            RequestId: requestId));
    }

    private string HandleGetMonitoringModeStatus(string? requestId)
    {
        if (_modeController is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetMonitoringModeStatus,
                Ok: false,
                Error: "Monitoring mode controller is not initialized.",
                RequestId: requestId));
        }

        MonitoringModeStatus status = _modeController.GetStatus();
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.GetMonitoringModeStatus,
            Ok: true,
            Payload: status,
            RequestId: requestId));
    }

    private string HandleSetMonitoringMode(string? modeText, bool? allowActiveGpuPolling, string? requestId)
    {
        if (_modeController is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.SetMonitoringMode,
                Ok: false,
                Error: "Monitoring mode controller is not initialized.",
                RequestId: requestId));
        }

        if (string.IsNullOrWhiteSpace(modeText)
            || !HostBridgeActions.AllowedMonitoringModes.Contains(modeText)
            || !Enum.TryParse<MonitoringMode>(modeText, ignoreCase: false, out MonitoringMode mode))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.SetMonitoringMode,
                Ok: false,
                Error: "Monitoring mode rejected: allowed values are 'Standard' or 'Advanced'.",
                RequestId: requestId));
        }

        MonitoringModeStatus updated = _modeController.SetMode(
            new MonitoringModeChangeRequest(mode, allowActiveGpuPolling ?? false));

        try { _onMonitoringModeChanged?.Invoke(updated.ActiveMode); } catch { }

        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.SetMonitoringMode,
            Ok: true,
            Payload: updated,
            RequestId: requestId));
    }

    private string HandleGetDefenderStatus(string? requestId)
    {
        if (_defenderProvider is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetDefenderStatus,
                Ok: false,
                Error: "Microsoft Defender status provider is not initialized.",
                RequestId: requestId));
        }

        DefenderStatus status = _securityUpdateService is not null
            ? _securityUpdateService.RefreshDefenderStatus()
            : _defenderProvider.GetDefenderStatus();
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.GetDefenderStatus,
            Ok: true,
            Payload: status,
            RequestId: requestId));
    }

    private string HandleQueryActivityEvents(HostBridgeRequest request, string? requestId)
    {
        if (_persistenceStore is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.QueryActivityEvents,
                Ok: false,
                Error: "Local SQLite persistence is not initialized.",
                RequestId: requestId));
        }

        if (!TryBuildValidatedActivityQuery(request, out ActivityLogQuery? query, out string? error))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.QueryActivityEvents,
                Ok: false,
                Error: error,
                RequestId: requestId));
        }

        ActivityLogPageResult page = _persistenceStore.QueryActivityEvents(query!);
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.QueryActivityEvents,
            Ok: true,
            Payload: page,
            RequestId: requestId));
    }

    private string HandleExportActivityEvents(HostBridgeRequest request, string? requestId)
    {
        if (_persistenceStore is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportActivityEvents,
                Ok: false,
                Error: "Local SQLite persistence is not initialized.",
                RequestId: requestId));
        }

        string format = (request.Format ?? string.Empty).Trim().ToLowerInvariant();
        if (!HostBridgeActions.AllowedExportFormats.Contains(format))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportActivityEvents,
                Ok: false,
                Error: "Export rejected: supported formats are csv, txt, and html.",
                RequestId: requestId));
        }

        if (!TryBuildValidatedActivityQuery(request, out ActivityLogQuery? query, out string? error))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportActivityEvents,
                Ok: false,
                Error: error,
                RequestId: requestId));
        }

        if (_selectExportDestination is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportActivityEvents,
                Ok: false,
                Error: "Export destination dialog is unavailable in this host.",
                RequestId: requestId));
        }

        DateTimeOffset now = _clock();
        string defaultFileName = $"vergil-activity-log-{now:yyyyMMdd-HHmmss}.{format}";
        string? destinationPath = _selectExportDestination(format, defaultFileName);

        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportActivityEvents,
                Ok: true,
                Payload: new ActivityExportResult(false, true, format, null, 0, "Export canceled by user."),
                RequestId: requestId));
        }

        try
        {
            IReadOnlyList<ActivityEventRecord> events = _persistenceStore.QueryActivityEventsForExport(query!);
            string content = format switch
            {
                "csv" => ActivityLogExporter.FormatCsv(events),
                "txt" => ActivityLogExporter.FormatTxt(events, now),
                "html" => ActivityLogExporter.FormatHtml(events, now),
                _ => throw new InvalidOperationException("Unsupported export format.")
            };

            File.WriteAllText(destinationPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            _persistenceStore.RecordEvent(new ActivityEventCreateRequest(
                ActivityCategory.System,
                ActivitySeverity.Info,
                "activity:exported",
                $"Activity Log exported ({format.ToUpperInvariant()})",
                $"Exported {events.Count} activity event{(events.Count == 1 ? string.Empty : "s")} to user-selected {format.ToUpperInvariant()} file.",
                ActivityResult.Success,
                Path.GetFileName(destinationPath)));

            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportActivityEvents,
                Ok: true,
                Payload: new ActivityExportResult(
                    Exported: true,
                    Canceled: false,
                    Format: format,
                    FilePath: destinationPath,
                    ExportedCount: events.Count,
                    Message: $"Exported {events.Count} event{(events.Count == 1 ? string.Empty : "s")} to {Path.GetFileName(destinationPath)}."),
                RequestId: requestId));
        }
        catch (Exception ex)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportActivityEvents,
                Ok: false,
                Error: $"Failed to write export file: {ex.Message}",
                RequestId: requestId));
        }
    }

    private string HandleGetStorageStatistics(string? requestId)
    {
        if (_persistenceStore is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetStorageStatistics,
                Ok: false,
                Error: "Local SQLite persistence is not initialized.",
                RequestId: requestId));
        }

        StorageStatistics stats = _persistenceStore.GetStorageStatistics();
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.GetStorageStatistics,
            Ok: true,
            Payload: stats,
            RequestId: requestId));
    }

    private string HandleClearStorageData(string? targetText, bool? confirmed, string? requestId)
    {
        if (_persistenceStore is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ClearStorageData,
                Ok: false,
                Error: "Local SQLite persistence is not initialized.",
                RequestId: requestId));
        }

        string target = (targetText ?? string.Empty).Trim().ToLowerInvariant();
        if (!HostBridgeActions.AllowedClearTargets.Contains(target))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ClearStorageData,
                Ok: false,
                Error: "Clear rejected: allowed targets are 'telemetry' or 'activity'.",
                RequestId: requestId));
        }

        if (confirmed != true)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ClearStorageData,
                Ok: false,
                Error: "Clear rejected: explicit user confirmation is required.",
                RequestId: requestId));
        }

        ClearDataResult result = target switch
        {
            "telemetry" => ClearTelemetryBoth(),
            "activity" => _persistenceStore.ClearActivityLog(),
            _ => new ClearDataResult(target, false, 0, "Unsupported target.")
        };

        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.ClearStorageData,
            Ok: result.Cleared,
            Payload: result,
            Error: result.Cleared ? null : result.Message,
            RequestId: requestId));
    }

    private ClearDataResult ClearTelemetryBoth()
    {
        ClearDataResult result = _persistenceStore!.ClearTelemetryHistory();
        if (result.Cleared)
        {
            _monitoringService?.ClearSessionHistory();
        }
        return result;
    }

    private string HandleGetDiagnosticsState(string? requestId)
    {
        if (_diagnosticsService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetDiagnosticsState,
                Ok: false,
                Error: "Diagnostics service is not initialized.",
                RequestId: requestId));
        }

        DiagnosticsStateSnapshot state = _diagnosticsService.GetStateSnapshot();
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.GetDiagnosticsState,
            Ok: true,
            Payload: state,
            RequestId: requestId));
    }

    private string HandleStartDiagnosticsRun(IReadOnlyList<string>? checkIds, string? volumeLetter, string? requestId)
    {
        if (_diagnosticsService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.StartDiagnosticsRun,
                Ok: false,
                Error: "Diagnostics service is not initialized.",
                RequestId: requestId));
        }

        if (checkIds is null || checkIds.Count == 0 || checkIds.Count > DiagnosticCheckIds.AllAllowed.Count)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.StartDiagnosticsRun,
                Ok: false,
                Error: "Diagnostic run rejected: select between 1 and 14 allowlisted diagnostic checks.",
                RequestId: requestId));
        }

        foreach (string id in checkIds)
        {
            if (string.IsNullOrWhiteSpace(id) || !DiagnosticCheckIds.AllAllowed.Contains(id))
            {
                return SerializeResponse(new HostBridgeResponse(
                    Action: HostBridgeActions.StartDiagnosticsRun,
                    Ok: false,
                    Error: $"Diagnostic run rejected: check '{id}' is not in the read-only allowlist.",
                    RequestId: requestId));
            }
        }

        string? validatedVolume = null;
        if (!string.IsNullOrWhiteSpace(volumeLetter))
        {
            if (!DiagnosticCatalog.TryNormalizeVolumeLetter(volumeLetter, out string normalized))
            {
                return SerializeResponse(new HostBridgeResponse(
                    Action: HostBridgeActions.StartDiagnosticsRun,
                    Ok: false,
                    Error: "Diagnostic run rejected: volumeLetter must be a single Windows drive letter (for example C:).",
                    RequestId: requestId));
            }
            validatedVolume = normalized;
        }

        DiagnosticRunStartResponse startResp = _diagnosticsService.StartChecks(
            new DiagnosticRunStartRequest(checkIds, validatedVolume));

        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.StartDiagnosticsRun,
            Ok: startResp.Started,
            Payload: startResp,
            Error: startResp.Started ? null : startResp.Message,
            RequestId: requestId));
    }

    private string HandleCancelDiagnosticsRun(string? requestId)
    {
        if (_diagnosticsService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.CancelDiagnosticsRun,
                Ok: false,
                Error: "Diagnostics service is not initialized.",
                RequestId: requestId));
        }

        DiagnosticCancelResponse resp = _diagnosticsService.CancelActiveRun();
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.CancelDiagnosticsRun,
            Ok: true,
            Payload: resp,
            RequestId: requestId));
    }

    private string HandleExportBatteryReport(string? requestId)
    {
        if (_diagnosticsService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportBatteryReport,
                Ok: false,
                Error: "Diagnostics service is not initialized.",
                RequestId: requestId));
        }

        string? sourceReportPath = _diagnosticsService.GetLatestBatteryReportPath();
        if (string.IsNullOrWhiteSpace(sourceReportPath) || !File.Exists(sourceReportPath))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportBatteryReport,
                Ok: false,
                Error: "No generated Windows Battery Report is available yet. Run the Battery Report diagnostic first.",
                RequestId: requestId));
        }

        if (_selectExportDestination is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportBatteryReport,
                Ok: false,
                Error: "Export destination dialog is unavailable in this host.",
                RequestId: requestId));
        }

        DateTimeOffset now = _clock();
        string defaultFileName = $"vergil-battery-report-{now:yyyyMMdd-HHmmss}.html";
        string? destinationPath = _selectExportDestination("html", defaultFileName);

        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportBatteryReport,
                Ok: true,
                Payload: new BatteryReportExportResult(false, true, null, "Battery report export canceled by user."),
                RequestId: requestId));
        }

        try
        {
            File.Copy(sourceReportPath, destinationPath, overwrite: true);
            _persistenceStore?.RecordEvent(new ActivityEventCreateRequest(
                ActivityCategory.Diagnostics,
                ActivitySeverity.Info,
                "diagnostics:batteryReportExported",
                "Windows Battery Report exported",
                $"Exported generated Windows HTML battery report to user-selected path '{Path.GetFileName(destinationPath)}'.",
                ActivityResult.Success));

            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportBatteryReport,
                Ok: true,
                Payload: new BatteryReportExportResult(
                    Exported: true,
                    Canceled: false,
                    FilePath: destinationPath,
                    Message: $"Battery report exported to {Path.GetFileName(destinationPath)}."),
                RequestId: requestId));
        }
        catch (Exception ex)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportBatteryReport,
                Ok: false,
                Error: $"Failed to export battery report: {ex.Message}",
                RequestId: requestId));
        }
    }

    private string HandleGetMaintenanceState(string? requestId)
    {
        if (_maintenanceService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetMaintenanceState,
                Ok: false,
                Error: "Maintenance service is not initialized.",
                RequestId: requestId));
        }

        MaintenanceStateSnapshot state = _maintenanceService.GetStateSnapshot();
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.GetMaintenanceState,
            Ok: true,
            Payload: state,
            RequestId: requestId));
    }

    private string HandlePreviewMaintenanceOperation(string? operationId, string? requestId)
    {
        if (_maintenanceService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.PreviewMaintenanceOperation,
                Ok: false,
                Error: "Maintenance service is not initialized.",
                RequestId: requestId));
        }

        if (string.IsNullOrWhiteSpace(operationId) || !MaintenanceOperationIds.PreviewableOperations.Contains(operationId))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.PreviewMaintenanceOperation,
                Ok: false,
                Error: "Preview rejected: unsupported maintenance preview operation.",
                RequestId: requestId));
        }

        MaintenancePreviewResponse resp = _maintenanceService.GeneratePreview(operationId);
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.PreviewMaintenanceOperation,
            Ok: resp.Ok,
            Payload: resp,
            Error: resp.Ok ? null : resp.Message,
            RequestId: requestId));
    }

    private string HandleExecuteMaintenanceOperation(string? operationId, bool? confirmed, string? previewId, string? requestId)
    {
        if (_maintenanceService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExecuteMaintenanceOperation,
                Ok: false,
                Error: "Maintenance service is not initialized.",
                RequestId: requestId));
        }

        if (string.IsNullOrWhiteSpace(operationId) || !MaintenanceOperationIds.AllAllowed.Contains(operationId))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExecuteMaintenanceOperation,
                Ok: false,
                Error: "Maintenance rejected: operation is not in the VERGIL allowlist.",
                RequestId: requestId));
        }

        if (confirmed != true)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExecuteMaintenanceOperation,
                Ok: false,
                Error: "Maintenance rejected: explicit user confirmation is required.",
                RequestId: requestId));
        }

        if (!string.IsNullOrEmpty(previewId) && previewId.Length > 64)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExecuteMaintenanceOperation,
                Ok: false,
                Error: "Maintenance rejected: invalid previewId.",
                RequestId: requestId));
        }

        MaintenanceExecuteResponse resp = _maintenanceService.ExecuteOperation(
            new MaintenanceExecuteRequest(operationId, Confirmed: true, PreviewId: previewId));

        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.ExecuteMaintenanceOperation,
            Ok: resp.Started,
            Payload: resp,
            Error: resp.Started ? null : resp.Message,
            RequestId: requestId));
    }

    private string HandleGetSecurityUpdatesState(string? requestId)
    {
        if (_securityUpdateService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetSecurityUpdatesState,
                Ok: false,
                Error: "Security & Updates service is not initialized.",
                RequestId: requestId));
        }

        SecurityAndUpdatesStateSnapshot state = _securityUpdateService.GetStateSnapshot();
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.GetSecurityUpdatesState,
            Ok: true,
            Payload: state,
            RequestId: requestId));
    }

    private string HandleRunDefenderAction(string? operationId, bool? confirmed, string? requestId)
    {
        if (_securityUpdateService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.RunDefenderAction,
                Ok: false,
                Error: "Security & Updates service is not initialized.",
                RequestId: requestId));
        }

        if (string.IsNullOrWhiteSpace(operationId) || !SecurityActionIds.AllDefenderActions.Contains(operationId))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.RunDefenderAction,
                Ok: false,
                Error: "Defender action rejected: operation is not in the VERGIL allowlist.",
                RequestId: requestId));
        }

        if (confirmed != true)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.RunDefenderAction,
                Ok: false,
                Error: "Defender action rejected: explicit user confirmation is required.",
                RequestId: requestId));
        }

        SecurityActionStartResponse resp = _securityUpdateService.StartDefenderAction(operationId, confirmed: true);
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.RunDefenderAction,
            Ok: resp.Started,
            Payload: resp,
            Error: resp.Started ? null : resp.Message,
            RequestId: requestId));
    }

    private string HandleDiscoverWinGetUpdates(string? requestId)
    {
        if (_securityUpdateService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.DiscoverWinGetUpdates,
                Ok: false,
                Error: "Security & Updates service is not initialized.",
                RequestId: requestId));
        }

        WinGetDiscoveryResult result = _securityUpdateService.DiscoverWinGetUpdates();
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.DiscoverWinGetUpdates,
            Ok: true,
            Payload: result,
            RequestId: requestId));
    }

    private string HandleExecuteWinGetUpdates(
        IReadOnlyList<WinGetSelectedPackageRequest>? packages,
        bool? confirmed,
        string? requestId)
    {
        if (_securityUpdateService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExecuteWinGetUpdates,
                Ok: false,
                Error: "Security & Updates service is not initialized.",
                RequestId: requestId));
        }

        if (confirmed != true)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExecuteWinGetUpdates,
                Ok: false,
                Error: "WinGet update rejected: explicit user confirmation is required.",
                RequestId: requestId));
        }

        if (packages is null || packages.Count == 0 || packages.Count > SecurityUpdateValidator.MaxPackagesPerBatch)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExecuteWinGetUpdates,
                Ok: false,
                Error: $"WinGet update rejected: select between 1 and {SecurityUpdateValidator.MaxPackagesPerBatch} packages.",
                RequestId: requestId));
        }

        foreach (WinGetSelectedPackageRequest pkg in packages)
        {
            string? err = SecurityUpdateValidator.ValidateSelectedPackage(pkg);
            if (err is not null)
            {
                return SerializeResponse(new HostBridgeResponse(
                    Action: HostBridgeActions.ExecuteWinGetUpdates,
                    Ok: false,
                    Error: $"WinGet update rejected: {err}",
                    RequestId: requestId));
            }
        }

        SecurityActionStartResponse resp = _securityUpdateService.StartWinGetUpdates(packages, confirmed: true);
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.ExecuteWinGetUpdates,
            Ok: resp.Started,
            Payload: resp,
            Error: resp.Started ? null : resp.Message,
            RequestId: requestId));
    }

    private string HandleGetSettings(string? requestId)
    {
        if (_settingsStore is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetSettings,
                Ok: false,
                Error: "Local settings store is not initialized.",
                RequestId: requestId));
        }

        AppSettings current = _settingsStore.GetCurrent();
        StartupRegistrationStatus startupStatus = _startupRegistrar?.GetStatus()
            ?? new StartupRegistrationStatus(false, false, string.Empty, "Startup registrar is not available.");

        // Ensure UI reflects actual HKCU registration if it was cleared externally.
        if (current.StartWithWindows && !startupStatus.IsRegistered && !startupStatus.IsCurrentPathEligible)
        {
            current = _settingsStore.Save(current with { StartWithWindows = false });
        }

        var payload = new SettingsStatePayload(
            Settings: current,
            StartupStatus: startupStatus,
            RecoveredFromCorruption: _settingsStore.RecoveredFromCorruption,
            WarningMessage: _settingsStore.RecoveryWarning);

        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.GetSettings,
            Ok: true,
            Payload: payload,
            RequestId: requestId));
    }

    private string HandleUpdateSettings(AppSettingsUpdateRequest? update, string? requestId)
    {
        if (_settingsStore is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.UpdateSettings,
                Ok: false,
                Error: "Local settings store is not initialized.",
                RequestId: requestId));
        }

        if (update is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.UpdateSettings,
                Ok: false,
                Error: "Settings update rejected: settings payload is required.",
                RequestId: requestId));
        }

        if (update.Language is not null && !SupportedLanguages.All.Contains(update.Language.Trim()))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.UpdateSettings,
                Ok: false,
                Error: "Settings update rejected: supported languages are 'en' and 'it'.",
                RequestId: requestId));
        }

        if (update.UnitSystem is not null
            && !string.Equals(update.UnitSystem.Trim(), SupportedUnitSystems.Binary, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(update.UnitSystem.Trim(), SupportedUnitSystems.Decimal, StringComparison.OrdinalIgnoreCase))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.UpdateSettings,
                Ok: false,
                Error: "Settings update rejected: supported unit systems are 'binary' and 'decimal'.",
                RequestId: requestId));
        }

        if (update.MonitoringIntervalSeconds.HasValue
            && !AppSettingsValidator.IsAllowedMonitoringInterval(update.MonitoringIntervalSeconds.Value))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.UpdateSettings,
                Ok: false,
                Error: "Settings update rejected: monitoring interval must be 2, 5, or 10 seconds.",
                RequestId: requestId));
        }

        AppSettings previous = _settingsStore.GetCurrent();
        AppSettings merged = AppSettingsValidator.Merge(previous, update);
        string? startupError = null;
        StartupRegistrationStatus startupStatus = _startupRegistrar?.GetStatus()
            ?? new StartupRegistrationStatus(false, false, string.Empty, "Startup registrar is not available.");

        bool startupToggled = merged.StartWithWindows != previous.StartWithWindows
            || (merged.StartWithWindows && merged.StartMinimized != previous.StartMinimized);

        if (startupToggled)
        {
            if (_startupRegistrar is null)
            {
                merged = merged with { StartWithWindows = false };
                startupError = "Windows startup registration is unavailable in this host.";
            }
            else
            {
                StartupRegistrationUpdateResult regResult = _startupRegistrar.Apply(merged.StartWithWindows, merged.StartMinimized);
                startupStatus = regResult.Status;
                if (!regResult.Succeeded)
                {
                    merged = merged with { StartWithWindows = startupStatus.IsRegistered };
                    startupError = regResult.ErrorMessage ?? "Windows startup registration could not be updated.";
                }
            }
        }

        AppSettings saved;
        try
        {
            saved = _settingsStore.Save(merged);
        }
        catch (Exception ex)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.UpdateSettings,
                Ok: false,
                Error: $"Failed to save local settings: {ex.Message}",
                RequestId: requestId));
        }

        _ = _monitoringService?.SetSamplingIntervalSeconds(saved.MonitoringIntervalSeconds);
        _notificationService?.ApplySettings(saved.EffectiveNotifications);
        try { _onSettingsApplied?.Invoke(saved); } catch { }

        var payload = new SettingsStatePayload(
            Settings: saved,
            StartupStatus: startupStatus,
            RecoveredFromCorruption: false,
            WarningMessage: startupError);

        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.UpdateSettings,
            Ok: startupError is null,
            Payload: payload,
            Error: startupError,
            RequestId: requestId));
    }

    private string HandleGetNotifications(string? requestId)
    {
        if (_notificationService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetNotifications,
                Ok: false,
                Error: "Notification service is not initialized.",
                RequestId: requestId));
        }

        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.GetNotifications,
            Ok: true,
            Payload: _notificationService.GetSnapshot(),
            RequestId: requestId));
    }

    private string HandleMarkNotificationsRead(long? notificationId, string? requestId)
    {
        if (_notificationService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.MarkNotificationsRead,
                Ok: false,
                Error: "Notification service is not initialized.",
                RequestId: requestId));
        }

        NotificationCenterSnapshot snapshot = _notificationService.MarkRead(notificationId);
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.MarkNotificationsRead,
            Ok: true,
            Payload: snapshot,
            RequestId: requestId));
    }

    private string HandleDismissNotification(long? notificationId, string? requestId)
    {
        if (_notificationService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.DismissNotification,
                Ok: false,
                Error: "Notification service is not initialized.",
                RequestId: requestId));
        }

        if (!notificationId.HasValue || notificationId.Value <= 0)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.DismissNotification,
                Ok: false,
                Error: "Dismiss rejected: valid notificationId is required.",
                RequestId: requestId));
        }

        NotificationCenterSnapshot snapshot = _notificationService.Dismiss(notificationId.Value);
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.DismissNotification,
            Ok: true,
            Payload: snapshot,
            RequestId: requestId));
    }

    private string HandleClearNotifications(string? requestId)
    {
        if (_notificationService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ClearNotifications,
                Ok: false,
                Error: "Notification service is not initialized.",
                RequestId: requestId));
        }

        NotificationCenterSnapshot snapshot = _notificationService.ClearAll();
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.ClearNotifications,
            Ok: true,
            Payload: snapshot,
            RequestId: requestId));
    }

    private string HandleOpenNativeWindowsTool(string? toolTarget, string? volumeLetter, string? requestId)
    {
        if (_nativeToolLauncher is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.OpenNativeWindowsTool,
                Ok: false,
                Error: "Native Windows tool launcher is not initialized.",
                RequestId: requestId));
        }

        if (string.IsNullOrWhiteSpace(toolTarget) || !HostBridgeActions.AllowedNativeWindowsTools.Contains(toolTarget))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.OpenNativeWindowsTool,
                Ok: false,
                Error: "Native Windows tool request rejected: unrecognized or disallowed target.",
                RequestId: requestId));
        }

        if (toolTarget == NativeWindowsToolTargets.VolumeProperties
            && !DiagnosticCatalog.TryNormalizeVolumeLetter(volumeLetter, out _))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.OpenNativeWindowsTool,
                Ok: false,
                Error: "Native Windows tool request rejected: a valid local volume letter (e.g. 'C:') is required.",
                RequestId: requestId));
        }

        NativeWindowsToolOpenResult result = _nativeToolLauncher.OpenTool(toolTarget, volumeLetter);
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.OpenNativeWindowsTool,
            Ok: result.Opened,
            Payload: result,
            Error: result.Opened ? null : result.Message,
            RequestId: requestId));
    }

    private static bool TryBuildValidatedActivityQuery(
        HostBridgeRequest request,
        out ActivityLogQuery? query,
        out string? error)
    {
        query = null;
        error = null;

        string category = string.IsNullOrWhiteSpace(request.Category) ? "all" : request.Category.Trim().ToLowerInvariant();
        if (!HostBridgeActions.AllowedActivityCategories.Contains(category))
        {
            error = "Activity query rejected: invalid category filter.";
            return false;
        }

        string severity = string.IsNullOrWhiteSpace(request.Severity) ? "all" : request.Severity.Trim().ToLowerInvariant();
        if (!HostBridgeActions.AllowedActivitySeverities.Contains(severity))
        {
            error = "Activity query rejected: invalid severity filter.";
            return false;
        }

        string range = string.IsNullOrWhiteSpace(request.Range) ? "24h" : request.Range.Trim().ToLowerInvariant();
        if (!HostBridgeActions.AllowedActivityRanges.Contains(range))
        {
            error = "Activity query rejected: invalid time range.";
            return false;
        }

        string? keyword = request.Keyword?.Trim();
        if (keyword is not null && keyword.Length > 120)
        {
            error = "Activity query rejected: keyword exceeds maximum length (120 characters).";
            return false;
        }

        int page = Math.Max(1, request.Page ?? 1);
        int pageSize = Math.Clamp(request.PageSize ?? 25, 1, 100);

        query = new ActivityLogQuery(keyword, category, severity, range, page, pageSize);
        return true;
    }

    private bool TryConsumeRateLimitToken()
    {
        DateTimeOffset now = _clock();
        DateTimeOffset cutoff = now - RateLimitWindow;

        lock (_rateSync)
        {
            while (_requestTimestamps.Count > 0 && _requestTimestamps.Peek() < cutoff)
            {
                _requestTimestamps.Dequeue();
            }

            if (_requestTimestamps.Count >= MaxRequestsPerWindow)
            {
                return false;
            }

            _requestTimestamps.Enqueue(now);
            return true;
        }
    }

    private static string? SanitizeRequestId(string? requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 64)
        {
            return null;
        }

        return requestId;
    }

    private static string SerializeResponse(HostBridgeResponse response) =>
        JsonSerializer.Serialize(response, SerializerOptions);
}
