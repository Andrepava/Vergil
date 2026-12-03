using Vergil.Core.Telemetry;

namespace Vergil.Core.Persistence;

/// <summary>
/// Extracts strictly validated, fresh, available telemetry metrics from a live snapshot
/// for 30-second SQLite persistence with stable hardware/sensor identifiers and provenance.
/// Never emits unavailable, stale, non-finite, or implausible readings.
/// </summary>
public static class TelemetryPersistenceExtractor
{
    public static readonly TimeSpan DefaultMaxMetricAge = TimeSpan.FromSeconds(15);

    public static IReadOnlyList<PersistedTelemetrySample> ExtractValidatedSamples(
        TelemetrySnapshotEnvelope snapshot,
        TimeSpan? maxMetricAge = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        TimeSpan maxAge = maxMetricAge ?? DefaultMaxMetricAge;
        DateTimeOffset ts = snapshot.CapturedAtUtc;
        var samples = new List<PersistedTelemetrySample>(24);

        // 1. CPU
        string cpuName = snapshot.Inventory.Cpu.Name;
        AddValidTemperature(samples, ts, maxAge, "cpu:0", cpuName, "Cpu", "cpu:temperature:primary", snapshot.Cpu.Temperature, rejectThermalZones: true);
        AddValidMetric(samples, ts, maxAge, "cpu:0", cpuName, "Cpu", "cpu:utilization:total", snapshot.Cpu.OverallUtilization, 0, 100);
        AddValidMetric(samples, ts, maxAge, "cpu:0", cpuName, "Cpu", "cpu:frequency:average", snapshot.Cpu.AverageFrequency, 100, 12000);
        AddValidMetric(samples, ts, maxAge, "cpu:0", cpuName, "Cpu", "cpu:power:package", snapshot.Cpu.PackagePower, TelemetryValidator.MinValidCpuPackagePowerW, TelemetryValidator.MaxValidCpuPackagePowerW);

        // 2. GPUs — V-19 / R1: persist per-adapter SQLite history ONLY when a verified persistent hardware identity
        // (PnP Device Instance ID, PCI Bus+ID, or vendor Adapter UUID) is established.
        // Adapters identified only by session-local LUID, enumeration index, name, or role retain independent
        // live monitoring and in-memory session history without risking false cross-session attribution.
        foreach (GpuTelemetry gpu in snapshot.Gpus)
        {
            GpuDeviceInfo? inv = snapshot.Inventory.Gpus.FirstOrDefault(g => g.DeviceId.Equals(gpu.DeviceId, StringComparison.OrdinalIgnoreCase));
            if (!TryBuildVerifiedPersistentGpuHardwareId(gpu, inv, out string stableHwId))
            {
                continue;
            }

            string roleLabel = gpu.AdapterKind switch
            {
                GpuAdapterKind.Integrated => "IntegratedGpu",
                GpuAdapterKind.Dedicated => "DedicatedGpu",
                _ => "Gpu"
            };

            AddValidTemperature(samples, ts, maxAge, stableHwId, gpu.Name, roleLabel, TelemetryHistoryTracker.GetGpuAdapterSensorKey(stableHwId, "temperature"), gpu.Temperature, rejectThermalZones: false);
            AddValidMetric(samples, ts, maxAge, stableHwId, gpu.Name, roleLabel, TelemetryHistoryTracker.GetGpuAdapterSensorKey(stableHwId, "utilization"), gpu.Utilization, 0, 100);
            AddValidMetric(samples, ts, maxAge, stableHwId, gpu.Name, roleLabel, TelemetryHistoryTracker.GetGpuAdapterSensorKey(stableHwId, "clock:core"), gpu.CoreFrequency, 1, 10000);
            AddValidMetric(samples, ts, maxAge, stableHwId, gpu.Name, roleLabel, TelemetryHistoryTracker.GetGpuAdapterSensorKey(stableHwId, "power"), gpu.Power, 0.05, 1500);
        }

        // 3. Memory
        AddValidMetric(samples, ts, maxAge, "memory:0", "System Memory", "Memory", "memory:utilization", snapshot.Memory.Utilization, 0, 100);
        AddValidMetric(samples, ts, maxAge, "memory:0", "System Memory", "Memory", "memory:used", snapshot.Memory.UsedMemory, 0, 16384);

        // 4. Storage (per physical drive, including V-11 typed NVMe health evidence)
        foreach (PhysicalDriveTelemetry drive in snapshot.Storage.PhysicalDrives)
        {
            string hwId = $"disk:{drive.DriveIndex}:{SanitizeIdSegment(drive.Model)}";
            AddValidTemperature(samples, ts, maxAge, hwId, drive.Model, "Storage", $"disk:{drive.DriveIndex}:temperature", drive.Temperature, rejectThermalZones: false);
            AddValidMetric(samples, ts, maxAge, hwId, drive.Model, "Storage", $"disk:{drive.DriveIndex}:health:remainingLife", drive.Health, 0, 100);
            AddValidMetric(samples, ts, maxAge, hwId, drive.Model, "Storage", $"disk:{drive.DriveIndex}:io:readRate", drive.ReadRate, 0, 100_000);
            AddValidMetric(samples, ts, maxAge, hwId, drive.Model, "Storage", $"disk:{drive.DriveIndex}:io:writeRate", drive.WriteRate, 0, 100_000);

            if (drive.NvmeHealth is NvmeHealthTelemetry nvme)
            {
                if (nvme.CriticalWarningAvailability == MetricAvailabilityState.Available && nvme.CriticalWarning.HasValue)
                {
                    samples.Add(new PersistedTelemetrySample(
                        ts, hwId, drive.Model, "Storage",
                        $"disk:{drive.DriveIndex}:nvme:criticalWarning", "NvmeCriticalWarning",
                        nvme.CriticalWarning.Value, "flags", nvme.DataSource));
                }
                if (nvme.AvailableSpareAvailability == MetricAvailabilityState.Available && nvme.AvailableSparePercent.HasValue && double.IsFinite(nvme.AvailableSparePercent.Value))
                {
                    samples.Add(new PersistedTelemetrySample(
                        ts, hwId, drive.Model, "Storage",
                        $"disk:{drive.DriveIndex}:nvme:availableSpare", "NvmeAvailableSpare",
                        Math.Round(nvme.AvailableSparePercent.Value, 2), "%", nvme.DataSource));
                }
                if (nvme.AvailableSpareThresholdAvailability == MetricAvailabilityState.Available && nvme.AvailableSpareThresholdPercent.HasValue && double.IsFinite(nvme.AvailableSpareThresholdPercent.Value))
                {
                    samples.Add(new PersistedTelemetrySample(
                        ts, hwId, drive.Model, "Storage",
                        $"disk:{drive.DriveIndex}:nvme:availableSpareThreshold", "NvmeAvailableSpareThreshold",
                        Math.Round(nvme.AvailableSpareThresholdPercent.Value, 2), "%", nvme.DataSource));
                }
                if (nvme.PercentageUsedAvailability == MetricAvailabilityState.Available && nvme.PercentageUsed.HasValue && double.IsFinite(nvme.PercentageUsed.Value) && nvme.PercentageUsed.Value >= 0 && nvme.PercentageUsed.Value <= 255)
                {
                    samples.Add(new PersistedTelemetrySample(
                        ts, hwId, drive.Model, "Storage",
                        $"disk:{drive.DriveIndex}:nvme:percentageUsed", "NvmePercentageUsed",
                        Math.Round(nvme.PercentageUsed.Value, 2), "%", nvme.DataSource));
                }
                if (nvme.MediaErrorsAvailability == MetricAvailabilityState.Available && nvme.MediaErrors.HasValue && double.IsFinite(nvme.MediaErrors.Value) && nvme.MediaErrors.Value >= 0)
                {
                    samples.Add(new PersistedTelemetrySample(
                        ts, hwId, drive.Model, "Storage",
                        $"disk:{drive.DriveIndex}:nvme:mediaErrors", "NvmeMediaErrors",
                        nvme.MediaErrors.Value, "errors", nvme.DataSource));
                }
            }
        }

        // 5. Network (primary active physical interface)
        NetworkInterfaceTelemetry? primaryNet = snapshot.Network.Interfaces
            .FirstOrDefault(n => !string.IsNullOrWhiteSpace(snapshot.Network.PrimaryAdapterId)
                && n.DeviceId.Equals(snapshot.Network.PrimaryAdapterId, StringComparison.OrdinalIgnoreCase))
            ?? snapshot.Network.Interfaces.FirstOrDefault(n => n.IsActive && !n.IsVirtual);
        if (primaryNet is not null)
        {
            string netHwId = $"net:{SanitizeIdSegment(primaryNet.Name)}";
            AddValidMetric(samples, ts, maxAge, netHwId, primaryNet.Name, "Network", "net:primary:downloadRate", primaryNet.DownloadRate, 0, 10_000_000);
            AddValidMetric(samples, ts, maxAge, netHwId, primaryNet.Name, "Network", "net:primary:uploadRate", primaryNet.UploadRate, 0, 10_000_000);
        }

        // 6. Battery (when present)
        if (snapshot.Battery.HasBattery)
        {
            string batName = snapshot.Inventory.Battery.Name ?? "System Battery";
            AddValidMetric(samples, ts, maxAge, "battery:0", batName, "Battery", "battery:charge", snapshot.Battery.ChargePercent, 0, 100);
            AddValidMetric(samples, ts, maxAge, "battery:0", batName, "Battery", "battery:power", snapshot.Battery.PowerRate, -500, 500);
        }

        return samples;
    }

    private static void AddValidTemperature(
        List<PersistedTelemetrySample> target,
        DateTimeOffset sampleTimestamp,
        TimeSpan maxAge,
        string hardwareId,
        string hardwareName,
        string hardwareRole,
        string sensorId,
        TelemetryMetric? metric,
        bool rejectThermalZones)
    {
        if (!TryExtractFreshValue(metric, sampleTimestamp, maxAge, out double val))
        {
            return;
        }

        if (rejectThermalZones && TelemetryValidator.IsUnrelatedThermalZoneSource(metric!.DataSource))
        {
            return;
        }

        if (!TelemetryValidator.IsPlausibleOperatingTemperatureC(val))
        {
            return;
        }

        target.Add(new PersistedTelemetrySample(
            TimestampUtc: sampleTimestamp,
            HardwareId: hardwareId,
            HardwareName: hardwareName,
            HardwareRole: hardwareRole,
            SensorId: sensorId,
            MetricType: metric!.MetricType,
            Value: Math.Round(val, 2),
            Unit: metric.Unit,
            DataSource: metric.DataSource));
    }

    private static void AddValidMetric(
        List<PersistedTelemetrySample> target,
        DateTimeOffset sampleTimestamp,
        TimeSpan maxAge,
        string hardwareId,
        string hardwareName,
        string hardwareRole,
        string sensorId,
        TelemetryMetric? metric,
        double minValid,
        double maxValid)
    {
        if (!TryExtractFreshValue(metric, sampleTimestamp, maxAge, out double val))
        {
            return;
        }

        if (val < minValid || val > maxValid)
        {
            return;
        }

        target.Add(new PersistedTelemetrySample(
            TimestampUtc: sampleTimestamp,
            HardwareId: hardwareId,
            HardwareName: hardwareName,
            HardwareRole: hardwareRole,
            SensorId: sensorId,
            MetricType: metric!.MetricType,
            Value: Math.Round(val, 2),
            Unit: metric.Unit,
            DataSource: metric.DataSource));
    }

    private static bool TryExtractFreshValue(
        TelemetryMetric? metric,
        DateTimeOffset sampleTimestamp,
        TimeSpan maxAge,
        out double value)
    {
        value = 0;
        if (metric is null
            || metric.Availability != MetricAvailabilityState.Available
            || !metric.Value.HasValue
            || !double.IsFinite(metric.Value.Value))
        {
            return false;
        }

        if (sampleTimestamp - metric.Timestamp > maxAge)
        {
            return false;
        }

        value = metric.Value.Value;
        return true;
    }

    /// <summary>
    /// R1 (V-19 / 011D-R2): Returns true ONLY if the GPU carries a verified persistent hardware identity
    /// (PnP Device Instance ID, PCI Bus ID, or vendor Adapter UUID), honoring the canonical persistent key
    /// assigned by the monitoring layer and falling back solely to the shared GpuIdentityKey helper.
    /// Session-local LUIDs, enumeration indices, display names, and adapter roles return false.
    /// </summary>
    public static bool TryBuildVerifiedPersistentGpuHardwareId(
        GpuTelemetry gpu,
        GpuDeviceInfo? inv,
        out string persistentHardwareId)
    {
        // 1. Prefer the canonical persistent hardware identity assigned by GpuMonitor / inventory.
        if (GpuIdentityKey.IsVerifiedPersistentHardwareId(gpu.PersistentHardwareId))
        {
            persistentHardwareId = gpu.PersistentHardwareId!.Trim().ToLowerInvariant();
            return true;
        }

        if (GpuIdentityKey.IsVerifiedPersistentHardwareId(inv?.PersistentHardwareId))
        {
            persistentHardwareId = inv!.PersistentHardwareId!.Trim().ToLowerInvariant();
            return true;
        }

        // 2. Accept an already-canonical verified persistent DeviceId explicitly marked verified.
        if ((gpu.HasVerifiedPersistentIdentity || inv?.HasVerifiedIdentity == true)
            && GpuIdentityKey.IsVerifiedPersistentHardwareId(gpu.DeviceId))
        {
            persistentHardwareId = gpu.DeviceId.Trim().ToLowerInvariant();
            return true;
        }

        // 3. Fallback solely to the shared canonical GpuIdentityKey builder (no independent key formatting).
        return GpuIdentityKey.TryBuildPersistentHardwareId(
            pnpDeviceId: !string.IsNullOrWhiteSpace(gpu.PnpDeviceId) ? gpu.PnpDeviceId : inv?.PnpDeviceId,
            pciBusId: !string.IsNullOrWhiteSpace(gpu.PciBusId) ? gpu.PciBusId : inv?.PciBusId,
            pciVendorId: inv?.PciVendorId,
            pciDeviceId: inv?.PciDeviceId,
            adapterUuid: !string.IsNullOrWhiteSpace(gpu.AdapterUuid) ? gpu.AdapterUuid : null,
            out persistentHardwareId);
    }

    public static bool IsVerifiedPersistentGpuHardwareId(string? hardwareId) =>
        GpuIdentityKey.IsVerifiedPersistentHardwareId(hardwareId);

    private static string SanitizeIdSegment(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return "unknown";
        }

        var chars = input.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '_')
            .ToArray();
        string cleaned = new string(chars);
        while (cleaned.Contains("__", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("__", "_", StringComparison.Ordinal);
        }
        return cleaned.Trim('_');
    }
}
