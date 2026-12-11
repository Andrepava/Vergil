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

                bool cpuHardwareThrottling = snapshot.Cpu.IsThermalThrottling == true;
                changed |= EvaluateThermalMetricLocked(
                    key: "thermal:cpu",
                    metric: snapshot.Cpu.Temperature,
                    thresholdC: _settings.CpuTempThresholdC,
                    titleKey: "notif.cpuTemp.title",
                    messageKey: "notif.cpuTemp.message",
                    deviceLabel: cpuName,
                    fallbackTitle: "CPU temperature threshold reached",
                    now: now,
                    verifiedCriticalLimitC: null,
                    verifiedCriticalLimitSource: null,
                    deviceReportedCriticalThermal: cpuHardwareThrottling,
                    deviceReportedCriticalReason: cpuHardwareThrottling
                        ? "CPU hardware thermal throttling indicator is active"
                        : null);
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
                        now: now,
                        verifiedCriticalLimitC: gpu.CriticalTemperatureC,
                        verifiedCriticalLimitSource: gpu.CriticalTemperatureSource,
                        deviceReportedCriticalThermal: false,
                        deviceReportedCriticalReason: null);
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
                        // NVMe CriticalWarning bit 1 covers either an over- or under-temperature threshold.
                        bool? controllerWarning = disk.NvmeHealth is { CriticalWarningAvailability: MetricAvailabilityState.Available,
                            CriticalWarning: byte warning } ? (warning & 0x02) != 0 : null;

                        changed |= EvaluateThermalMetricLocked(
                            key: $"thermal:ssd:{disk.DeviceId}",
                            metric: disk.Temperature,
                            thresholdC: _settings.SsdTempThresholdC,
                            titleKey: "notif.ssdTemp.title",
                            messageKey: "notif.ssdTemp.message",
                            deviceLabel: diskName,
                            fallbackTitle: "Storage temperature threshold reached",
                            now: now,
                            verifiedCriticalLimitC: null,
                            verifiedCriticalLimitSource: null,
                            deviceReportedCriticalThermal: controllerWarning,
                            isNvmeThreshold: true);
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
        DateTimeOffset now,
        double? verifiedCriticalLimitC = null,
        string? verifiedCriticalLimitSource = null,
        bool? deviceReportedCriticalThermal = false,
        string? deviceReportedCriticalReason = null,
        bool isNvmeThreshold = false)
    {
        // Strictly ignore unavailable, unsupported, access-denied, stale, or physically invalid sensor values.
        bool hasTemperature = IsValidTemperatureMetric(metric, out double tempC);
        if (!hasTemperature && !(isNvmeThreshold && deviceReportedCriticalThermal.HasValue))
        {
            return false;
        }

        bool hasVerifiedLimit = verifiedCriticalLimitC.HasValue
            && double.IsFinite(verifiedCriticalLimitC.Value)
            && verifiedCriticalLimitC.Value >= 40.0
            && verifiedCriticalLimitC.Value <= 150.0;

        bool exceedsVerifiedDeviceLimit = hasVerifiedLimit && tempC >= verifiedCriticalLimitC!.Value;
        bool isVerifiedHardwareCritical = deviceReportedCriticalThermal == true || exceedsVerifiedDeviceLimit;
        bool exceedsUserThreshold = hasTemperature && tempC >= thresholdC;

        bool changed = false;

        // V-28: Evaluate verified hardware-critical thermal conditions independently of arbitrary threshold offsets.
        // Never infer Critical hardware-health severity solely from user threshold + fixed offset!
        string criticalKey = $"{key}:hwCritical";
        ConditionState criticalState = GetOrCreateConditionLocked(criticalKey);
        if (isVerifiedHardwareCritical)
        {
            if (CanTriggerLocked(criticalState, now))
            {
                criticalState.IsActive = true;
                criticalState.LastTriggeredUtc = now;

                // Mark user-threshold state active at the same timestamp so we don't emit a redundant Warning right beside Critical.
                ConditionState userState = GetOrCreateConditionLocked(key);
                if (exceedsUserThreshold)
                {
                    userState.IsActive = true;
                    userState.LastTriggeredUtc = now;
                }

                double rounded = Math.Round(tempC, 1);
                var parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["device"] = deviceLabel };
                if (hasTemperature)
                    parameters["value"] = rounded.ToString("0.0", CultureInfo.InvariantCulture);

                string criticalMessageKey;
                string criticalMessage;
                if (isNvmeThreshold)
                {
                    criticalMessageKey = hasTemperature ? "notif.nvmeTemperature.measured" : "notif.nvmeTemperature.controller";
                    criticalMessage = $"{deviceLabel}: the NVMe controller reports a temperature threshold condition."
                        + (hasTemperature ? $" Measured temperature: {rounded:0.0} °C." : "");
                }
                else
                {
                    string limitDetail = exceedsVerifiedDeviceLimit
                        ? $"{Math.Round(verifiedCriticalLimitC!.Value, 1):0.0} °C ({verifiedCriticalLimitSource ?? "device-reported thermal limit"})"
                        : (deviceReportedCriticalReason ?? "verified device thermal warning");
                    parameters["limit"] = limitDetail;
                    criticalMessageKey = "notif.thermalHardwareCritical.message";
                    criticalMessage = $"{deviceLabel} reached {rounded:0.0} °C and triggered a verified device thermal condition: {limitDetail}.";
                }

                AddNotificationLocked(
                    notificationKey: criticalKey,
                    titleKey: "notif.thermalHardwareCritical.title",
                    messageKey: criticalMessageKey,
                    parameters: parameters,
                    category: NotificationCategory.Thermal,
                    severity: NotificationSeverity.Critical,
                    title: $"{deviceLabel}: device-reported critical thermal condition",
                    message: criticalMessage,
                    createdAtUtc: now,
                    recordActivity: true);
                changed = true;
            }
        }
        else if (criticalState.IsActive)
        {
            bool belowVerifiedLimitHysteresis = !hasVerifiedLimit || tempC <= verifiedCriticalLimitC!.Value - ThermalHysteresisC;
            if (deviceReportedCriticalThermal == false && belowVerifiedLimitHysteresis)
            {
                criticalState.IsActive = false;
            }
        }

        // User-configured notification threshold: always Warning (never escalated to Critical without verified hardware evidence).
        ConditionState state = GetOrCreateConditionLocked(key);
        if (exceedsUserThreshold && !isVerifiedHardwareCritical)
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
                    severity: NotificationSeverity.Warning,
                    title: fallbackTitle,
                    message: $"{deviceLabel} reached {rounded:0.0} °C (your configured notification threshold: {thresholdC} °C; not a verified hardware safety limit).",
                    createdAtUtc: now,
                    recordActivity: true);
                changed = true;
            }
        }
        else if (hasTemperature && state.IsActive && tempC <= thresholdC - ThermalHysteresisC)
        {
            state.IsActive = false;
        }

        return changed;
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
        bool isControllerCritical = health.Equals("Unhealthy", StringComparison.OrdinalIgnoreCase)
            || health.Equals("Critical", StringComparison.OrdinalIgnoreCase);

        // V-11: Evaluate typed NVMe health evidence directly before generic SMART attribute fallback.
        if (disk.NvmeHealth is NvmeHealthTelemetry nvme)
        {
            if (nvme.CriticalWarningAvailability == MetricAvailabilityState.Available
                && nvme.CriticalWarning.HasValue
                && nvme.CriticalWarning.Value != 0)
            {
                criticalAttrDetail = $"NVMe Critical Warning (0x{nvme.CriticalWarning.Value:X2})";
                isControllerCritical = true;
            }
            else if (nvme.MediaErrorsAvailability == MetricAvailabilityState.Available
                     && nvme.MediaErrors.HasValue
                     && nvme.MediaErrors.Value > 0)
            {
                bool approx = nvme.MediaErrorsIsApproximate || nvme.MediaErrors.Value > NvmeHealthTelemetry.MaxExactDoubleInteger;
                criticalAttrDetail = approx
                    ? $"NVMe Media Errors: ~{nvme.MediaErrors.Value.ToString("G6", CultureInfo.InvariantCulture)} (approximate 128-bit count)"
                    : $"NVMe Media Errors: {nvme.MediaErrors.Value:0}";
                isControllerCritical = true;
            }
            else if (nvme.AvailableSpareAvailability == MetricAvailabilityState.Available
                     && nvme.AvailableSparePercent.HasValue
                     && nvme.AvailableSpareThresholdAvailability == MetricAvailabilityState.Available
                     && nvme.AvailableSpareThresholdPercent.HasValue
                     && nvme.AvailableSparePercent.Value < nvme.AvailableSpareThresholdPercent.Value)
            {
                criticalAttrDetail = $"NVMe Available Spare {nvme.AvailableSparePercent.Value:0}% below controller threshold ({nvme.AvailableSpareThresholdPercent.Value:0}%)";
                isControllerCritical = true;
            }
            else if (nvme.PercentageUsedAvailability == MetricAvailabilityState.Available
                     && nvme.PercentageUsed.HasValue
                     && nvme.PercentageUsed.Value >= 90.0)
            {
                // PercentageUsed is an endurance consumption estimate, never escalated to Critical alone.
                criticalAttrDetail = $"NVMe endurance estimate: {nvme.PercentageUsed.Value:0}% used";
            }
        }

        if (criticalAttrDetail is null && disk.SmartAttributes is not null)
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
                if ((nameLower.Contains("wear", StringComparison.Ordinal) || nameLower.Contains("percentage used", StringComparison.Ordinal))
                    && attr.Value.Value >= 90.0)
                {
                    criticalAttrDetail = $"High endurance/wear estimate ({attr.Value.Value:0}%)";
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

        string statusDetail = healthDegraded && criticalAttrDetail is not null
            ? $"{health}; {criticalAttrDetail}"
            : (criticalAttrDetail ?? health);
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
            severity: isControllerCritical ? NotificationSeverity.Critical : NotificationSeverity.Warning,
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
