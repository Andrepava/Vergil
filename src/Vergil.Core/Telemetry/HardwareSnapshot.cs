namespace Vergil.Core.Telemetry;

public enum MonitoringServiceState
{
    Initializing,
    Running,
    Degraded,
    Stopped,
    Error
}

public sealed record CpuCoreTelemetry(
    int PhysicalCoreIndex,
    IReadOnlyList<int> LogicalProcessorIndices,
    TelemetryMetric Utilization,
    TelemetryMetric Frequency);

public sealed record CpuLogicalTelemetry(
    int LogicalProcessorIndex,
    int PhysicalCoreIndex,
    TelemetryMetric Utilization,
    TelemetryMetric Frequency);

public sealed record CpuTelemetry(
    string DeviceId,
    TelemetryMetric OverallUtilization,
    TelemetryMetric Temperature,
    string? PrimaryTemperatureSource,
    TelemetryMetric AverageFrequency,
    TelemetryMetric PackagePower,
    TelemetryMetric ThermalThrottling,
    bool? IsThermalThrottling,
    IReadOnlyList<CpuCoreTelemetry> PhysicalCores,
    IReadOnlyList<CpuLogicalTelemetry> LogicalProcessors);

public sealed record MemoryTelemetry(
    string DeviceId,
    TelemetryMetric TotalMemory,
    TelemetryMetric UsedMemory,
    TelemetryMetric AvailableMemory,
    TelemetryMetric Utilization);

public sealed record GpuTelemetry(
    string DeviceId,
    string Name,
    GpuAdapterKind AdapterKind,
    bool PassiveMonitoringOnly,
    string? MonitoringLimitationNote,
    TelemetryMetric Utilization,
    TelemetryMetric Temperature,
    TelemetryMetric HotspotTemperature,
    TelemetryMetric CoreFrequency,
    TelemetryMetric MemoryFrequency,
    TelemetryMetric DedicatedVramUsed,
    TelemetryMetric DedicatedVramTotal,
    TelemetryMetric SharedMemoryUsed,
    TelemetryMetric Power,
    TelemetryMetric FanSpeed);

public sealed record SmartAttributeTelemetry(
    string Id,
    string Name,
    double? Value,
    string Unit,
    string DataSource,
    MetricAvailabilityState Availability,
    string? Reason = null);

public sealed record PhysicalDriveTelemetry(
    string DeviceId,
    int DriveIndex,
    string Model,
    string MediaType,
    TelemetryMetric Temperature,
    TelemetryMetric Health,
    string HealthSummary,
    MetricAvailabilityState SmartAvailability,
    string? SmartAvailabilityReason,
    TelemetryMetric OperatingHours,
    TelemetryMetric ReadRate,
    TelemetryMetric WriteRate,
    TelemetryMetric TotalDataRead,
    TelemetryMetric TotalDataWritten,
    IReadOnlyList<SmartAttributeTelemetry> SmartAttributes);

public sealed record LogicalVolumeTelemetry(
    string VolumeId,
    string DriveLetter,
    string Label,
    string FileSystem,
    int? PhysicalDriveIndex,
    TelemetryMetric TotalCapacity,
    TelemetryMetric UsedSpace,
    TelemetryMetric AvailableSpace,
    TelemetryMetric Utilization);

public sealed record StorageTelemetry(
    IReadOnlyList<PhysicalDriveTelemetry> PhysicalDrives,
    IReadOnlyList<LogicalVolumeTelemetry> LogicalVolumes);

public sealed record CoolingSensorTelemetry(
    string Name,
    string DeviceName,
    TelemetryMetric Metric);

public sealed record CoolingTelemetry(
    IReadOnlyList<CoolingSensorTelemetry> Fans,
    IReadOnlyList<CoolingSensorTelemetry> ThermalSensors,
    string? LimitationNote);

public sealed record BatteryTelemetry(
    bool HasBattery,
    string AcAdapterStatus,
    string ChargeState,
    TelemetryMetric ChargePercent,
    TelemetryMetric DesignCapacity,
    TelemetryMetric FullChargeCapacity,
    TelemetryMetric BatteryWear,
    TelemetryMetric ChargeCycles,
    TelemetryMetric EstimatedRemainingTime,
    TelemetryMetric PowerRate);

public sealed record NetworkInterfaceTelemetry(
    string DeviceId,
    string Name,
    string Description,
    string InterfaceType,
    bool IsVirtual,
    bool HasDefaultRoute,
    string ConnectionStatus,
    bool IsActive,
    long? LinkSpeedMbps,
    TelemetryMetric UploadRate,
    TelemetryMetric DownloadRate,
    TelemetryMetric SessionSent,
    TelemetryMetric SessionReceived);

public sealed record NetworkTelemetry(
    string? PrimaryAdapterId,
    IReadOnlyList<NetworkInterfaceTelemetry> Interfaces);

public sealed record ProcessSample(
    int ProcessId,
    string Name,
    double? CpuPercent,
    MetricAvailabilityState CpuAvailability,
    long? WorkingSetBytes,
    MetricAvailabilityState MemoryAvailability,
    string? Note = null);

public sealed record ProcessTelemetry(
    DateTimeOffset CapturedAtUtc,
    int TotalProcessCount,
    int InaccessibleProcessCount,
    IReadOnlyList<ProcessSample> Processes);

public sealed record TelemetrySnapshotEnvelope(
    DateTimeOffset CapturedAtUtc,
    long SampleSequence,
    double SamplingDurationMs,
    int SamplingIntervalMs,
    MonitoringServiceState ServiceState,
    double? SystemUptimeSeconds,
    int SensorErrorCount,
    HardwareInventory Inventory,
    CpuTelemetry Cpu,
    MemoryTelemetry Memory,
    IReadOnlyList<GpuTelemetry> Gpus,
    StorageTelemetry Storage,
    CoolingTelemetry Cooling,
    BatteryTelemetry Battery,
    NetworkTelemetry Network,
    int TotalProcessCount,
    int InaccessibleProcessCount,
    DateTimeOffset SessionStartedUtc,
    int HistorySampleCount,
    IReadOnlyDictionary<string, MetricSessionStats> SessionStats,
    HistorySamplePoint LatestHistoryPoint);

/// <summary>
/// Internal full sample produced by one monitoring cycle (envelope + cached read-only process snapshot).
/// </summary>
public sealed record FullMonitoringCycleResult(
    TelemetrySnapshotEnvelope Snapshot,
    ProcessTelemetry Processes);
