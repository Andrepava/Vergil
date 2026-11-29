using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using Vergil.Core.Telemetry;

namespace Vergil.Infrastructure.Hardware;

/// <summary>
/// Read-only battery and AC power monitor supporting laptops with batteries and desktop PCs without batteries.
/// Uses strictly standard-user Windows APIs: GetSystemPowerStatus, standard Windows Battery Class Driver
/// IOCTLs (IOCTL_BATTERY_QUERY_TAG/INFORMATION/STATUS), and Win32_Battery metadata.
/// </summary>
internal sealed class BatteryMonitor
{
    private const string DeviceId = "battery:0";
    private const string PowerStatusSource = "Windows Power API (GetSystemPowerStatus)";
    private const string BatteryIoctlSource = "Windows Battery Class Driver";
    private const string BatteryWmiSource = "Windows Battery WMI";

    private sealed record BatteryIoctlReading(
        string? Chemistry,
        double? DesignCapacityMWh,
        double? FullChargeCapacityMWh,
        double? RemainingCapacityMWh,
        double? CycleCount,
        double? PowerRateW,
        uint PowerState);

    public BatteryInventory DiscoverInventory()
    {
        bool hasBattery = false;
        if (NativeMethods.GetSystemPowerStatus(out var status))
        {
            // BatteryFlag == 128 means no system battery; 255 means unknown status.
            hasBattery = (status.BatteryFlag & 128) == 0 && status.BatteryFlag != 255;
        }

        string? name = null;
        string? chemistry = null;
        double? designMWh = null;

        if (hasBattery)
        {
            BatteryIoctlReading? ioctl = QueryBatteryIoctl();
            if (ioctl is not null)
            {
                designMWh = ioctl.DesignCapacityMWh;
                chemistry = DecodeIoctlChemistry(ioctl.Chemistry);
            }

            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT Name, Chemistry, DesignCapacity FROM Win32_Battery");
                foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
                {
                    using (obj)
                    {
                        name = obj["Name"]?.ToString()?.Trim();
                        if (string.IsNullOrWhiteSpace(chemistry) && obj["Chemistry"] is ushort chemCode)
                        {
                            string decoded = DecodeWmiChemistry(chemCode);
                            if (decoded != "Unknown")
                            {
                                chemistry = decoded;
                            }
                        }
                        if (!designMWh.HasValue && obj["DesignCapacity"] is uint dc && dc > 0)
                        {
                            designMWh = dc;
                        }
                        break;
                    }
                }
            }
            catch
            {
                // Optional WMI metadata.
            }
        }

        return new BatteryInventory(
            HasBattery: hasBattery,
            DeviceId: hasBattery ? DeviceId : null,
            Name: name,
            Chemistry: chemistry,
            DesignCapacityMWh: designMWh);
    }

    public BatteryTelemetry Sample(BatteryInventory inventory, DateTimeOffset timestamp)
    {
        bool powerOk = NativeMethods.GetSystemPowerStatus(out var status);
        string acStatus = powerOk
            ? status.ACLineStatus switch
            {
                0 => "Disconnected",
                1 => "Connected",
                _ => "Unknown"
            }
            : "Unknown";

        if (!inventory.HasBattery)
        {
            const string desktopReason = "No compatible battery hardware detected (desktop or AC-only system).";
            return new BatteryTelemetry(
                HasBattery: false,
                AcAdapterStatus: acStatus,
                ChargeState: "NotPresent",
                ChargePercent: TelemetryMetric.Unavailable(DeviceId, "battery:charge", "BatteryCharge", "%", timestamp, PowerStatusSource, MetricAvailabilityState.Unsupported, desktopReason),
                DesignCapacity: TelemetryMetric.Unavailable(DeviceId, "battery:capacity:design", "BatteryCapacity", "mWh", timestamp, BatteryIoctlSource, MetricAvailabilityState.Unsupported, desktopReason),
                FullChargeCapacity: TelemetryMetric.Unavailable(DeviceId, "battery:capacity:full", "BatteryCapacity", "mWh", timestamp, BatteryIoctlSource, MetricAvailabilityState.Unsupported, desktopReason),
                BatteryWear: TelemetryMetric.Unavailable(DeviceId, "battery:wear", "BatteryWear", "%", timestamp, BatteryIoctlSource, MetricAvailabilityState.Unsupported, desktopReason),
                ChargeCycles: TelemetryMetric.Unavailable(DeviceId, "battery:cycles", "BatteryCycles", "cycles", timestamp, BatteryIoctlSource, MetricAvailabilityState.Unsupported, desktopReason),
                EstimatedRemainingTime: TelemetryMetric.Unavailable(DeviceId, "battery:remainingTime", "BatteryRemainingTime", "s", timestamp, PowerStatusSource, MetricAvailabilityState.Unsupported, desktopReason),
                PowerRate: TelemetryMetric.Unavailable(DeviceId, "battery:power", "Power", "W", timestamp, BatteryIoctlSource, MetricAvailabilityState.Unsupported, desktopReason));
        }

        BatteryIoctlReading? ioctl = QueryBatteryIoctl();

        double? chargePct = null;
        string chargeSource = PowerStatusSource;
        if (powerOk && status.BatteryLifePercent <= 100)
        {
            chargePct = status.BatteryLifePercent;
        }
        else if (ioctl?.RemainingCapacityMWh is double remMWh && ioctl.FullChargeCapacityMWh is double fullCap && fullCap > 0)
        {
            chargePct = Math.Clamp((remMWh / fullCap) * 100.0, 0.0, 100.0);
            chargeSource = BatteryIoctlSource;
        }

        // Distinguish charge state cleanly from AC adapter state (avoiding duplicated "AC Connected" labels).
        string chargeState = DetermineChargeState(powerOk, status, chargePct, ioctl?.PowerState);

        double? designMWh = ioctl?.DesignCapacityMWh ?? inventory.DesignCapacityMWh ?? QueryRootWmiUInt("BatteryStaticData", "DesignedCapacity");
        double? fullMWh = ioctl?.FullChargeCapacityMWh ?? QueryRootWmiUInt("BatteryFullChargedCapacity", "FullChargedCapacity");
        string capSource = ioctl?.FullChargeCapacityMWh.HasValue == true ? BatteryIoctlSource : BatteryWmiSource;

        double? wearPct = null;
        if (designMWh.HasValue && fullMWh.HasValue && designMWh.Value > 0)
        {
            wearPct = Math.Clamp((1.0 - (fullMWh.Value / designMWh.Value)) * 100.0, 0.0, 100.0);
        }

        // Per Win32 BATTERY_INFORMATION spec, CycleCount == 0 indicates the battery does not report cycle count.
        double? cycles = ioctl?.CycleCount ?? QueryRootWmiUInt("BatteryCycleCount", "CycleCount");

        double? remainingSec = null;
        if (powerOk && status.BatteryLifeTime >= 0)
        {
            remainingSec = status.BatteryLifeTime;
        }

        double? powerW = ioctl?.PowerRateW;
        string powerSource = BatteryIoctlSource;
        if (!powerW.HasValue)
        {
            var (wmiChargeMw, wmiDischargeMw) = QueryRootWmiBatteryRates();
            if (wmiChargeMw.HasValue && wmiChargeMw.Value > 0)
            {
                powerW = wmiChargeMw.Value / 1000.0;
                powerSource = BatteryWmiSource;
            }
            else if (wmiDischargeMw.HasValue && wmiDischargeMw.Value > 0)
            {
                powerW = -(wmiDischargeMw.Value / 1000.0);
                powerSource = BatteryWmiSource;
            }
        }

        return new BatteryTelemetry(
            HasBattery: true,
            AcAdapterStatus: acStatus,
            ChargeState: chargeState,
            ChargePercent: TelemetryMetric.FromReading(DeviceId, "battery:charge", "BatteryCharge", chargePct, "%", timestamp, chargeSource, 0, 100),
            DesignCapacity: TelemetryMetric.FromReading(DeviceId, "battery:capacity:design", "BatteryCapacity", designMWh, "mWh", timestamp, capSource, 1, 1_000_000, MetricAvailabilityState.Unsupported, "Design capacity is not exposed by battery firmware."),
            FullChargeCapacity: TelemetryMetric.FromReading(DeviceId, "battery:capacity:full", "BatteryCapacity", fullMWh, "mWh", timestamp, capSource, 1, 1_000_000, MetricAvailabilityState.Unsupported, "Full charge capacity is not exposed by battery firmware."),
            BatteryWear: TelemetryMetric.FromReading(DeviceId, "battery:wear", "BatteryWear", wearPct, "%", timestamp, capSource, 0, 100, MetricAvailabilityState.Unsupported, "Battery wear requires both design and full charge capacity readings."),
            ChargeCycles: TelemetryMetric.FromReading(DeviceId, "battery:cycles", "BatteryCycles", cycles, "cycles", timestamp, capSource, 1, 100_000, MetricAvailabilityState.Unsupported, "Battery cycle count is not exposed by ACPI firmware."),
            EstimatedRemainingTime: TelemetryMetric.FromReading(DeviceId, "battery:remainingTime", "BatteryRemainingTime", remainingSec, "s", timestamp, PowerStatusSource, 0, 1_000_000, MetricAvailabilityState.TemporarilyUnavailable, "Runtime estimate is only available while discharging."),
            PowerRate: TelemetryMetric.FromReading(DeviceId, "battery:power", "Power", powerW, "W", timestamp, powerSource, -500, 500, MetricAvailabilityState.Unsupported, "Instantaneous battery charge/discharge power is not exposed."));
    }

    internal static string DetermineChargeState(
        bool powerOk,
        NativeMethods.SystemPowerStatus status,
        double? chargePct,
        uint? ioctlPowerState)
    {
        if (ioctlPowerState.HasValue)
        {
            if ((ioctlPowerState.Value & NativeMethods.BatteryCharging) != 0) return "Charging";
            if ((ioctlPowerState.Value & NativeMethods.BatteryDischarging) != 0) return "Discharging";
        }

        if (!powerOk)
        {
            return "Unknown";
        }

        if ((status.BatteryFlag & 8) != 0)
        {
            return "Charging";
        }

        if (status.ACLineStatus == 0)
        {
            return "Discharging";
        }

        if (status.ACLineStatus == 1)
        {
            return chargePct >= 99 ? "Full" : "Not Charging";
        }

        return "Unknown";
    }

    private static BatteryIoctlReading? QueryBatteryIoctl()
    {
        Guid guid = NativeMethods.GuidDevInterfaceBattery;
        IntPtr hDevInfo = NativeMethods.SetupDiGetClassDevs(
            ref guid,
            IntPtr.Zero,
            IntPtr.Zero,
            NativeMethods.DigcfPresent | NativeMethods.DigcfDeviceInterface);

        if (hDevInfo == IntPtr.Zero || hDevInfo == new IntPtr(-1))
        {
            return null;
        }

        try
        {
            var ifData = new NativeMethods.SpDeviceInterfaceData
            {
                CbSize = (uint)Marshal.SizeOf<NativeMethods.SpDeviceInterfaceData>()
            };

            if (!NativeMethods.SetupDiEnumDeviceInterfaces(hDevInfo, IntPtr.Zero, ref guid, 0, ref ifData))
            {
                return null;
            }

            _ = NativeMethods.SetupDiGetDeviceInterfaceDetail(hDevInfo, ref ifData, IntPtr.Zero, 0, out uint reqSize, IntPtr.Zero);
            if (reqSize <= 4)
            {
                return null;
            }

            IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
            try
            {
                Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                if (!NativeMethods.SetupDiGetDeviceInterfaceDetail(hDevInfo, ref ifData, detailBuf, reqSize, out _, IntPtr.Zero))
                {
                    return null;
                }

                string? devicePath = Marshal.PtrToStringUni(IntPtr.Add(detailBuf, 4));
                if (string.IsNullOrWhiteSpace(devicePath))
                {
                    return null;
                }

                IntPtr hBattery = NativeMethods.CreateFile(
                    devicePath,
                    NativeMethods.GenericRead | NativeMethods.GenericWrite,
                    NativeMethods.FileShareRead | NativeMethods.FileShareWrite,
                    IntPtr.Zero,
                    NativeMethods.OpenExisting,
                    NativeMethods.FileAttributeNormal,
                    IntPtr.Zero);

                if (hBattery == IntPtr.Zero || hBattery == new IntPtr(-1))
                {
                    return null;
                }

                try
                {
                    IntPtr pIn = Marshal.AllocHGlobal(64);
                    IntPtr pOut = Marshal.AllocHGlobal(256);
                    try
                    {
                        Marshal.WriteInt32(pIn, 0);
                        if (!NativeMethods.DeviceIoControl(
                                hBattery,
                                NativeMethods.IoctlBatteryQueryTag,
                                pIn,
                                4,
                                pOut,
                                4,
                                out _,
                                IntPtr.Zero))
                        {
                            return null;
                        }

                        uint tag = (uint)Marshal.ReadInt32(pOut);
                        if (tag == 0)
                        {
                            return null;
                        }

                        var bqi = new NativeMethods.BatteryQueryInformation
                        {
                            BatteryTag = tag,
                            InformationLevel = NativeMethods.BatteryInformationLevel
                        };
                        Marshal.StructureToPtr(bqi, pIn, false);

                        double? designMWh = null;
                        double? fullMWh = null;
                        double? cycles = null;
                        string? chem = null;

                        if (NativeMethods.DeviceIoControl(
                                hBattery,
                                NativeMethods.IoctlBatteryQueryInformation,
                                pIn,
                                (uint)Marshal.SizeOf<NativeMethods.BatteryQueryInformation>(),
                                pOut,
                                (uint)Marshal.SizeOf<NativeMethods.BatteryInformation>(),
                                out _,
                                IntPtr.Zero))
                        {
                            var bi = Marshal.PtrToStructure<NativeMethods.BatteryInformation>(pOut);
                            if (bi.DesignedCapacity > 0 && bi.DesignedCapacity != NativeMethods.BatteryUnknownCapacity)
                            {
                                designMWh = bi.DesignedCapacity;
                            }
                            if (bi.FullChargedCapacity > 0 && bi.FullChargedCapacity != NativeMethods.BatteryUnknownCapacity)
                            {
                                fullMWh = bi.FullChargedCapacity;
                            }
                            if (bi.CycleCount > 0)
                            {
                                cycles = bi.CycleCount;
                            }
                            if (bi.Chemistry is not null)
                            {
                                chem = Encoding.ASCII.GetString(bi.Chemistry).TrimEnd('\0', ' ');
                            }
                        }

                        var bws = new NativeMethods.BatteryWaitStatus { BatteryTag = tag };
                        Marshal.StructureToPtr(bws, pIn, false);

                        double? remMWh = null;
                        double? rateW = null;
                        uint powerState = 0;

                        if (NativeMethods.DeviceIoControl(
                                hBattery,
                                NativeMethods.IoctlBatteryQueryStatus,
                                pIn,
                                (uint)Marshal.SizeOf<NativeMethods.BatteryWaitStatus>(),
                                pOut,
                                (uint)Marshal.SizeOf<NativeMethods.BatteryStatus>(),
                                out _,
                                IntPtr.Zero))
                        {
                            var bs = Marshal.PtrToStructure<NativeMethods.BatteryStatus>(pOut);
                            powerState = bs.PowerState;
                            if (bs.Capacity != NativeMethods.BatteryUnknownCapacity)
                            {
                                remMWh = bs.Capacity;
                            }
                            if (bs.Rate != NativeMethods.BatteryUnknownRate)
                            {
                                // Battery class driver reports Rate in milliwatts (positive = charging, negative = discharging, 0 = idle on AC).
                                rateW = bs.Rate / 1000.0;
                            }
                        }

                        return new BatteryIoctlReading(chem, designMWh, fullMWh, remMWh, cycles, rateW, powerState);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(pIn);
                        Marshal.FreeHGlobal(pOut);
                    }
                }
                finally
                {
                    NativeMethods.CloseHandle(hBattery);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(detailBuf);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            NativeMethods.SetupDiDestroyDeviceInfoList(hDevInfo);
        }
    }

    private static double? QueryRootWmiUInt(string className, string propertyName)
    {
        try
        {
            var scope = new ManagementScope(@"\\.\root\WMI");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery($"SELECT {propertyName} FROM {className}"));
            foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
            {
                using (obj)
                {
                    object? raw = obj[propertyName];
                    if (raw is uint u && u > 0) return u;
                    if (raw is int i && i > 0) return i;
                    if (raw is ulong ul && ul > 0) return ul;
                }
            }
        }
        catch
        {
            // Root\WMI battery classes may be unavailable under standard user privileges.
        }
        return null;
    }

    private static (double? ChargeMw, double? DischargeMw) QueryRootWmiBatteryRates()
    {
        try
        {
            var scope = new ManagementScope(@"\\.\root\WMI");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT ChargeRate, DischargeRate FROM BatteryStatus"));
            foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
            {
                using (obj)
                {
                    double? charge = obj["ChargeRate"] is int c && c > 0 ? c : (obj["ChargeRate"] is uint cu && cu > 0 ? cu : null);
                    double? discharge = obj["DischargeRate"] is int d && d > 0 ? d : (obj["DischargeRate"] is uint du && du > 0 ? du : null);
                    return (charge, discharge);
                }
            }
        }
        catch
        {
            // Optional WMI rate.
        }
        return (null, null);
    }

    private static string? DecodeIoctlChemistry(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.ToUpperInvariant() switch
        {
            "LION" => "Lithium-ion",
            "LI-I" => "Lithium-ion",
            "LIP" => "Lithium Polymer",
            "PBAC" => "Lead Acid",
            "NICD" => "Nickel Cadmium",
            "NIMH" => "Nickel Metal Hydride",
            _ => raw
        };
    }

    private static string DecodeWmiChemistry(ushort code) => code switch
    {
        3 => "Lead Acid",
        4 => "Nickel Cadmium",
        5 => "Nickel Metal Hydride",
        6 => "Lithium-ion",
        7 => "Zinc Air",
        8 => "Lithium Polymer",
        _ => "Unknown"
    };
}
