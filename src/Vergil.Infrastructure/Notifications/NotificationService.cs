using System.Globalization;
using Vergil.Core.Notifications;
using Vergil.Core.Persistence;
using Vergil.Core.Settings;
using Vergil.Core.Telemetry;

namespace Vergil.Infrastructure.Notifications;

/// <summary>
/// Evaluates validated hardware telemetry and operation completions against user-configured
/// thresholds with hysteresis, cooldowns, and strict invalid/unavailable sensor rejection.
/// Never automatically triggers repairs, scans, updates, or system power actions.
/// </summary>
public sealed class NotificationService : INotificationService
{
    public const double ThermalHysteresisC = 5.0;
    public const double LowDiskHysteresisPercent = 3.0;
    public const double LowBatteryHysteresisPercent = 5.0;
    public const int MaxRetainedNotifications = 100;

    private readonly object _sync = new();
    private readonly IPersistenceStore? _persistenceStore;
    private readonly IActivityEventSink? _activitySink;
    private readonly Func<DateTimeOffset> _clock;
    private readonly List<AppNotification> _items = new();
    private readonly Dictionary<string, ConditionState> _conditions = new(StringComparer.Ordinal);

    private NotificationSettings _settings;
    private MonitoringServiceState? _lastMonitoringState;
    private long _nextLocalId = 1;

    private sealed class ConditionState
    {
        public bool IsActive { get; set; }
        public DateTimeOffset LastTriggeredUtc { get; set; } = DateTimeOffset.MinValue;
    }

    public NotificationService(
        NotificationSettings? initialSettings = null,
        IPersistenceStore? persistenceStore = null,
        IActivityEventSink? activitySink = null,
        Func<DateTimeOffset>? clock = null)
    {
        _settings = AppSettingsValidator.SanitizeNotifications(initialSettings);
        _persistenceStore = persistenceStore;
        _activitySink = activitySink ?? persistenceStore;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

        HydrateFromStore();
    }

    public event EventHandler<NotificationCenterSnapshot>? NotificationsChanged;

    public NotificationCenterSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return BuildSnapshotLocked();
        }
    }

    public void ApplySettings(NotificationSettings settings)
    {
        lock (_sync)
        {
            _settings = AppSettingsValidator.SanitizeNotifications(settings);
        }
    }

    public void EvaluateTelemetry(TelemetrySnapshotEnvelope snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        NotificationCenterSnapshot? changedSnapshot = null;
        DateTimeOffset now = _clock();

        lock (_sync)
        {
            if (!_settings.Enabled)
            {
                return;
            }

            bool changed = false;

            // 1. CPU temperature (strictly Available and physically valid).
            if (_settings.CpuTempEnabled && snapshot.Cpu is not null)
            {
                string cpuName = string.IsNullOrWhiteSpace(snapshot.Inventory?.Cpu?.Name)
                    ? "CPU"
                    : snapshot.Inventory.Cpu.Name;

                changed |= EvaluateThermalMetricLocked(
                    key: "thermal:cpu",
                    metric: snapshot.Cpu.Temperature,
                    thresholdC: _settings.CpuTempThresholdC,
                    titleKey: "notif.cpuTemp.title",
                    messageKey: "notif.cpuTemp.message",
                    deviceLabel: cpuName,
                    fallbackTitle: "CPU temperature threshold reached",
                    now: now);
            }

            // 2. GPU temperatures (per adapter, strictly Available & finite).
            if (_settings.GpuTempEnabled && snapshot.Gpus is not null)
            {
                foreach (GpuTelemetry gpu in snapshot.Gpus)
                {
                    string key = $"thermal:gpu:{gpu.DeviceId}";
                    changed |= EvaluateThermalMetricLocked(
                        key: key,
                        metric: gpu.Temperature,
                        thresholdC: _settings.GpuTempThresholdC,
                        titleKey: "notif.gpuTemp.title",
                        messageKey: "notif.gpuTemp.message",
                        deviceLabel: string.IsNullOrWhiteSpace(gpu.Name) ? "GPU" : gpu.Name,
                        fallbackTitle: "GPU temperature threshold reached",
                        now: now);
                }
            }

            // 3. SSD / Physical drive temperatures and SMART health warnings.
            if (snapshot.Storage?.PhysicalDrives is not null)
            {
                foreach (PhysicalDriveTelemetry disk in snapshot.Storage.PhysicalDrives)
                {
                    string diskName = string.IsNullOrWhiteSpace(disk.Model) ? disk.DeviceId : disk.Model;

                    if (_settings.SsdTempEnabled)
                    {
                        changed |= EvaluateThermalMetricLocked(
                            key: $"thermal:ssd:{disk.DeviceId}",
                            metric: disk.Temperature,
                            thresholdC: _settings.SsdTempThresholdC,
                            titleKey: "notif.ssdTemp.title",
                            messageKey: "notif.ssdTemp.message",
                            deviceLabel: diskName,
                            fallbackTitle: "Storage temperature threshold reached",
                            now: now);
                    }

                    if (_settings.SmartWarningsEnabled)
                    {
                        changed |= EvaluateSmartHealthLocked(disk, diskName, now);
                    }
                }
            }

            // 4. Low disk space on local logical volumes.
            if (_settings.LowDiskSpaceEnabled && snapshot.Storage?.LogicalVolumes is not null)
            {
                foreach (LogicalVolumeTelemetry volume in snapshot.Storage.LogicalVolumes)
                {
                    if (!TryComputeVolumeFreePercent(volume, out double freePct))
                    {
                        continue;
                    }

                    string volKey = $"storage:lowspace:{volume.DriveLetter}";
                    ConditionState state = GetOrCreateConditionLocked(volKey);
                    double roundedFree = Math.Round(freePct, 1);

                    if (roundedFree <= _settings.LowDiskSpaceThresholdPercent)
                    {
                        if (CanTriggerLocked(state, now))
                        {
                            state.IsActive = true;
                            state.LastTriggeredUtc = now;
                            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["drive"] = volume.DriveLetter,
                                ["freePercent"] = roundedFree.ToString("0.0", CultureInfo.InvariantCulture),
                                ["threshold"] = _settings.LowDiskSpaceThresholdPercent.ToString(CultureInfo.InvariantCulture)
                            };
                            AddNotificationLocked(
                                notificationKey: volKey,
                                titleKey: "notif.lowDisk.title",
                                messageKey: "notif.lowDisk.message",
                                parameters: parameters,
                                category: NotificationCategory.Storage,
                                severity: roundedFree <= 5.0 ? NotificationSeverity.Critical : NotificationSeverity.Warning,
                                title: $"Low disk space on {volume.DriveLetter}",
                                message: $"Volume {volume.DriveLetter} has {roundedFree:0.0}% free space remaining (threshold: {_settings.LowDiskSpaceThresholdPercent}%).",
                                createdAtUtc: now,
                                recordActivity: true);
                            changed = true;
                        }
                    }
                    else if (state.IsActive && roundedFree >= _settings.LowDiskSpaceThresholdPercent + LowDiskHysteresisPercent)
                    {
                        state.IsActive = false;
                    }
                }
            }

            // 5. Low battery strictly while disconnected from AC power.
            if (_settings.LowBatteryEnabled && snapshot.Battery is not null)
            {
                ConditionState batteryState = GetOrCreateConditionLocked("battery:low");
                bool isOnBattery = snapshot.Battery.HasBattery
                    && string.Equals(snapshot.Battery.AcAdapterStatus, "Disconnected", StringComparison.OrdinalIgnoreCase);

                if (!isOnBattery)
                {
                    // Never alert while connected to AC power, desktop, or unknown AC state; re-arm cleanly.
                    batteryState.IsActive = false;
                }
                else if (IsValidPercentMetric(snapshot.Battery.ChargePercent, out double chargePct))
                {
                    if (chargePct <= _settings.LowBatteryThresholdPercent)
                    {
                        if (CanTriggerLocked(batteryState, now))
                        {
                            batteryState.IsActive = true;
                            batteryState.LastTriggeredUtc = now;
                            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["percent"] = Math.Round(chargePct).ToString("0", CultureInfo.InvariantCulture),
                                ["threshold"] = _settings.LowBatteryThresholdPercent.ToString(CultureInfo.InvariantCulture)
                            };
                            AddNotificationLocked(
                                notificationKey: "battery:low",
                                titleKey: "notif.lowBattery.title",
                                messageKey: "notif.lowBattery.message",
                                parameters: parameters,
                                category: NotificationCategory.Battery,
                                severity: chargePct <= 10.0 ? NotificationSeverity.Critical : NotificationSeverity.Warning,
                                title: "Low battery (on battery power)",
                                message: $"Battery charge is at {Math.Round(chargePct):0}% while disconnected from AC power (threshold: {_settings.LowBatteryThresholdPercent}%).",
                                createdAtUtc: now,
                                recordActivity: true);
                            changed = true;
                        }
                    }
                    else if (batteryState.IsActive && chargePct >= _settings.LowBatteryThresholdPercent + LowBatteryHysteresisPercent)
                    {
                        batteryState.IsActive = false;
                    }
                }
            }

            // 6. Monitoring provider error & recovery transitions.
            if (_settings.MonitoringErrorsEnabled)
            {
                changed |= EvaluateMonitoringStateLocked(snapshot.ServiceState, snapshot.SensorErrorCount, now);
            }

            if (changed)
            {
                changedSnapshot = BuildSnapshotLocked();
            }
        }

        if (changedSnapshot is not null)
        {
            RaiseChanged(changedSnapshot);
        }
    }

    public void NotifyOperationCompleted(
        string notificationKey,
        string titleKey,
        string messageKey,
        IReadOnlyDictionary<string, string> parameters,
        string fallbackTitle,
        string fallbackMessage,
        NotificationSeverity severity = NotificationSeverity.Info,
        bool recordActivity = false)
    {
        NotificationCenterSnapshot? changedSnapshot = null;
        DateTimeOffset now = _clock();

        lock (_sync)
        {
            if (!_settings.Enabled || !_settings.OperationCompletionsEnabled)
            {
                return;
            }

            AddNotificationLocked(
                notificationKey: string.IsNullOrWhiteSpace(notificationKey) ? "operation:completed" : notificationKey,
                titleKey: titleKey,
                messageKey: messageKey,
                parameters: new Dictionary<string, string>(parameters, StringComparer.Ordinal),
                category: NotificationCategory.Operation,
                severity: severity,
                title: fallbackTitle,
                message: fallbackMessage,
                createdAtUtc: now,
                recordActivity: recordActivity);

            changedSnapshot = BuildSnapshotLocked();
        }

        if (changedSnapshot is not null)
        {
            RaiseChanged(changedSnapshot);
        }
    }

    public NotificationCenterSnapshot MarkRead(long? notificationId = null)
    {
        NotificationCenterSnapshot snapshot;
        lock (_sync)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                AppNotification item = _items[i];
                if (!item.IsRead && (notificationId is null || item.Id == notificationId.Value))
                {
                    _items[i] = item with { IsRead = true };
                }
            }

            _persistenceStore?.MarkNotificationsRead(notificationId);
            snapshot = BuildSnapshotLocked();
        }

        RaiseChanged(snapshot);
        return snapshot;
    }

    public NotificationCenterSnapshot Dismiss(long notificationId)
    {
        NotificationCenterSnapshot snapshot;
        lock (_sync)
        {
            _items.RemoveAll(n => n.Id == notificationId);
            _persistenceStore?.DismissNotification(notificationId);
            snapshot = BuildSnapshotLocked();
        }

        RaiseChanged(snapshot);
        return snapshot;
    }

    public NotificationCenterSnapshot ClearAll()
    {
        NotificationCenterSnapshot snapshot;
        lock (_sync)
        {
            _items.Clear();
            _persistenceStore?.ClearNotifications();
            snapshot = BuildSnapshotLocked();
        }

        RaiseChanged(snapshot);
        return snapshot;
    }

    private bool EvaluateThermalMetricLocked(
        string key,
        TelemetryMetric? metric,
        int thresholdC,
        string titleKey,
        string messageKey,
        string deviceLabel,
        string fallbackTitle,
        DateTimeOffset now)
    {
        // Strictly ignore unavailable, unsupported, access-denied, stale, or physically invalid sensor values.
        if (!IsValidTemperatureMetric(metric, out double tempC))
        {
            return false;
        }

        ConditionState state = GetOrCreateConditionLocked(key);
        if (tempC >= thresholdC)
        {
            if (CanTriggerLocked(state, now))
            {
                state.IsActive = true;
                state.LastTriggeredUtc = now;

                double rounded = Math.Round(tempC, 1);
                var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["device"] = deviceLabel,
                    ["value"] = rounded.ToString("0.0", CultureInfo.InvariantCulture),
                    ["threshold"] = thresholdC.ToString(CultureInfo.InvariantCulture)
                };

                AddNotificationLocked(
                    notificationKey: key,
                    titleKey: titleKey,
                    messageKey: messageKey,
                    parameters: parameters,
                    category: NotificationCategory.Thermal,
                    severity: tempC >= thresholdC + 10 ? NotificationSeverity.Critical : NotificationSeverity.Warning,
                    title: fallbackTitle,
                    message: $"{deviceLabel} reached {rounded:0.0} °C (configured notification threshold: {thresholdC} °C).",
                    createdAtUtc: now,
                    recordActivity: true);
                return true;
            }
        }
        else if (state.IsActive && tempC <= thresholdC - ThermalHysteresisC)
        {
            state.IsActive = false;
        }

        return false;
    }

    private bool EvaluateSmartHealthLocked(PhysicalDriveTelemetry disk, string diskName, DateTimeOffset now)
    {
        // Strictly require SMART telemetry to be available — never alert from unavailable/unsupported/stale SMART.
        if (disk.SmartAvailability != MetricAvailabilityState.Available)
        {
            return false;
        }

        string key = $"storage:smart:{disk.DeviceId}";
        ConditionState state = GetOrCreateConditionLocked(key);

        string health = (disk.HealthSummary ?? string.Empty).Trim();
        bool healthDegraded = health.Equals("Warning", StringComparison.OrdinalIgnoreCase)
            || health.Equals("Unhealthy", StringComparison.OrdinalIgnoreCase)
            || health.Equals("Degraded", StringComparison.OrdinalIgnoreCase)
            || health.Equals("Critical", StringComparison.OrdinalIgnoreCase);

        string? criticalAttrDetail = null;
        if (disk.SmartAttributes is not null)
        {
            foreach (SmartAttributeTelemetry attr in disk.SmartAttributes)
            {
                if (attr.Availability != MetricAvailabilityState.Available
                    || !attr.Value.HasValue
                    || !double.IsFinite(attr.Value.Value))
                {
                    continue;
                }

                string nameLower = (attr.Name ?? string.Empty).ToLowerInvariant();
                if (nameLower.Contains("wear", StringComparison.Ordinal) && attr.Value.Value >= 90.0)
                {
                    criticalAttrDetail = $"High wear ({attr.Value.Value:0}%)";
                    break;
                }

                if ((nameLower.Contains("error", StringComparison.Ordinal)
                    || nameLower.Contains("reallocated", StringComparison.Ordinal)
                    || nameLower.Contains("pending", StringComparison.Ordinal))
                    && attr.Value.Value > 0)
                {
                    criticalAttrDetail = $"{attr.Name}: {attr.Value.Value:0}";
                    break;
                }
            }
        }

        bool hasWarning = healthDegraded || criticalAttrDetail is not null;

        if (!hasWarning)
        {
            if (health.Equals("Healthy", StringComparison.OrdinalIgnoreCase))
            {
                state.IsActive = false;
            }
            return false;
        }

        if (!CanTriggerLocked(state, now))
        {
            return false;
        }

        state.IsActive = true;
        state.LastTriggeredUtc = now;

        string statusDetail = healthDegraded ? health : criticalAttrDetail!;
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["disk"] = diskName,
            ["status"] = statusDetail
        };

        AddNotificationLocked(
            notificationKey: key,
            titleKey: "notif.smartWarning.title",
            messageKey: "notif.smartWarning.message",
            parameters: parameters,
            category: NotificationCategory.Storage,
            severity: health.Equals("Unhealthy", StringComparison.OrdinalIgnoreCase)
                || health.Equals("Critical", StringComparison.OrdinalIgnoreCase)
                ? NotificationSeverity.Critical
                : NotificationSeverity.Warning,
            title: $"Storage health warning: {diskName}",
            message: $"Drive '{diskName}' reported a supported SMART/storage health warning ({statusDetail}). Consider backing up important data and running Storage Diagnostics.",
            createdAtUtc: now,
            recordActivity: true);

        return true;
    }

    private bool EvaluateMonitoringStateLocked(MonitoringServiceState currentState, int sensorErrorCount, DateTimeOffset now)
    {
        MonitoringServiceState? previous = _lastMonitoringState;
        _lastMonitoringState = currentState;

        if (previous == currentState)
        {
            return false;
        }

        if (currentState is MonitoringServiceState.Degraded or MonitoringServiceState.Error)
        {
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["errors"] = Math.Max(1, sensorErrorCount).ToString(CultureInfo.InvariantCulture)
            };

            // MonitoringService already logs degraded/error events to Activity Log, so avoid duplicate Activity entries.
            AddNotificationLocked(
                notificationKey: "monitoring:error",
                titleKey: "notif.monitoringError.title",
                messageKey: "notif.monitoringError.message",
                parameters: parameters,
                category: NotificationCategory.Monitoring,
                severity: currentState == MonitoringServiceState.Error
                    ? NotificationSeverity.Critical
                    : NotificationSeverity.Warning,
                title: "Hardware monitoring degraded",
                message: $"One or more hardware sensor collectors reported errors ({Math.Max(1, sensorErrorCount)}). Available sensors continue updating.",
                createdAtUtc: now,
                recordActivity: false);
            return true;
        }

        if (currentState == MonitoringServiceState.Running
            && previous is MonitoringServiceState.Degraded or MonitoringServiceState.Error)
        {
            AddNotificationLocked(
                notificationKey: "monitoring:recovered",
                titleKey: "notif.monitoringRecovered.title",
                messageKey: "notif.monitoringRecovered.message",
                parameters: new Dictionary<string, string>(StringComparer.Ordinal),
                category: NotificationCategory.Monitoring,
                severity: NotificationSeverity.Info,
                title: "Hardware monitoring recovered",
                message: "All active hardware sensor collectors returned to normal operation.",
                createdAtUtc: now,
                recordActivity: false);
            return true;
        }

        return false;
    }

    private static bool TryComputeVolumeFreePercent(LogicalVolumeTelemetry volume, out double freePercent)
    {
        freePercent = 0;

        if (volume.Utilization is not null
            && volume.Utilization.Availability == MetricAvailabilityState.Available
            && volume.Utilization.Value.HasValue
            && double.IsFinite(volume.Utilization.Value.Value)
            && volume.Utilization.Value.Value is >= 0.0 and <= 100.0)
        {
            freePercent = 100.0 - volume.Utilization.Value.Value;
            return true;
        }

        if (volume.TotalCapacity is not null
            && volume.AvailableSpace is not null
            && volume.TotalCapacity.Availability == MetricAvailabilityState.Available
            && volume.AvailableSpace.Availability == MetricAvailabilityState.Available
            && volume.TotalCapacity.Value is > 0.0
            && volume.AvailableSpace.Value is >= 0.0
            && double.IsFinite(volume.TotalCapacity.Value.Value)
            && double.IsFinite(volume.AvailableSpace.Value.Value))
        {
            double pct = (volume.AvailableSpace.Value.Value / volume.TotalCapacity.Value.Value) * 100.0;
            if (pct is >= 0.0 and <= 100.0)
            {
                freePercent = pct;
                return true;
            }
        }

        return false;
    }

    private bool CanTriggerLocked(ConditionState state, DateTimeOffset now)
    {
        if (state.IsActive)
        {
            return false;
        }

        if (state.LastTriggeredUtc != DateTimeOffset.MinValue
            && now - state.LastTriggeredUtc < TimeSpan.FromSeconds(_settings.CooldownSeconds))
        {
            return false;
        }

        return true;
    }

    private ConditionState GetOrCreateConditionLocked(string key)
    {
        if (!_conditions.TryGetValue(key, out ConditionState? state))
        {
            state = new ConditionState();
            _conditions[key] = state;
        }

        return state;
    }

    private void AddNotificationLocked(
        string notificationKey,
        string titleKey,
        string messageKey,
        IReadOnlyDictionary<string, string> parameters,
        NotificationCategory category,
        NotificationSeverity severity,
        string title,
        string message,
        DateTimeOffset createdAtUtc,
        bool recordActivity)
    {
        long id = _nextLocalId++;
        var notification = new AppNotification(
            Id: id,
            NotificationKey: notificationKey,
            TitleKey: titleKey,
            MessageKey: messageKey,
            Parameters: parameters,
            Category: category,
            Severity: severity,
            Title: title,
            Message: message,
            CreatedAtUtc: createdAtUtc,
            IsRead: false,
            IsDismissed: false);

        if (_persistenceStore is not null)
        {
            long persistedId = _persistenceStore.RecordNotification(notification);
            if (persistedId > 0)
            {
                notification = notification with { Id = persistedId };
                _nextLocalId = Math.Max(_nextLocalId, persistedId + 1);
            }
        }

        _items.Insert(0, notification);
        if (_items.Count > MaxRetainedNotifications)
        {
            _items.RemoveRange(MaxRetainedNotifications, _items.Count - MaxRetainedNotifications);
        }

        if (recordActivity && _activitySink is not null)
        {
            try
            {
                ActivityCategory actCategory = category switch
                {
                    NotificationCategory.Thermal or NotificationCategory.Battery or NotificationCategory.Monitoring => ActivityCategory.Monitoring,
                    NotificationCategory.Storage => ActivityCategory.Diagnostics,
                    _ => ActivityCategory.System
                };
                ActivitySeverity actSeverity = severity switch
                {
                    NotificationSeverity.Critical => ActivitySeverity.Critical,
                    NotificationSeverity.Warning => ActivitySeverity.Warning,
                    _ => ActivitySeverity.Info
                };
                ActivityResult actResult = severity switch
                {
                    NotificationSeverity.Critical => ActivityResult.Warning,
                    NotificationSeverity.Warning => ActivityResult.Warning,
                    _ => ActivityResult.Info
                };

                _activitySink.RecordEvent(new ActivityEventCreateRequest(
                    Category: actCategory,
                    Severity: actSeverity,
                    EventType: $"notification:{notificationKey}",
                    Title: title,
                    Description: message,
                    Result: actResult,
                    TimestampUtc: createdAtUtc));
            }
            catch
            {
                // Activity logging failures must never disrupt notifications.
            }
        }
    }

    private void HydrateFromStore()
    {
        if (_persistenceStore is null)
        {
            return;
        }

        try
        {
            IReadOnlyList<AppNotification> stored = _persistenceStore.QueryActiveNotifications(MaxRetainedNotifications);
            lock (_sync)
            {
                _items.Clear();
                _items.AddRange(stored);
                long maxId = 0;
                foreach (AppNotification item in stored)
                {
                    if (item.Id > maxId) maxId = item.Id;
                }
                _nextLocalId = Math.Max(_nextLocalId, maxId + 1);
            }
        }
        catch
        {
            // Non-fatal if persistence store is unavailable.
        }
    }

    private NotificationCenterSnapshot BuildSnapshotLocked()
    {
        int unread = 0;
        foreach (AppNotification item in _items)
        {
            if (!item.IsRead && !item.IsDismissed)
            {
                unread++;
            }
        }

        return new NotificationCenterSnapshot(unread, _items.ToArray());
    }

    private void RaiseChanged(NotificationCenterSnapshot snapshot)
    {
        try
        {
            NotificationsChanged?.Invoke(this, snapshot);
        }
        catch
        {
            // Isolate listener faults.
        }
    }

    private static bool IsValidTemperatureMetric(TelemetryMetric? metric, out double tempC)
    {
        tempC = 0;
        if (metric is null
            || metric.Availability != MetricAvailabilityState.Available
            || !metric.Value.HasValue
            || !double.IsFinite(metric.Value.Value))
        {
            return false;
        }

        double val = metric.Value.Value;
        // Reject impossible/uninitialized thermal readings (e.g. <= 0 °C or > 150 °C).
        if (val <= 0.0 || val > 150.0)
        {
            return false;
        }

        tempC = val;
        return true;
    }

    private static bool IsValidPercentMetric(TelemetryMetric? metric, out double percent)
    {
        percent = 0;
        if (metric is null
            || metric.Availability != MetricAvailabilityState.Available
            || !metric.Value.HasValue
            || !double.IsFinite(metric.Value.Value))
        {
            return false;
        }

        double val = metric.Value.Value;
        if (val < 0.0 || val > 100.0)
        {
            return false;
        }

        percent = val;
        return true;
    }
}
