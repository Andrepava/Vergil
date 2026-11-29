using System.Management;
using System.Runtime.InteropServices;
using Vergil.Core.Telemetry;

namespace Vergil.Infrastructure.Hardware;

/// <summary>
/// Read-only physical memory inventory and live utilization using GlobalMemoryStatusEx and Win32_PhysicalMemory.
/// </summary>
internal sealed class MemoryMonitor
{
    private const string DeviceId = "memory:0";
    private const string MemoryApiSource = "Windows Memory API (GlobalMemoryStatusEx)";
    private const double BytesPerGiB = 1024.0 * 1024.0 * 1024.0;

    public MemoryInventory DiscoverInventory()
    {
        long totalBytes = 0;
        var status = new NativeMethods.MemoryStatusEx
        {
            Length = (uint)Marshal.SizeOf<NativeMethods.MemoryStatusEx>()
        };
        if (NativeMethods.GlobalMemoryStatusEx(ref status))
        {
            totalBytes = (long)status.TotalPhys;
        }

        int? slotCount = null;
        try
        {
            using var arraySearcher = new ManagementObjectSearcher("SELECT MemoryDevices FROM Win32_PhysicalMemoryArray");
            int totalSlots = 0;
            foreach (ManagementObject obj in arraySearcher.Get().OfType<ManagementObject>())
            {
                using (obj)
                {
                    if (obj["MemoryDevices"] is ushort slots)
                    {
                        totalSlots += slots;
                    }
                }
            }
            if (totalSlots > 0)
            {
                slotCount = totalSlots;
            }
        }
        catch
        {
            // Optional SMBIOS slot count.
        }

        var modules = new List<MemoryModuleInfo>();
        string? limitationNote = null;

        try
        {
            // Deliberately exclude SerialNumber for privacy guardrails.
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceLocator, BankLabel, Manufacturer, Capacity, SMBIOSMemoryType, MemoryType, ConfiguredClockSpeed, Speed, FormFactor FROM Win32_PhysicalMemory");
            foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
            {
                using (obj)
                {
                    string locator = obj["DeviceLocator"]?.ToString()?.Trim() ?? "DIMM";
                    string? bank = obj["BankLabel"]?.ToString()?.Trim();
                    string? manufacturer = obj["Manufacturer"]?.ToString()?.Trim();
                    long capacity = obj["Capacity"] is ulong cap ? (long)cap : 0;

                    uint smbiosType = obj["SMBIOSMemoryType"] is uint st ? st : 0;
                    ushort legacyType = obj["MemoryType"] is ushort lt ? lt : (ushort)0;
                    string memType = DecodeMemoryType(smbiosType, legacyType);

                    int? configuredSpeed = null;
                    if (obj["ConfiguredClockSpeed"] is uint cfgSpeed && cfgSpeed > 0)
                    {
                        configuredSpeed = (int)cfgSpeed;
                    }
                    else if (obj["Speed"] is uint speed && speed > 0)
                    {
                        configuredSpeed = (int)speed;
                    }

                    string speedUnit = GetSpeedUnitForMemoryType(memType);

                    ushort formFactorCode = obj["FormFactor"] is ushort ff ? ff : (ushort)0;
                    string? formFactor = DecodeFormFactor(formFactorCode);

                    modules.Add(new MemoryModuleInfo(
                        DeviceLocator: locator,
                        BankLabel: string.IsNullOrWhiteSpace(bank) ? null : bank,
                        Manufacturer: string.IsNullOrWhiteSpace(manufacturer) ? null : manufacturer,
                        CapacityBytes: capacity,
                        MemoryType: memType,
                        ConfiguredSpeed: configuredSpeed,
                        SpeedUnit: speedUnit,
                        FormFactor: formFactor));
                }
            }
        }
        catch
        {
            limitationNote = "SMBIOS memory module inventory could not be queried through WMI.";
        }

        if (modules.Count == 0 && limitationNote is null)
        {
            limitationNote = "Firmware SMBIOS tables did not report individual memory modules.";
        }

        long installedSum = modules.Where(m => m.CapacityBytes > 0).Sum(m => m.CapacityBytes);
        long? installedPhysicalBytes = installedSum > 0 ? installedSum : null;

        return new MemoryInventory(
            DeviceId: DeviceId,
            TotalPhysicalBytes: totalBytes,
            InstalledPhysicalBytes: installedPhysicalBytes,
            TotalSlotCount: slotCount,
            Modules: modules,
            ModulesLimitationNote: limitationNote);
    }

    public MemoryTelemetry Sample(DateTimeOffset timestamp, ref int sensorErrorCount)
    {
        var status = new NativeMethods.MemoryStatusEx
        {
            Length = (uint)Marshal.SizeOf<NativeMethods.MemoryStatusEx>()
        };

        if (!NativeMethods.GlobalMemoryStatusEx(ref status) || status.TotalPhys == 0)
        {
            sensorErrorCount++;
            return new MemoryTelemetry(
                DeviceId,
                TelemetryMetric.Unavailable(DeviceId, "memory:total", "MemoryCapacity", "GiB", timestamp, MemoryApiSource, MetricAvailabilityState.Error, "GlobalMemoryStatusEx failed."),
                TelemetryMetric.Unavailable(DeviceId, "memory:used", "MemoryUsage", "GiB", timestamp, MemoryApiSource, MetricAvailabilityState.Error, "GlobalMemoryStatusEx failed."),
                TelemetryMetric.Unavailable(DeviceId, "memory:available", "MemoryAvailable", "GiB", timestamp, MemoryApiSource, MetricAvailabilityState.Error, "GlobalMemoryStatusEx failed."),
                TelemetryMetric.Unavailable(DeviceId, "memory:utilization", "Utilization", "%", timestamp, MemoryApiSource, MetricAvailabilityState.Error, "GlobalMemoryStatusEx failed."));
        }

        double totalGiB = status.TotalPhys / BytesPerGiB;
        double availGiB = status.AvailPhys / BytesPerGiB;
        double usedGiB = Math.Max(0, (status.TotalPhys >= status.AvailPhys ? status.TotalPhys - status.AvailPhys : 0) / BytesPerGiB);
        double utilizationPct = Math.Clamp((usedGiB / totalGiB) * 100.0, 0.0, 100.0);

        return new MemoryTelemetry(
            DeviceId: DeviceId,
            TotalMemory: TelemetryMetric.FromReading(DeviceId, "memory:total", "MemoryCapacity", totalGiB, "GiB", timestamp, MemoryApiSource, minValid: 0.1),
            UsedMemory: TelemetryMetric.FromReading(DeviceId, "memory:used", "MemoryUsage", usedGiB, "GiB", timestamp, MemoryApiSource, minValid: 0),
            AvailableMemory: TelemetryMetric.FromReading(DeviceId, "memory:available", "MemoryAvailable", availGiB, "GiB", timestamp, MemoryApiSource, minValid: 0),
            Utilization: TelemetryMetric.FromReading(DeviceId, "memory:utilization", "Utilization", utilizationPct, "%", timestamp, MemoryApiSource, minValid: 0, maxValid: 100));
    }

    internal static string GetSpeedUnitForMemoryType(string? memoryType)
    {
        if (string.IsNullOrWhiteSpace(memoryType))
        {
            return "MHz";
        }

        // SMBIOS reports effective double-data-rate transfer speed in MT/s for DDR/LPDDR memory types.
        return memoryType.Contains("DDR", StringComparison.OrdinalIgnoreCase) ? "MT/s" : "MHz";
    }

    internal static string DecodeMemoryType(uint smbiosType, ushort legacyType) => smbiosType switch
    {
        20 => "DDR",
        21 => "DDR2",
        22 => "DDR2 FB-DIMM",
        24 => "DDR3",
        26 => "DDR4",
        27 => "LPDDR",
        28 => "LPDDR2",
        29 => "LPDDR3",
        30 => "LPDDR4",
        34 => "DDR5",
        35 => "LPDDR5",
        _ => legacyType switch
        {
            20 => "DDR",
            21 => "DDR2",
            24 => "DDR3",
            26 => "DDR4",
            _ => "Unknown"
        }
    };

    private static string? DecodeFormFactor(ushort code) => code switch
    {
        8 => "DIMM",
        12 => "SO-DIMM",
        13 => "SRIMM",
        14 => "SMD",
        15 => "SSMP",
        16 => "QFP",
        23 => "Row of chips (Soldered)",
        _ => null
    };
}
