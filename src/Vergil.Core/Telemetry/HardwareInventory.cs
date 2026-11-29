namespace Vergil.Core.Telemetry;

public enum GpuAdapterKind
{
    Unknown,
    Integrated,
    Dedicated
}

public sealed record CpuCoreMapping(
    int PhysicalCoreIndex,
    IReadOnlyList<int> LogicalProcessorIndices);

public sealed record CpuInventory(
    string DeviceId,
    string Name,
    string Manufacturer,
    string Architecture,
    int PhysicalCoreCount,
    int LogicalProcessorCount,
    double? BaseClockMHz,
    int? L1CacheKB,
    int? L2CacheKB,
    int? L3CacheKB,
    string? SocketDesignation,
    bool? VirtualizationSupported,
    IReadOnlyList<CpuCoreMapping> CoreTopology);

public sealed record MemoryModuleInfo(
    string DeviceLocator,
    string? BankLabel,
    string? Manufacturer,
    long CapacityBytes,
    string MemoryType,
    int? ConfiguredSpeed,
    string SpeedUnit,
    string? FormFactor);

public sealed record MemoryInventory(
    string DeviceId,
    long TotalPhysicalBytes,
    long? InstalledPhysicalBytes,
    int? TotalSlotCount,
    IReadOnlyList<MemoryModuleInfo> Modules,
    string? ModulesLimitationNote = null);

public sealed record GpuDeviceInfo(
    string DeviceId,
    string Name,
    string Vendor,
    GpuAdapterKind AdapterKind,
    string? Luid,
    long? DedicatedVramBytes,
    long? SharedSystemMemoryBytes,
    string? DriverVersion,
    string? DriverDate,
    bool PassiveMonitoringOnly,
    string? MonitoringLimitationNote = null);

public sealed record PhysicalDriveInfo(
    string DeviceId,
    int DriveIndex,
    string Model,
    string MediaType,
    string InterfaceType,
    long? SizeBytes,
    string? BusType);

public sealed record LogicalVolumeInfo(
    string VolumeId,
    string DriveLetter,
    string Label,
    string FileSystem,
    string DriveType,
    long TotalBytes,
    int? PhysicalDriveIndex);

public sealed record StorageInventory(
    IReadOnlyList<PhysicalDriveInfo> PhysicalDrives,
    IReadOnlyList<LogicalVolumeInfo> LogicalVolumes);

public sealed record BatteryInventory(
    bool HasBattery,
    string? DeviceId,
    string? Name,
    string? Chemistry,
    double? DesignCapacityMWh);

public sealed record NetworkAdapterInfo(
    string DeviceId,
    string Name,
    string Description,
    string InterfaceType,
    bool IsVirtual,
    long? LinkSpeedMbps);

public sealed record OsInventory(
    string OsName,
    string OsVersion,
    string Architecture,
    DateTimeOffset? BootTimeUtc);

/// <summary>
/// Relatively static hardware inventory discovered separately from frequent 2-second telemetry sampling.
/// </summary>
public sealed record HardwareInventory(
    DateTimeOffset DiscoveredAtUtc,
    OsInventory Os,
    CpuInventory Cpu,
    MemoryInventory Memory,
    IReadOnlyList<GpuDeviceInfo> Gpus,
    StorageInventory Storage,
    BatteryInventory Battery,
    IReadOnlyList<NetworkAdapterInfo> NetworkAdapters,
    bool IsHybridGpuSystem,
    IReadOnlyList<string> DiscoveryNotes);
