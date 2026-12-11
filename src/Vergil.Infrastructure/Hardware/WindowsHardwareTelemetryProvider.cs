using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using Vergil.Core.Contracts;
using Vergil.Core.Privilege;
using Vergil.Core.Telemetry;

namespace Vergil.Infrastructure.Hardware;

/// <summary>
/// Coordinates one-time hardware inventory discovery and isolated 2-second read-only sampling
/// across CPU, Memory, GPU, Storage, Cooling, Battery/Power, Network, and Processes.
/// Defaults to Standard Mode (pure Windows user-mode APIs); optionally merges validated
/// sensor readings from the isolated Vergil.Elevated helper when Advanced Monitoring is explicitly enabled.
/// </summary>
public sealed class WindowsHardwareTelemetryProvider : IHardwareTelemetryProvider
{
    private readonly CpuMonitor _cpuMonitor = new();
    private readonly MemoryMonitor _memoryMonitor = new();
    private readonly GpuMonitor _gpuMonitor = new();
    private readonly StorageMonitor _storageMonitor = new();
    private readonly CoolingMonitor _coolingMonitor = new();
    private readonly BatteryMonitor _batteryMonitor = new();
    private readonly NetworkMonitor _networkMonitor = new();
    private readonly IMonitoringModeController? _modeController;

    private ProcessMonitor? _processMonitor;
    private bool _disposed;

    public WindowsHardwareTelemetryProvider(IMonitoringModeController? modeController = null)
    {
        _modeController = modeController;
    }

    public HardwareInventory DiscoverInventory(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var notes = new List<string>();

        OsInventory os = DiscoverOsInventory();
        CpuInventory cpu = _cpuMonitor.DiscoverInventory();
        MemoryInventory memory = _memoryMonitor.DiscoverInventory();
        BatteryInventory battery = _batteryMonitor.DiscoverInventory();
        var (gpus, isHybridGpu) = _gpuMonitor.DiscoverInventory();
        StorageInventory storage = _storageMonitor.DiscoverInventory();
        IReadOnlyList<NetworkAdapterInfo> network = _networkMonitor.DiscoverInventory();

        _processMonitor = new ProcessMonitor(cpu.LogicalProcessorCount);

        notes.Add("Hardware monitoring runs strictly read-only under standard user privileges (asInvoker) using standard Windows APIs without kernel drivers.");
        if (isHybridGpu)
        {
            notes.Add("Hybrid multi-GPU configuration detected: passive Windows DXGI/PDH monitoring is active to avoid waking an inactive dedicated GPU.");
        }

        return new HardwareInventory(
            DiscoveredAtUtc: DateTimeOffset.UtcNow,
            Os: os,
            Cpu: cpu,
            Memory: memory,
            Gpus: gpus,
            Storage: storage,
            Battery: battery,
            NetworkAdapters: network,
            IsHybridGpuSystem: isHybridGpu,
            DiscoveryNotes: notes);
    }

    public FullMonitoringCycleResult CollectSample(
        HardwareInventory inventory,
        long sampleSequence,
        int samplingIntervalMs,
        TelemetryHistoryTracker historyTracker,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sw = Stopwatch.StartNew();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        int sensorErrorCount = 0;

        // Query isolated Vergil.Elevated helper ONLY when Advanced Monitoring is active and connected.
        AdvancedSensorSnapshotPayload? advanced = null;
        try
        {
            advanced = _modeController?.TrySampleAdvancedSensors();
        }
        catch
        {
            sensorErrorCount++;
        }

        CpuTelemetry cpu = SafeCollect(
            () => _cpuMonitor.Sample(inventory.Cpu, now, advanced, ref sensorErrorCount),
            () => FallbackCpu(inventory.Cpu, now),
            ref sensorErrorCount);

        MemoryTelemetry memory = SafeCollect(
            () => _memoryMonitor.Sample(now, ref sensorErrorCount),
            () => FallbackMemory(now),
            ref sensorErrorCount);

        IReadOnlyList<GpuTelemetry> gpus = SafeCollect(
            () => _gpuMonitor.Sample(inventory.Gpus, now, advanced, ref sensorErrorCount),
            () => Array.Empty<GpuTelemetry>(),
            ref sensorErrorCount);

        StorageTelemetry storage = SafeCollect(
            () => _storageMonitor.Sample(inventory.Storage, now, advanced, ref sensorErrorCount),
            () => new StorageTelemetry(Array.Empty<PhysicalDriveTelemetry>(), Array.Empty<LogicalVolumeTelemetry>()),
            ref sensorErrorCount);

        IReadOnlyList<(string ZoneName, double? TempC)> thermalZones = SafeCollect(
            () => _cpuMonitor.SampleAllThermalZones(),
            () => Array.Empty<(string, double?)>(),
            ref sensorErrorCount);

        CoolingTelemetry cooling = SafeCollect(
            () => _coolingMonitor.Sample(now, thermalZones, advanced),
            () => new CoolingTelemetry(Array.Empty<CoolingSensorTelemetry>(), Array.Empty<CoolingSensorTelemetry>(), "Cooling sensor read failed."),
            ref sensorErrorCount);

        var batteryInventory = inventory.Battery;
        BatteryTelemetry battery = SafeCollect(
            () => _batteryMonitor.Sample(inventory.Battery, now, out batteryInventory),
            () => new BatteryTelemetry(
                inventory.Battery.HasBattery, "Unknown", "Unknown",
                TelemetryMetric.Unavailable("battery:0", "battery:charge", "BatteryCharge", "%", now, "BatteryMonitor", MetricAvailabilityState.Error),
                TelemetryMetric.Unavailable("battery:0", "battery:capacity:design", "BatteryCapacity", "mWh", now, "BatteryMonitor", MetricAvailabilityState.Error),
                TelemetryMetric.Unavailable("battery:0", "battery:capacity:full", "BatteryCapacity", "mWh", now, "BatteryMonitor", MetricAvailabilityState.Error),
                TelemetryMetric.Unavailable("battery:0", "battery:wear", "BatteryWear", "%", now, "BatteryMonitor", MetricAvailabilityState.Error),
                TelemetryMetric.Unavailable("battery:0", "battery:cycles", "BatteryCycles", "cycles", now, "BatteryMonitor", MetricAvailabilityState.Error),
                TelemetryMetric.Unavailable("battery:0", "battery:remainingTime", "BatteryRemainingTime", "s", now, "BatteryMonitor", MetricAvailabilityState.Error),
                TelemetryMetric.Unavailable("battery:0", "battery:power", "Power", "W", now, "BatteryMonitor", MetricAvailabilityState.Error),
                PresenceUnknown: !inventory.Battery.HasBattery),
            ref sensorErrorCount);
        inventory = inventory with { Battery = batteryInventory };

        NetworkTelemetry network = SafeCollect(
            () => _networkMonitor.Sample(now, ref sensorErrorCount),
            () => new NetworkTelemetry(null, Array.Empty<NetworkInterfaceTelemetry>()),
            ref sensorErrorCount);

        ProcessTelemetry processes = SafeCollect(
            () => (_processMonitor ??= new ProcessMonitor(inventory.Cpu.LogicalProcessorCount)).Sample(now),
            () => new ProcessTelemetry(now, 0, 0, Array.Empty<ProcessSample>()),
            ref sensorErrorCount);

        var integratedGpus = gpus.Where(g => g.AdapterKind == GpuAdapterKind.Integrated).ToList();
        var dedicatedGpus = gpus.Where(g => g.AdapterKind == GpuAdapterKind.Dedicated).ToList();
        // V-19: Only project role-level summary series when a single unambiguous adapter holds that role;
        // per-adapter series in HistorySamplePoint.GpuTemperaturesByDeviceId always carry every GPU independently.
        GpuTelemetry? integratedGpu = integratedGpus.Count == 1 ? integratedGpus[0] : null;
        GpuTelemetry? dedicatedGpu = dedicatedGpus.Count == 1 ? dedicatedGpus[0] : null;
        GpuTelemetry? primaryGpu = gpus.FirstOrDefault(g => g.Temperature.Availability == MetricAvailabilityState.Available)
            ?? dedicatedGpu
            ?? integratedGpu
            ?? gpus.FirstOrDefault();

        HistorySamplePoint historyPoint = historyTracker.RecordSample(
            timestamp: now,
            cpuTemperature: cpu.Temperature,
            cpuUtilization: cpu.OverallUtilization,
            primaryGpuTemperature: primaryGpu?.Temperature,
            primaryGpuUtilization: primaryGpu?.Utilization,
            memoryUtilization: memory.Utilization,
            integratedGpuTemperature: integratedGpu?.Temperature,
            integratedGpuUtilization: integratedGpu?.Utilization,
            dedicatedGpuTemperature: dedicatedGpu?.Temperature,
            dedicatedGpuUtilization: dedicatedGpu?.Utilization,
            integratedGpuName: integratedGpu?.Name,
            dedicatedGpuName: dedicatedGpu?.Name,
            primaryGpuName: primaryGpu?.Name,
            gpus: gpus);

        double? uptimeSeconds = QuerySystemUptimeSeconds();
        sw.Stop();

        var envelope = new TelemetrySnapshotEnvelope(
            CapturedAtUtc: now,
            SampleSequence: sampleSequence,
            SamplingDurationMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            SamplingIntervalMs: samplingIntervalMs,
            ServiceState: sensorErrorCount > 0 ? MonitoringServiceState.Degraded : MonitoringServiceState.Running,
            SystemUptimeSeconds: uptimeSeconds,
            SensorErrorCount: sensorErrorCount,
            Inventory: inventory,
            Cpu: cpu,
            Memory: memory,
            Gpus: gpus,
            Storage: storage,
            Cooling: cooling,
            Battery: battery,
            Network: network,
            TotalProcessCount: processes.TotalProcessCount,
            InaccessibleProcessCount: processes.InaccessibleProcessCount,
            SessionStartedUtc: historyTracker.SessionStartedUtc,
            HistorySampleCount: historyTracker.Count,
            SessionStats: historyTracker.GetSessionStatsSnapshot(),
            LatestHistoryPoint: historyPoint);

        return new FullMonitoringCycleResult(envelope, processes);
    }

    private static T SafeCollect<T>(Func<T> collect, Func<T> fallback, ref int sensorErrorCount)
    {
        try
        {
            return collect();
        }
        catch
        {
            sensorErrorCount++;
            return fallback();
        }
    }

    private static double? QuerySystemUptimeSeconds()
    {
        try
        {
            ulong ms = NativeMethods.GetTickCount64();
            return ms > 0 ? Math.Round(ms / 1000.0, 0) : null;
        }
        catch
        {
            return null;
        }
    }

    private static OsInventory DiscoverOsInventory()
    {
        string osName = RuntimeInformation.OSDescription;
        string osVersion = Environment.OSVersion.Version.ToString();
        string arch = RuntimeInformation.OSArchitecture.ToString();
        DateTimeOffset? bootUtc = null;

        try
        {
            ulong ms = NativeMethods.GetTickCount64();
            if (ms > 0)
            {
                bootUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(ms);
            }
        }
        catch
        {
            // Optional boot timestamp.
        }

        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Caption, Version FROM Win32_OperatingSystem");
            foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
            {
                using (obj)
                {
                    osName = (obj["Caption"]?.ToString() ?? osName).Trim();
                    osVersion = (obj["Version"]?.ToString() ?? osVersion).Trim();
                    break;
                }
            }
        }
        catch
        {
            // Keep RuntimeInformation fallback.
        }

        return new OsInventory(osName, osVersion, arch, bootUtc);
    }

    private static CpuTelemetry FallbackCpu(CpuInventory cpu, DateTimeOffset ts) =>
        new(
            cpu.DeviceId,
            TelemetryMetric.Unavailable(cpu.DeviceId, "cpu:utilization:total", "Utilization", "%", ts, "CpuMonitor", MetricAvailabilityState.Error, "CPU sampling failed."),
            TelemetryMetric.Unavailable(cpu.DeviceId, "cpu:temperature:primary", "Temperature", "°C", ts, "CpuMonitor", MetricAvailabilityState.Error, "CPU sampling failed."),
            null,
            TelemetryMetric.Unavailable(cpu.DeviceId, "cpu:frequency:average", "Frequency", "MHz", ts, "CpuMonitor", MetricAvailabilityState.Error, "CPU sampling failed."),
            TelemetryMetric.Unavailable(cpu.DeviceId, "cpu:power:package", "Power", "W", ts, "CpuMonitor", MetricAvailabilityState.Error, "CPU sampling failed."),
            TelemetryMetric.Unavailable(cpu.DeviceId, "cpu:thermal:throttling", "ThermalThrottling", "", ts, "CpuMonitor", MetricAvailabilityState.Error, "CPU sampling failed."),
            null,
            Array.Empty<CpuCoreTelemetry>(),
            Array.Empty<CpuLogicalTelemetry>());

    private static MemoryTelemetry FallbackMemory(DateTimeOffset ts) =>
        new(
            "memory:0",
            TelemetryMetric.Unavailable("memory:0", "memory:total", "MemoryCapacity", "GiB", ts, "MemoryMonitor", MetricAvailabilityState.Error, "Memory sampling failed."),
            TelemetryMetric.Unavailable("memory:0", "memory:used", "MemoryUsage", "GiB", ts, "MemoryMonitor", MetricAvailabilityState.Error, "Memory sampling failed."),
            TelemetryMetric.Unavailable("memory:0", "memory:available", "MemoryAvailable", "GiB", ts, "MemoryMonitor", MetricAvailabilityState.Error, "Memory sampling failed."),
            TelemetryMetric.Unavailable("memory:0", "memory:utilization", "Utilization", "%", ts, "MemoryMonitor", MetricAvailabilityState.Error, "Memory sampling failed."));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cpuMonitor.Dispose();
    }
}
