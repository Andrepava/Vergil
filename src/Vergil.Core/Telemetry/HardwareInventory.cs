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
    string? MonitoringLimitationNote = null,
    string? PnpDeviceId = null,
    string? PciBusId = null,
    uint? PciVendorId = null,
    uint? PciDeviceId = null,
    uint? PciSubsystemId = null,
    bool HasVerifiedIdentity = false,
    string? PersistentHardwareId = null,
    bool IdentityConflict = false);

/// <summary>
/// Canonical GPU session and verified persistent hardware identity helpers shared across
/// discovery, live sampling, session history, SQLite persistence, and history queries (V-19 / 011D-R2).
/// </summary>
public static class GpuIdentityKey
{
    public static bool TryBuildPersistentHardwareId(
        string? pnpDeviceId,
        string? pciBusId,
        uint? pciVendorId,
        uint? pciDeviceId,
        string? adapterUuid,
        out string persistentHardwareId)
    {
        string pnpSegment = SanitizeSegment(pnpDeviceId);
        if (pnpSegment.Length > 0)
        {
            persistentHardwareId = $"gpu:pnp:{pnpSegment}";
            return true;
        }

        string pciSegment = SanitizeSegment(pciBusId);
        if (pciSegment.Length > 0)
        {
            string pciSuffix = pciVendorId.HasValue && pciDeviceId.HasValue
                ? $":{pciVendorId.Value:x4}_{pciDeviceId.Value:x4}"
                : string.Empty;
            persistentHardwareId = $"gpu:pci:{pciSegment}{pciSuffix}";
            return true;
        }

        string uuidSegment = SanitizeSegment(adapterUuid);
        if (uuidSegment.Length > 0)
        {
            persistentHardwareId = $"gpu:uuid:{uuidSegment}";
            return true;
        }

        persistentHardwareId = string.Empty;
        return false;
    }

    public static IEnumerable<string> IdentityClaims(string? pnp, string? bus, string? uuid = null)
    {
        if (TryBuildPersistentHardwareId(pnp, null, null, null, null, out var pnpKey)) yield return pnpKey;
        if (TryBuildPersistentHardwareId(null, bus, null, null, null, out var busKey)) yield return busKey;
        if (TryBuildPersistentHardwareId(null, null, null, null, uuid, out var uuidKey)) yield return uuidKey;
    }

    public static string BuildSessionHardwareId(string? luid, int fallbackIndex)
    {
        string luidSegment = SanitizeSegment(luid);
        if (luidSegment.Length > 0)
        {
            return $"gpu:session:luid:{luidSegment}";
        }

        return $"gpu:session:idx:{fallbackIndex}";
    }

    public static bool IsVerifiedPersistentHardwareId(string? hardwareId)
    {
        if (string.IsNullOrWhiteSpace(hardwareId))
        {
            return false;
        }

        string normalized = hardwareId.Trim();
        return (normalized.StartsWith("gpu:pnp:", StringComparison.OrdinalIgnoreCase) && normalized.Length > "gpu:pnp:".Length)
            || (normalized.StartsWith("gpu:pci:", StringComparison.OrdinalIgnoreCase) && normalized.Length > "gpu:pci:".Length)
            || (normalized.StartsWith("gpu:uuid:", StringComparison.OrdinalIgnoreCase) && normalized.Length > "gpu:uuid:".Length);
    }

    private static string SanitizeSegment(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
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
    double? DesignCapacityMWh,
    bool IsRelativeCapacity = false,
    int BatteryCount = 0,
    bool PresenceUnknown = false);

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
