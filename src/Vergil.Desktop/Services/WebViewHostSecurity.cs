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
using Vergil.Infrastructure.Maintenance;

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
    // Each volume/file-index ID uses 25 ASCII characters plus quotes and a separator.
    private const int BytesPerCleanupSelection = 28;
    private const int MaxCleanupMessageBytes = MaxIncomingMessageBytes
        + SafeTempCleanupEngine.MaxReviewableCandidatesPerRun * BytesPerCleanupSelection;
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
    private readonly IUiThreadDispatcher? _uiDispatcher;
    private readonly int _exportMaxRows;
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
        INativeWindowsToolLauncher? nativeToolLauncher = null,
        IUiThreadDispatcher? uiDispatcher = null,
        int exportMaxRows = 10000)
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
        _uiDispatcher = uiDispatcher;
        _exportMaxRows = Math.Clamp(exportMaxRows, 1, 50_000);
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

    public static string BuildBusyErrorResponse(string action, string? requestId, string error) =>
        SerializeResponse(new HostBridgeResponse(
            Action: string.IsNullOrWhiteSpace(action) ? "unknown" : action,
            Ok: false,
            Error: error,
            RequestId: SanitizeRequestId(requestId)));

    /// <summary>
    /// Phase 1 (V-24): Validates origin, payload size, rate limit, JSON syntax, and typed action
    /// allowlist ONCE before any background scheduling occurs. Invalid requests never reach handlers.
    /// </summary>
    public ValidatedWebMessage ValidateAndParseWebMessage(string? sourceUri, string rawJson)
    {
        if (!IsAllowedMessageOrigin(sourceUri))
        {
            return new ValidatedWebMessage(
                IsValid: false,
                ActionKind: default,
                Request: null,
                RequestId: null,
                ImmediateErrorResponseJson: SerializeResponse(new HostBridgeResponse(
                    Action: "unknown",
                    Ok: false,
                    Error: "Message rejected: untrusted origin.")));
        }

        int bytes = rawJson is null || rawJson.Length > MaxCleanupMessageBytes ? int.MaxValue : Encoding.UTF8.GetByteCount(rawJson);
        if (bytes > MaxCleanupMessageBytes || string.IsNullOrWhiteSpace(rawJson))
        {
            return new ValidatedWebMessage(
                IsValid: false,
                ActionKind: default,
                Request: null,
                RequestId: null,
                ImmediateErrorResponseJson: SerializeResponse(new HostBridgeResponse(
                    Action: "unknown",
                    Ok: false,
                    Error: "Message rejected: payload empty or exceeds maximum allowed size.")));
        }

        if (!TryConsumeRateLimitToken())
        {
            return new ValidatedWebMessage(
                IsValid: false,
                ActionKind: default,
                Request: null,
                RequestId: null,
                ImmediateErrorResponseJson: SerializeResponse(new HostBridgeResponse(
                    Action: "unknown",
                    Ok: false,
                    Error: "Message rejected: request frequency limit exceeded.")));
        }

        HostBridgeRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<HostBridgeRequest>(rawJson, DeserializerOptions);
        }
        catch (JsonException)
        {
            return new ValidatedWebMessage(
                IsValid: false,
                ActionKind: default,
                Request: null,
                RequestId: null,
                ImmediateErrorResponseJson: SerializeResponse(new HostBridgeResponse(
                    Action: "unknown",
                    Ok: false,
                    Error: "Message rejected: invalid JSON payload.")));
        }

        if (request is null
            || string.IsNullOrWhiteSpace(request.Action)
            || !HostBridgeActions.TryParseAction(request.Action, out HostBridgeActionKind actionKind))
        {
            return new ValidatedWebMessage(
                IsValid: false,
                ActionKind: default,
                Request: null,
                RequestId: SanitizeRequestId(request?.RequestId),
                ImmediateErrorResponseJson: SerializeResponse(new HostBridgeResponse(
                    Action: request?.Action ?? "unknown",
                    Ok: false,
                    Error: "Action rejected: unsupported or unauthorized host action.",
                    RequestId: SanitizeRequestId(request?.RequestId))));
        }

        if (bytes > MaxIncomingMessageBytes &&
            (actionKind != HostBridgeActionKind.ExecuteMaintenanceOperation ||
             request.OperationId != MaintenanceOperationIds.TempFilesCleanup ||
             request.SelectedCandidateIds is not { Count: > 0 and <= SafeTempCleanupEngine.MaxReviewableCandidatesPerRun } ids ||
             bytes > MaxIncomingMessageBytes + ids.Count * BytesPerCleanupSelection ||
             !ids.All(SafeTempCleanupEngine.IsValidCandidateId)))
        {
            return new(false, default, null, null, BuildBusyErrorResponse(request.Action, request.RequestId,
                "Message rejected: payload exceeds the allowed size for this action."));
        }

        string? requestId = SanitizeRequestId(request.RequestId);
        return new ValidatedWebMessage(
            IsValid: true,
            ActionKind: actionKind,
            Request: request,
            RequestId: requestId);
    }

    public string HandleWebMessage(string? sourceUri, string rawJson)
    {
        ValidatedWebMessage validated = ValidateAndParseWebMessage(sourceUri, rawJson);
        if (!validated.IsValid || validated.Request is null)
        {
            return validated.ImmediateErrorResponseJson ?? SerializeResponse(new HostBridgeResponse(
                Action: "unknown",
                Ok: false,
                Error: "Message rejected."));
        }

        return ExecuteValidatedRequest(validated, CancellationToken.None);
    }

    /// <summary>
    /// Phase 2 (V-24): Dispatches a previously validated request strictly by typed HostBridgeActionKind.
    /// </summary>
    public string ExecuteValidatedRequest(ValidatedWebMessage validated, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(validated);
        if (!validated.IsValid || validated.Request is null)
        {
            return validated.ImmediateErrorResponseJson ?? SerializeResponse(new HostBridgeResponse(
                Action: "unknown",
                Ok: false,
                Error: "Message rejected."));
        }

        cancellationToken.ThrowIfCancellationRequested();

        HostBridgeRequest request = validated.Request;
        string? requestId = validated.RequestId;

        return validated.ActionKind switch
        {
            HostBridgeActionKind.GetMetadata => SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetMetadata,
                Ok: true,
                Payload: _metadataProvider.GetApplicationMetadata(),
                RequestId: requestId)),

            HostBridgeActionKind.NavigationChanged => HandleNavigationChanged(request.Section, requestId),

            HostBridgeActionKind.GetTelemetrySnapshot => HandleGetTelemetrySnapshot(requestId),

            HostBridgeActionKind.GetTelemetryHistory => HandleGetTelemetryHistory(request.Range, requestId),

            HostBridgeActionKind.GetProcesses => HandleGetProcesses(requestId),

            HostBridgeActionKind.GetMonitoringModeStatus => HandleGetMonitoringModeStatus(requestId),

            HostBridgeActionKind.SetMonitoringMode => HandleSetMonitoringMode(request.Mode, request.AllowActiveGpuPolling, requestId),

            HostBridgeActionKind.GetDefenderStatus => HandleGetDefenderStatus(requestId),

            HostBridgeActionKind.QueryActivityEvents => HandleQueryActivityEvents(request, requestId),

            HostBridgeActionKind.ExportActivityEvents => HandleExportActivityEvents(request, requestId, cancellationToken),

            HostBridgeActionKind.GetStorageStatistics => HandleGetStorageStatistics(requestId),

            HostBridgeActionKind.ClearStorageData => HandleClearStorageData(request.Target, request.Confirmed, requestId, cancellationToken),

            HostBridgeActionKind.GetDiagnosticsState => HandleGetDiagnosticsState(requestId),

            HostBridgeActionKind.StartDiagnosticsRun => HandleStartDiagnosticsRun(request.CheckIds, request.VolumeLetter, requestId),

            HostBridgeActionKind.CancelDiagnosticsRun => HandleCancelDiagnosticsRun(requestId),

            HostBridgeActionKind.ExportBatteryReport => HandleExportBatteryReport(requestId, cancellationToken),

            HostBridgeActionKind.GetMaintenanceState => HandleGetMaintenanceState(requestId),

            HostBridgeActionKind.PreviewMaintenanceOperation => HandlePreviewMaintenanceOperation(request.OperationId, requestId),

            HostBridgeActionKind.ExecuteMaintenanceOperation => HandleExecuteMaintenanceOperation(request.OperationId, request.Confirmed, request.PreviewId, request.SelectedCandidateIds, requestId),

            HostBridgeActionKind.ReconcileMaintenanceServicing => HandleReconcileMaintenanceServicing(requestId),

            HostBridgeActionKind.GetSecurityUpdatesState => HandleGetSecurityUpdatesState(requestId),

            HostBridgeActionKind.RunDefenderAction => HandleRunDefenderAction(request.OperationId, request.Confirmed, requestId),

            HostBridgeActionKind.DiscoverWinGetUpdates => HandleDiscoverWinGetUpdates(requestId),

            HostBridgeActionKind.ExecuteWinGetUpdates => HandleExecuteWinGetUpdates(request.Packages, request.Confirmed, requestId),

            HostBridgeActionKind.ReconcileSoftwareUpdates => HandleReconcileSoftwareUpdates(request.OperationInstanceId, requestId),

            HostBridgeActionKind.RecoverInterruptedSoftwareUpdate => HandleRecoverInterruptedSoftwareUpdate(request.OperationInstanceId, request.Confirmed, requestId),

            HostBridgeActionKind.GetSettings => HandleGetSettings(requestId),

            HostBridgeActionKind.UpdateSettings => HandleUpdateSettings(request.Settings, requestId),

            HostBridgeActionKind.GetNotifications => HandleGetNotifications(requestId),

            HostBridgeActionKind.MarkNotificationsRead => HandleMarkNotificationsRead(request.NotificationId, requestId),

            HostBridgeActionKind.DismissNotification => HandleDismissNotification(request.NotificationId, requestId),

            HostBridgeActionKind.ClearNotifications => HandleClearNotifications(requestId),

            HostBridgeActionKind.OpenNativeWindowsTool => HandleOpenNativeWindowsTool(request.ToolTarget, request.VolumeLetter, requestId),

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

    private string HandleExportActivityEvents(HostBridgeRequest request, string? requestId, CancellationToken cancellationToken = default)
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
        string? destinationPath;
        try
        {
            destinationPath = SelectExportDestinationOnUi(format, defaultFileName, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportActivityEvents,
                Ok: true,
                Payload: new ActivityExportResult(false, true, format, null, 0, "Export canceled."),
                RequestId: requestId));
        }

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
            cancellationToken.ThrowIfCancellationRequested();

            // V-26: Query SQLite with explicit success/failure and truncation metadata BEFORE touching destinationPath!
            ActivityExportQueryResult queryResult = _persistenceStore.QueryActivityEventsForExportDetailed(
                query!,
                _exportMaxRows,
                cancellationToken);

            if (!queryResult.Succeeded)
            {
                string queryErr = $"Failed to query activity log for export: {queryResult.Error ?? "database query failed"}. Existing destination file was not modified.";
                return SerializeResponse(new HostBridgeResponse(
                    Action: HostBridgeActions.ExportActivityEvents,
                    Ok: false,
                    Payload: new ActivityExportResult(
                        Exported: false,
                        Canceled: false,
                        Format: format,
                        FilePath: null,
                        ExportedCount: 0,
                        Message: queryErr,
                        Failed: true,
                        IsTruncated: false,
                        TotalMatchingCount: 0,
                        AppliedLimit: queryResult.AppliedLimit,
                        Error: queryResult.Error),
                    Error: queryErr,
                    RequestId: requestId));
            }

            IReadOnlyList<ActivityEventRecord> events = queryResult.Items;
            string content = format switch
            {
                "csv" => ActivityLogExporter.FormatCsv(events),
                "txt" => ActivityLogExporter.FormatTxt(
                    events,
                    now,
                    isTruncated: queryResult.IsTruncated,
                    totalMatchingCount: queryResult.TotalMatchingCount,
                    appliedLimit: queryResult.AppliedLimit),
                "html" => ActivityLogExporter.FormatHtml(
                    events,
                    now,
                    isTruncated: queryResult.IsTruncated,
                    totalMatchingCount: queryResult.TotalMatchingCount,
                    appliedLimit: queryResult.AppliedLimit),
                _ => throw new InvalidOperationException("Unsupported export format.")
            };

            cancellationToken.ThrowIfCancellationRequested();

            // V-26: Atomic temp-file write and replacement with guaranteed temp cleanup on failure.
            WriteTextAtomic(destinationPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            string fileName = Path.GetFileName(destinationPath);
            string summaryMessage = queryResult.IsTruncated
                ? $"Exported {events.Count:N0} of {queryResult.TotalMatchingCount:N0} matching events to {fileName} (truncated at export limit of {queryResult.AppliedLimit:N0})."
                : $"Exported {events.Count:N0} event{(events.Count == 1 ? string.Empty : "s")} to {fileName}.";

            _persistenceStore.RecordEvent(new ActivityEventCreateRequest(
                ActivityCategory.System,
                queryResult.IsTruncated ? ActivitySeverity.Warning : ActivitySeverity.Info,
                "activity:exported",
                $"Activity Log exported ({format.ToUpperInvariant()})",
                queryResult.IsTruncated
                    ? $"Exported {events.Count:N0} of {queryResult.TotalMatchingCount:N0} matching activity events (truncated at limit {queryResult.AppliedLimit:N0}) to user-selected {format.ToUpperInvariant()} file."
                    : $"Exported {events.Count:N0} activity event{(events.Count == 1 ? string.Empty : "s")} to user-selected {format.ToUpperInvariant()} file.",
                ActivityResult.Success,
                fileName));

            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportActivityEvents,
                Ok: true,
                Payload: new ActivityExportResult(
                    Exported: true,
                    Canceled: false,
                    Format: format,
                    FilePath: destinationPath,
                    ExportedCount: events.Count,
                    Message: summaryMessage,
                    Failed: false,
                    IsTruncated: queryResult.IsTruncated,
                    TotalMatchingCount: queryResult.TotalMatchingCount,
                    AppliedLimit: queryResult.AppliedLimit,
                    Error: null),
                RequestId: requestId));
        }
        catch (OperationCanceledException)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportActivityEvents,
                Ok: true,
                Payload: new ActivityExportResult(false, true, format, null, 0, "Export canceled before writing destination."),
                RequestId: requestId));
        }
        catch (Exception ex)
        {
            string writeErr = $"Failed to write export file: {ex.Message}";
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportActivityEvents,
                Ok: false,
                Payload: new ActivityExportResult(
                    Exported: false,
                    Canceled: false,
                    Format: format,
                    FilePath: null,
                    ExportedCount: 0,
                    Message: writeErr,
                    Failed: true,
                    Error: ex.Message),
                Error: writeErr,
                RequestId: requestId));
        }
    }

    private string? SelectExportDestinationOnUi(string format, string defaultFileName, CancellationToken cancellationToken)
    {
        if (_selectExportDestination is null)
        {
            return null;
        }

        if (_uiDispatcher is null || _uiDispatcher.CheckAccess())
        {
            return _selectExportDestination(format, defaultFileName);
        }

        return _uiDispatcher
            .InvokeAsync(() => _selectExportDestination(format, defaultFileName), cancellationToken)
            .GetAwaiter()
            .GetResult();
    }

    internal static void WriteTextAtomic(string destinationPath, string content, Encoding encoding)
    {
        string fullDest = Path.GetFullPath(destinationPath);
        string directory = Path.GetDirectoryName(fullDest)
            ?? throw new InvalidOperationException("Export destination directory could not be determined.");
        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"Destination directory does not exist: '{directory}'.");
        }

        string tempPath = Path.Combine(directory, $".{Path.GetFileName(fullDest)}.{Guid.NewGuid():N}.vergil.tmp");
        byte[] bytes = encoding.GetBytes(content);

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullDest, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }

            throw;
        }
    }

    internal static void CopyFileAtomic(string sourcePath, string destinationPath)
    {
        string fullDest = Path.GetFullPath(destinationPath);
        string directory = Path.GetDirectoryName(fullDest)
            ?? throw new InvalidOperationException("Export destination directory could not be determined.");
        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"Destination directory does not exist: '{directory}'.");
        }

        string tempPath = Path.Combine(directory, $".{Path.GetFileName(fullDest)}.{Guid.NewGuid():N}.vergil.tmp");
        try
        {
            using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
            {
                src.CopyTo(dst);
                dst.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullDest, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }

            throw;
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

    private string HandleClearStorageData(string? targetText, bool? confirmed, string? requestId, CancellationToken cancellationToken = default)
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
            "telemetry" => ClearTelemetryBoth(cancellationToken),
            "activity" => _persistenceStore.ClearActivityLog(timeout: null, cancellationToken),
            _ => new ClearDataResult(target, false, 0, "Unsupported target.", ClearOperationState.RejectedBeforeAdmission)
        };

        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.ClearStorageData,
            Ok: result.Cleared,
            Payload: result,
            Error: result.Cleared ? null : result.Message,
            RequestId: requestId));
    }

    private ClearDataResult ClearTelemetryBoth(CancellationToken cancellationToken)
    {
        return _monitoringService is null
            ? _persistenceStore!.ClearTelemetryHistory(timeout: null, cancellationToken)
            : _monitoringService.ClearTelemetryHistoryAsync(_persistenceStore!, null, cancellationToken).GetAwaiter().GetResult();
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

    private string HandleExportBatteryReport(string? requestId, CancellationToken cancellationToken = default)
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
        string? destinationPath;
        try
        {
            destinationPath = SelectExportDestinationOnUi("html", defaultFileName, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExportBatteryReport,
                Ok: true,
                Payload: new BatteryReportExportResult(false, true, null, "Battery report export canceled."),
                RequestId: requestId));
        }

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
            cancellationToken.ThrowIfCancellationRequested();
            CopyFileAtomic(sourceReportPath, destinationPath);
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

    private string HandleReconcileMaintenanceServicing(string? requestId)
    {
        if (_maintenanceService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ReconcileMaintenanceServicing,
                Ok: false,
                Error: "Maintenance service is not initialized.",
                RequestId: requestId));
        }

        MaintenanceReconcileResponse result = _maintenanceService.ReconcileServicingOperations(allowInteractiveElevation: true);
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.ReconcileMaintenanceServicing,
            Ok: result.Attempted,
            Payload: result,
            Error: result.Attempted ? null : result.Message,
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

    private string HandleExecuteMaintenanceOperation(
        string? operationId,
        bool? confirmed,
        string? previewId,
        IReadOnlyList<string>? selectedCandidateIds,
        string? requestId)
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

        if (operationId == MaintenanceOperationIds.TempFilesCleanup)
        {
            if (selectedCandidateIds is null || selectedCandidateIds.Count == 0)
            {
                return SerializeResponse(new HostBridgeResponse(
                    Action: HostBridgeActions.ExecuteMaintenanceOperation,
                    Ok: false,
                    Error: "Maintenance rejected: select at least one previewed temporary-file candidate before confirming deletion.",
                    RequestId: requestId));
            }

            if (selectedCandidateIds.Count > 500)
            {
                return SerializeResponse(new HostBridgeResponse(
                    Action: HostBridgeActions.ExecuteMaintenanceOperation,
                    Ok: false,
                    Error: "Maintenance rejected: selected candidate count exceeds the maximum of 500 files per run.",
                    RequestId: requestId));
            }

            foreach (string id in selectedCandidateIds)
            {
                if (string.IsNullOrWhiteSpace(id)
                    || id.Length > 32
                    || id.Contains('\\')
                    || id.Contains('/')
                    || id.Contains(':')
                    || id.Contains("..", StringComparison.Ordinal))
                {
                    return SerializeResponse(new HostBridgeResponse(
                        Action: HostBridgeActions.ExecuteMaintenanceOperation,
                        Ok: false,
                        Error: "Maintenance rejected: invalid candidate identifier (arbitrary file paths are prohibited).",
                        RequestId: requestId));
                }
            }
        }

        MaintenanceExecuteResponse resp = _maintenanceService.ExecuteOperation(
            new MaintenanceExecuteRequest(operationId, Confirmed: true, PreviewId: previewId, SelectedCandidateIds: selectedCandidateIds));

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

        string? validationError = SecurityUpdateValidator.ValidateSelectedBatch(packages);
        if (validationError is not null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ExecuteWinGetUpdates,
                Ok: false,
                Error: $"WinGet update rejected: {validationError}",
                RequestId: requestId));
        }

        SecurityActionStartResponse resp = _securityUpdateService.StartWinGetUpdates(packages!, confirmed: true);
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.ExecuteWinGetUpdates,
            Ok: resp.Started,
            Payload: resp,
            Error: resp.Started ? null : resp.Message,
            RequestId: requestId));
    }

    private string HandleReconcileSoftwareUpdates(string? operationInstanceId, string? requestId)
    {
        if (_securityUpdateService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.ReconcileSoftwareUpdates,
                Ok: false,
                Error: "Security & Updates service is not initialized.",
                RequestId: requestId));
        }

        SoftwareUpdateReconcileResponse result = _securityUpdateService.ReconcileSoftwareUpdates(operationInstanceId);
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.ReconcileSoftwareUpdates,
            Ok: result.Attempted && result.RemainingUnresolvedCount.HasValue,
            Payload: result,
            Error: result.Attempted && result.RemainingUnresolvedCount.HasValue ? null : result.Message,
            RequestId: requestId));
    }

    private string HandleRecoverInterruptedSoftwareUpdate(string? operationInstanceId, bool? confirmed, string? requestId)
    {
        if (_securityUpdateService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.RecoverInterruptedSoftwareUpdate,
                Ok: false,
                Error: "Security & Updates service is not initialized.",
                RequestId: requestId));
        }

        if (confirmed != true)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.RecoverInterruptedSoftwareUpdate,
                Ok: false,
                Error: "Recovery rejected: explicit user confirmation is required.",
                RequestId: requestId));
        }

        string trimmedId = (operationInstanceId ?? string.Empty).Trim();
        if (trimmedId.Length < 4
            || trimmedId.Length > 64
            || !trimmedId.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.'))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.RecoverInterruptedSoftwareUpdate,
                Ok: false,
                Error: "Recovery rejected: invalid operationInstanceId format.",
                RequestId: requestId));
        }

        InterruptedUpdateRecoveryResponse result = _securityUpdateService.AcknowledgeAndClearInterruptedUpdateLock(
            trimmedId,
            confirmed: true);

        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.RecoverInterruptedSoftwareUpdate,
            Ok: result.Cleared,
            Payload: result,
            Error: result.Cleared ? null : result.Message,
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
        StartupRegistrationStatus rawStartupStatus = _startupRegistrar?.GetStatus()
            ?? new StartupRegistrationStatus(null, false, string.Empty, EntryOwnership: StartupEntryOwnership.Unreadable,
                RegistryReadError: "Startup registrar is not available.");

        // V-29: Detect and report discrepancies between persisted settings and live HKCU Run state
        // without silently hiding mismatches or overwriting unrelated registry entries.
        StartupRegistrationStatus startupStatus = ReconcileStartupStatusWithSettings(current, rawStartupStatus);
        string? combinedWarning = CombineWarnings(_settingsStore.RecoveryWarning, startupStatus.DiscrepancyMessage);

        var payload = new SettingsStatePayload(
            Settings: current,
            StartupStatus: startupStatus,
            RecoveredFromCorruption: _settingsStore.RecoveredFromCorruption,
            WarningMessage: combinedWarning);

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
            ?? new StartupRegistrationStatus(null, false, string.Empty, EntryOwnership: StartupEntryOwnership.Unreadable,
                RegistryReadError: "Startup registrar is not available.");
        StartupRegistrationUpdateResult? regResult = null;

        bool startupActionRequested = update.StartWithWindows.HasValue
            || (merged.StartWithWindows && update.StartMinimized.HasValue && merged.StartMinimized != previous.StartMinimized);

        if (startupActionRequested)
        {
            if (_startupRegistrar is null)
            {
                merged = merged with { StartWithWindows = previous.StartWithWindows };
                startupError = "Windows startup registration is unavailable in this host.";
            }
            else
            {
                regResult = _startupRegistrar.Apply(merged.StartWithWindows, merged.StartMinimized);
                startupStatus = regResult.Status;
                if (!regResult.Succeeded)
                {
                    // V-29: Never claim activation or persist requested startup state when registration failed.
                    merged = merged with { StartWithWindows = startupStatus.IsRegistered ?? previous.StartWithWindows };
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
            // V-29: Settings persistence failed AFTER registry update -> perform safe ownership-checked compensation!
            string saveError = $"Failed to save local settings: {ex.Message}";
            StartupRegistrationStatus postFailureStatus = _startupRegistrar?.GetStatus() ?? startupStatus;

            if (regResult is { Succeeded: true, RegistryModified: true } && _startupRegistrar is not null)
            {
                StartupRegistrationCompensationResult comp = _startupRegistrar.Compensate(
                    expectedCurrentValue: regResult.AppliedRegistryValue,
                    expectedCurrentValueKind: regResult.AppliedValueKind,
                    valueToRestore: regResult.PreviousRegistryValue,
                    valueToRestoreKind: regResult.PreviousValueKind);

                postFailureStatus = ReconcileStartupStatusWithSettings(previous, comp.Status);

                if (comp.Compensated && comp.FinalStateVerified)
                {
                    saveError = $"Failed to save local settings ({ex.Message}). Windows startup registry modification was safely rolled back and verified.";
                }
                else if (comp.SkippedDueToConcurrentModification)
                {
                    string detail = comp.ErrorMessage ?? "HKCU Run entry changed independently before rollback could run.";
                    saveError = $"Failed to save local settings ({ex.Message}). {detail}";
                    postFailureStatus = postFailureStatus with
                    {
                        HasStateDiscrepancy = true,
                        DiscrepancyMessage = detail
                    };
                    _persistenceStore?.RecordEvent(new ActivityEventCreateRequest(
                        ActivityCategory.System,
                        ActivitySeverity.Warning,
                        "startup:compensationSkipped",
                        "Startup registration rollback skipped",
                        saveError,
                        ActivityResult.Warning));
                }
                else
                {
                    string compErr = comp.ErrorMessage ?? "unknown rollback error";
                    saveError = $"Failed to save local settings ({ex.Message}) AND failed to roll back Windows startup registration ({compErr}). Settings and HKCU Run startup state may be out of sync.";
                    postFailureStatus = postFailureStatus with
                    {
                        HasStateDiscrepancy = true,
                        DiscrepancyMessage = $"Startup registry rollback failed: {compErr}"
                    };
                    _persistenceStore?.RecordEvent(new ActivityEventCreateRequest(
                        ActivityCategory.System,
                        ActivitySeverity.Critical,
                        "startup:compensationFailed",
                        "Startup registration rollback failed",
                        saveError,
                        ActivityResult.Failed));
                }
            }
            else
            {
                postFailureStatus = ReconcileStartupStatusWithSettings(previous, postFailureStatus);
            }

            var failedPayload = new SettingsStatePayload(
                Settings: previous,
                StartupStatus: postFailureStatus,
                RecoveredFromCorruption: false,
                WarningMessage: postFailureStatus.DiscrepancyMessage ?? saveError);

            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.UpdateSettings,
                Ok: false,
                Payload: failedPayload,
                Error: saveError,
                RequestId: requestId));
        }

        _ = _monitoringService?.SetSamplingIntervalSeconds(saved.MonitoringIntervalSeconds);
        _notificationService?.ApplySettings(saved.EffectiveNotifications);
        try { _onSettingsApplied?.Invoke(saved); } catch { }

        StartupRegistrationStatus reconciledStatus = ReconcileStartupStatusWithSettings(saved, startupStatus);
        string? warningMessage = CombineWarnings(startupError, reconciledStatus.DiscrepancyMessage);

        var payload = new SettingsStatePayload(
            Settings: saved,
            StartupStatus: reconciledStatus,
            RecoveredFromCorruption: false,
            WarningMessage: warningMessage);

        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.UpdateSettings,
            Ok: startupError is null,
            Payload: payload,
            Error: startupError,
            RequestId: requestId));
    }

    internal static StartupRegistrationStatus ReconcileStartupStatusWithSettings(
        AppSettings settings,
        StartupRegistrationStatus rawStatus)
    {
        if (!string.IsNullOrWhiteSpace(rawStatus.RegistryReadError))
        {
            return rawStatus with
            {
                HasStateDiscrepancy = true,
                DiscrepancyMessage = $"Unable to verify Windows startup registration in HKCU Run: {rawStatus.RegistryReadError}"
            };
        }

        if (rawStatus.HasUnrelatedEntry)
        {
            return rawStatus with
            {
                HasStateDiscrepancy = true,
                DiscrepancyMessage = "An unrelated HKCU Run startup entry named 'VERGIL' exists and will not be overwritten or removed."
            };
        }

        if (settings.StartWithWindows && rawStatus.IsRegistered == false)
        {
            string reason = rawStatus.IsCurrentPathEligible
                ? "Saved settings have Start with Windows enabled, but no matching VERGIL entry is registered in HKCU Run."
                : $"Saved settings have Start with Windows enabled, but the current executable path is ineligible ({rawStatus.IneligibleReason ?? rawStatus.CurrentExecutablePath}) and no matching entry is registered.";
            return rawStatus with
            {
                HasStateDiscrepancy = true,
                DiscrepancyMessage = reason
            };
        }

        if (!settings.StartWithWindows && rawStatus.IsRegistered == true)
        {
            return rawStatus with
            {
                HasStateDiscrepancy = true,
                DiscrepancyMessage = "Saved settings have Start with Windows disabled, but a VERGIL startup entry is currently registered in HKCU Run."
            };
        }

        if (settings.StartWithWindows
            && rawStatus.IsRegistered == true
            && rawStatus.RegisteredStartMinimized.HasValue
            && rawStatus.RegisteredStartMinimized.Value != settings.StartMinimized)
        {
            return rawStatus with
            {
                HasStateDiscrepancy = true,
                DiscrepancyMessage = "The registered HKCU Run startup arguments (--minimized) do not match the saved Start Minimized setting."
            };
        }

        return rawStatus with
        {
            HasStateDiscrepancy = false,
            DiscrepancyMessage = null
        };
    }

    private static string? CombineWarnings(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first)) return string.IsNullOrWhiteSpace(second) ? null : second;
        if (string.IsNullOrWhiteSpace(second)) return first;
        if (string.Equals(first, second, StringComparison.Ordinal)) return first;
        return $"{first} {second}";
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
