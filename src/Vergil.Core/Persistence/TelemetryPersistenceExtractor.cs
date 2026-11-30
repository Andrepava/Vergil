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

        // 2. GPUs — explicitly separated by Integrated vs Dedicated role with stable hardware identifiers
        int unknownGpuIndex = 0;
        foreach (GpuTelemetry gpu in snapshot.Gpus)
        {
            GpuDeviceInfo? inv = snapshot.Inventory.Gpus.FirstOrDefault(g => g.DeviceId.Equals(gpu.DeviceId, StringComparison.OrdinalIgnoreCase));
            string vendor = inv?.Vendor ?? "GPU";
            string roleKey = gpu.AdapterKind switch
            {
                GpuAdapterKind.Integrated => "integrated",
                GpuAdapterKind.Dedicated => "dedicated",
                _ => $"gpu{unknownGpuIndex++}"
            };
            string roleLabel = gpu.AdapterKind switch
            {
                GpuAdapterKind.Integrated => "IntegratedGpu",
                GpuAdapterKind.Dedicated => "DedicatedGpu",
                _ => "Gpu"
            };
            string stableHwId = $"gpu:{roleKey}:{SanitizeIdSegment(vendor)}:{SanitizeIdSegment(gpu.Name)}";

            AddValidTemperature(samples, ts, maxAge, stableHwId, gpu.Name, roleLabel, $"gpu:{roleKey}:temperature", gpu.Temperature, rejectThermalZones: false);
            AddValidMetric(samples, ts, maxAge, stableHwId, gpu.Name, roleLabel, $"gpu:{roleKey}:utilization", gpu.Utilization, 0, 100);
            AddValidMetric(samples, ts, maxAge, stableHwId, gpu.Name, roleLabel, $"gpu:{roleKey}:clock:core", gpu.CoreFrequency, 1, 10000);
            AddValidMetric(samples, ts, maxAge, stableHwId, gpu.Name, roleLabel, $"gpu:{roleKey}:power", gpu.Power, 0.05, 1500);
        }

        // 3. Memory
        AddValidMetric(samples, ts, maxAge, "memory:0", "System Memory", "Memory", "memory:utilization", snapshot.Memory.Utilization, 0, 100);
        AddValidMetric(samples, ts, maxAge, "memory:0", "System Memory", "Memory", "memory:used", snapshot.Memory.UsedMemory, 0, 16384);

        // 4. Storage (per physical drive)
        foreach (PhysicalDriveTelemetry drive in snapshot.Storage.PhysicalDrives)
        {
            string hwId = $"disk:{drive.DriveIndex}:{SanitizeIdSegment(drive.Model)}";
            AddValidTemperature(samples, ts, maxAge, hwId, drive.Model, "Storage", $"disk:{drive.DriveIndex}:temperature", drive.Temperature, rejectThermalZones: false);
            AddValidMetric(samples, ts, maxAge, hwId, drive.Model, "Storage", $"disk:{drive.DriveIndex}:health:remainingLife", drive.Health, 0, 100);
            AddValidMetric(samples, ts, maxAge, hwId, drive.Model, "Storage", $"disk:{drive.DriveIndex}:io:readRate", drive.ReadRate, 0, 100_000);
            AddValidMetric(samples, ts, maxAge, hwId, drive.Model, "Storage", $"disk:{drive.DriveIndex}:io:writeRate", drive.WriteRate, 0, 100_000);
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
