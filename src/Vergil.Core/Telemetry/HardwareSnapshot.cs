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
    TelemetryMetric FanSpeed,
    string? PnpDeviceId = null,
    string? PciBusId = null,
    string? AdapterUuid = null,
    double? CriticalTemperatureC = null,
    string? CriticalTemperatureSource = null,
    bool HasVerifiedPersistentIdentity = false,
    string? PersistentHardwareId = null);

public sealed record SmartAttributeTelemetry(
    string Id,
    string Name,
    double? Value,
    string Unit,
    string DataSource,
    MetricAvailabilityState Availability,
    string? Reason = null);

public sealed record NvmeHealthTelemetry(
    byte? CriticalWarning,
    MetricAvailabilityState CriticalWarningAvailability,
    double? AvailableSparePercent,
    MetricAvailabilityState AvailableSpareAvailability,
    double? AvailableSpareThresholdPercent,
    MetricAvailabilityState AvailableSpareThresholdAvailability,
    double? PercentageUsed,
    MetricAvailabilityState PercentageUsedAvailability,
    double? MediaErrors,
    MetricAvailabilityState MediaErrorsAvailability,
    string DataSource,
    bool IsPartialCoverage = false,
    string? CoverageNote = null,
    bool MediaErrorsIsApproximate = false)
{
    /// <summary>
    /// Maximum exact integer representable without precision loss in IEEE-754 double (2^53).
    /// Any 128-bit NVMe MediaErrors counter exceeding this bound is explicitly flagged as approximate.
    /// </summary>
    public const ulong MaxExactDoubleInteger = 9_007_199_254_740_992UL;
}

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
    IReadOnlyList<SmartAttributeTelemetry> SmartAttributes,
    NvmeHealthTelemetry? NvmeHealth = null,
    string? WindowsHealthStatus = null,
    bool IsNvme = false);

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
    TelemetryMetric Metric,
    TelemetryMetric? TargetSpeed = null);

public sealed record CoolingTelemetry(
    IReadOnlyList<CoolingSensorTelemetry> Fans,
    IReadOnlyList<CoolingSensorTelemetry> ThermalSensors,
    string? LimitationNote);

public sealed record BatteryDeviceTelemetry(
    string DeviceId,
    string Name,
    string? Chemistry,
    bool IsRelativeCapacity,
    string CapacityUnit,
    string ChargeState,
    TelemetryMetric ChargePercent,
    TelemetryMetric DesignCapacity,
    TelemetryMetric FullChargeCapacity,
    TelemetryMetric BatteryWear,
    TelemetryMetric ChargeCycles,
    TelemetryMetric PowerRate,
    bool ObservationFailed = false,
    string? ObservationFailureReason = null);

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
    TelemetryMetric PowerRate,
    bool IsRelativeCapacity = false,
    string? MeasurementLimitationNote = null,
    IReadOnlyList<BatteryDeviceTelemetry>? Devices = null,
    int DetectedBatteryCount = 0,
    int ObservedBatteryCount = 0,
    bool HasIncompleteBatteryCoverage = false,
    bool PresenceUnknown = false);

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
