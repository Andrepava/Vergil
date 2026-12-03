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

    internal sealed record BatteryIoctlReading(
        string DeviceId,
        string Name,
        string? Chemistry,
        uint Capabilities,
        bool IsCapacityRelative,
        double? DesignCapacityRaw,
        double? FullChargeCapacityRaw,
        double? RemainingCapacityRaw,
        double? CycleCount,
        double? PowerRateW,
        bool HasUnknownOrUnsupportedRate,
        uint PowerState);

    internal sealed record BatteryObservationFailure(
        string DeviceId,
        string Name,
        string Reason);

    internal sealed record BatteryInterfaceProbeOutcome(
        bool InterfaceExists,
        bool EnumerationError,
        string? EnumerationErrorReason,
        BatteryIoctlReading? Reading,
        string? FailureReason);

    internal sealed record BatteryEnumerationSnapshot(
        int DetectedInterfaceCount,
        bool EnumerationIncomplete,
        string? EnumerationFailureReason,
        IReadOnlyList<BatteryIoctlReading> ObservedDevices,
        IReadOnlyList<BatteryObservationFailure> FailedDevices)
    {
        public bool HasIncompleteCoverage =>
            EnumerationIncomplete
            || FailedDevices.Count > 0
            || DetectedInterfaceCount > ObservedDevices.Count;
    }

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
        bool isRelative = false;
        int batteryCount = 0;

        if (hasBattery)
        {
            BatteryEnumerationSnapshot enumeration = QueryAllBatteryIoctls();
            IReadOnlyList<BatteryIoctlReading> ioctls = enumeration.ObservedDevices;
            batteryCount = Math.Max(enumeration.DetectedInterfaceCount, ioctls.Count + enumeration.FailedDevices.Count);

            if (!enumeration.HasIncompleteCoverage && ioctls.Count == 1)
            {
                var single = ioctls[0];
                isRelative = single.IsCapacityRelative;
                // V-20: Only populate DesignCapacityMWh when BATTERY_CAPACITY_RELATIVE is NOT set!
                designMWh = !single.IsCapacityRelative ? single.DesignCapacityRaw : null;
                chemistry = DecodeIoctlChemistry(single.Chemistry);
            }
            else if (ioctls.Count >= 1)
            {
                isRelative = ioctls.Any(b => b.IsCapacityRelative);
                // R2: Only sum design capacity when enumeration is complete and all detected packs are absolute mWh.
                if (!enumeration.HasIncompleteCoverage && !isRelative && ioctls.All(b => b.DesignCapacityRaw.HasValue))
                {
                    designMWh = ioctls.Sum(b => b.DesignCapacityRaw!.Value);
                }
                chemistry = DecodeIoctlChemistry(ioctls.FirstOrDefault(b => !string.IsNullOrWhiteSpace(b.Chemistry))?.Chemistry);
            }

            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT Name, Chemistry, DesignCapacity FROM Win32_Battery");
                int wmiCount = 0;
                foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
                {
                    using (obj)
                    {
                        wmiCount++;
                        name ??= obj["Name"]?.ToString()?.Trim();
                        if (string.IsNullOrWhiteSpace(chemistry) && obj["Chemistry"] is ushort chemCode)
                        {
                            string decoded = DecodeWmiChemistry(chemCode);
                            if (decoded != "Unknown")
                            {
                                chemistry = decoded;
                            }
                        }
                        if (!designMWh.HasValue && !isRelative && !enumeration.HasIncompleteCoverage && ioctls.Count == 0 && obj["DesignCapacity"] is uint dc && dc > 0)
                        {
                            designMWh = dc;
                        }
                    }
                }
                batteryCount = Math.Max(batteryCount, wmiCount);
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
            DesignCapacityMWh: designMWh,
            IsRelativeCapacity: isRelative,
            BatteryCount: hasBattery ? Math.Max(1, batteryCount) : 0);
    }

    public BatteryTelemetry Sample(BatteryInventory inventory, DateTimeOffset timestamp)
    {
        bool powerOk = NativeMethods.GetSystemPowerStatus(out var status);
        if (!inventory.HasBattery)
        {
            return BuildTelemetry(inventory, powerOk, status, Array.Empty<BatteryIoctlReading>(), timestamp);
        }

        BatteryEnumerationSnapshot enumeration = QueryAllBatteryIoctls();
        double? wmiDesign = null;
        double? wmiFull = null;
        double? wmiCycles = null;
        double? wmiRateW = null;

        // Only query fallback root\WMI single-battery classes when zero interfaces were detected and
        // enumeration did not fail on a multi-battery system (never mixing unattributed WMI values with partial IOCTLs).
        if (enumeration.DetectedInterfaceCount == 0
            && !enumeration.HasIncompleteCoverage
            && inventory.BatteryCount <= 1
            && !inventory.IsRelativeCapacity)
        {
            wmiDesign = QueryRootWmiUInt("BatteryStaticData", "DesignedCapacity");
            wmiFull = QueryRootWmiUInt("BatteryFullChargedCapacity", "FullChargedCapacity");
            wmiCycles = QueryRootWmiUInt("BatteryCycleCount", "CycleCount");
            var (wmiChargeMw, wmiDischargeMw) = QueryRootWmiBatteryRates();
            if (wmiChargeMw.HasValue && wmiChargeMw.Value > 0)
            {
                wmiRateW = wmiChargeMw.Value / 1000.0;
            }
            else if (wmiDischargeMw.HasValue && wmiDischargeMw.Value > 0)
            {
                wmiRateW = -(wmiDischargeMw.Value / 1000.0);
            }
        }

        return BuildTelemetry(inventory, powerOk, status, enumeration, timestamp, wmiDesign, wmiFull, wmiCycles, wmiRateW);
    }

    internal static BatteryTelemetry BuildTelemetry(
        BatteryInventory inventory,
        bool powerOk,
        NativeMethods.SystemPowerStatus status,
        IReadOnlyList<BatteryIoctlReading> ioctlDevices,
        DateTimeOffset timestamp,
        double? wmiFallbackDesignMWh = null,
        double? wmiFallbackFullMWh = null,
        double? wmiFallbackCycles = null,
        double? wmiFallbackPowerRateW = null) =>
        BuildTelemetry(
            inventory,
            powerOk,
            status,
            new BatteryEnumerationSnapshot(
                DetectedInterfaceCount: ioctlDevices.Count,
                EnumerationIncomplete: false,
                EnumerationFailureReason: null,
                ObservedDevices: ioctlDevices,
                FailedDevices: Array.Empty<BatteryObservationFailure>()),
            timestamp,
            wmiFallbackDesignMWh,
            wmiFallbackFullMWh,
            wmiFallbackCycles,
            wmiFallbackPowerRateW);

    /// <summary>
    /// V-20 &amp; R2: Deterministic battery telemetry builder honoring BATTERY_CAPACITY_RELATIVE, unknown-value sentinels,
    /// compatible-operand ratio calculation, explicit separation of system-wide vs per-battery measurements, and
    /// partial multi-battery observation coverage (never treating a readable subset as the complete battery system).
    /// </summary>
    internal static BatteryTelemetry BuildTelemetry(
        BatteryInventory inventory,
        bool powerOk,
        NativeMethods.SystemPowerStatus status,
        BatteryEnumerationSnapshot enumeration,
        DateTimeOffset timestamp,
        double? wmiFallbackDesignMWh = null,
        double? wmiFallbackFullMWh = null,
        double? wmiFallbackCycles = null,
        double? wmiFallbackPowerRateW = null)
    {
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
                PowerRate: TelemetryMetric.Unavailable(DeviceId, "battery:power", "Power", "W", timestamp, BatteryIoctlSource, MetricAvailabilityState.Unsupported, desktopReason),
                IsRelativeCapacity: false,
                MeasurementLimitationNote: null,
                Devices: Array.Empty<BatteryDeviceTelemetry>(),
                DetectedBatteryCount: 0,
                ObservedBatteryCount: 0,
                HasIncompleteBatteryCoverage: false);
        }

        IReadOnlyList<BatteryIoctlReading> ioctlDevices = enumeration.ObservedDevices;
        int detectedCount = Math.Max(
            Math.Max(enumeration.DetectedInterfaceCount, ioctlDevices.Count + enumeration.FailedDevices.Count),
            inventory.BatteryCount > 1 ? inventory.BatteryCount : 0);
        int observedCount = ioctlDevices.Count;
        bool hasIncompleteCoverage = enumeration.HasIncompleteCoverage
            || (detectedCount > 0 && detectedCount > observedCount);

        // Build per-battery telemetry records preserving individual battery identity, units, compatible ratios,
        // and explicit observation-failure records for any detected pack that could not be queried.
        var deviceTelemetries = new List<BatteryDeviceTelemetry>(ioctlDevices.Count + enumeration.FailedDevices.Count);
        foreach (BatteryIoctlReading dev in ioctlDevices)
        {
            string capUnit = dev.IsCapacityRelative ? "relative" : "mWh";
            double maxCapValid = dev.IsCapacityRelative ? 100_000_000 : 1_000_000;

            double? devChargePct = ComputeCompatibleRatioPercent(
                numerator: dev.RemainingCapacityRaw,
                numeratorUnit: capUnit,
                numeratorDeviceId: dev.DeviceId,
                denominator: dev.FullChargeCapacityRaw,
                denominatorUnit: capUnit,
                denominatorDeviceId: dev.DeviceId,
                isWearRatio: false);

            double? devWearPct = ComputeCompatibleRatioPercent(
                numerator: dev.FullChargeCapacityRaw,
                numeratorUnit: capUnit,
                numeratorDeviceId: dev.DeviceId,
                denominator: dev.DesignCapacityRaw,
                denominatorUnit: capUnit,
                denominatorDeviceId: dev.DeviceId,
                isWearRatio: true);

            string devChargeState = DetermineChargeState(powerOk, status, devChargePct, dev.PowerState);
            string rateMissingReason = dev.IsCapacityRelative
                ? "Battery firmware reports relative capacity units (BATTERY_CAPACITY_RELATIVE); absolute power rate (W) is unsupported."
                : (dev.HasUnknownOrUnsupportedRate
                    ? "Battery firmware reported BATTERY_UNKNOWN_RATE (0x80000000); instantaneous power rate is unavailable."
                    : "Instantaneous battery charge/discharge power is not exposed.");

            var devPowerMetric = dev.IsCapacityRelative || !dev.PowerRateW.HasValue
                ? TelemetryMetric.Unavailable(dev.DeviceId, $"{dev.DeviceId}:power", "Power", "W", timestamp, BatteryIoctlSource, MetricAvailabilityState.Unsupported, rateMissingReason)
                : TelemetryMetric.FromReading(dev.DeviceId, $"{dev.DeviceId}:power", "Power", dev.PowerRateW, "W", timestamp, BatteryIoctlSource, -500, 500, MetricAvailabilityState.Unsupported, rateMissingReason);

            deviceTelemetries.Add(new BatteryDeviceTelemetry(
                DeviceId: dev.DeviceId,
                Name: dev.Name,
                Chemistry: DecodeIoctlChemistry(dev.Chemistry),
                IsRelativeCapacity: dev.IsCapacityRelative,
                CapacityUnit: capUnit,
                ChargeState: devChargeState,
                ChargePercent: TelemetryMetric.FromReading(dev.DeviceId, $"{dev.DeviceId}:charge", "BatteryCharge", devChargePct, "%", timestamp, BatteryIoctlSource, 0, 100, MetricAvailabilityState.Unsupported, "Remaining and full-charge capacities are required to compute per-battery charge percentage."),
                DesignCapacity: TelemetryMetric.FromReading(dev.DeviceId, $"{dev.DeviceId}:capacity:design", "BatteryCapacity", dev.DesignCapacityRaw, capUnit, timestamp, BatteryIoctlSource, 1, maxCapValid, MetricAvailabilityState.Unsupported, "Design capacity is not exposed by battery firmware."),
                FullChargeCapacity: TelemetryMetric.FromReading(dev.DeviceId, $"{dev.DeviceId}:capacity:full", "BatteryCapacity", dev.FullChargeCapacityRaw, capUnit, timestamp, BatteryIoctlSource, 1, maxCapValid, MetricAvailabilityState.Unsupported, "Full charge capacity is not exposed by battery firmware."),
                BatteryWear: TelemetryMetric.FromReading(dev.DeviceId, $"{dev.DeviceId}:wear", "BatteryWear", devWearPct, "%", timestamp, BatteryIoctlSource, 0, 100, MetricAvailabilityState.Unsupported, "Battery wear requires compatible design and full charge capacity readings from the same battery."),
                ChargeCycles: TelemetryMetric.FromReading(dev.DeviceId, $"{dev.DeviceId}:cycles", "BatteryCycles", dev.CycleCount, "cycles", timestamp, BatteryIoctlSource, 1, 100_000, MetricAvailabilityState.Unsupported, "Battery cycle count is not exposed by ACPI firmware."),
                PowerRate: devPowerMetric,
                ObservationFailed: false,
                ObservationFailureReason: null));
        }

        foreach (BatteryObservationFailure failed in enumeration.FailedDevices)
        {
            deviceTelemetries.Add(new BatteryDeviceTelemetry(
                DeviceId: failed.DeviceId,
                Name: failed.Name,
                Chemistry: null,
                IsRelativeCapacity: false,
                CapacityUnit: "mWh",
                ChargeState: "Unavailable",
                ChargePercent: TelemetryMetric.Unavailable(failed.DeviceId, $"{failed.DeviceId}:charge", "BatteryCharge", "%", timestamp, BatteryIoctlSource, MetricAvailabilityState.Error, failed.Reason),
                DesignCapacity: TelemetryMetric.Unavailable(failed.DeviceId, $"{failed.DeviceId}:capacity:design", "BatteryCapacity", "mWh", timestamp, BatteryIoctlSource, MetricAvailabilityState.Error, failed.Reason),
                FullChargeCapacity: TelemetryMetric.Unavailable(failed.DeviceId, $"{failed.DeviceId}:capacity:full", "BatteryCapacity", "mWh", timestamp, BatteryIoctlSource, MetricAvailabilityState.Error, failed.Reason),
                BatteryWear: TelemetryMetric.Unavailable(failed.DeviceId, $"{failed.DeviceId}:wear", "BatteryWear", "%", timestamp, BatteryIoctlSource, MetricAvailabilityState.Error, failed.Reason),
                ChargeCycles: TelemetryMetric.Unavailable(failed.DeviceId, $"{failed.DeviceId}:cycles", "BatteryCycles", "cycles", timestamp, BatteryIoctlSource, MetricAvailabilityState.Error, failed.Reason),
                PowerRate: TelemetryMetric.Unavailable(failed.DeviceId, $"{failed.DeviceId}:power", "Power", "W", timestamp, BatteryIoctlSource, MetricAvailabilityState.Error, failed.Reason),
                ObservationFailed: true,
                ObservationFailureReason: failed.Reason));
        }

        // System-wide status from GetSystemPowerStatus (always preserved independently of individual IOCTL failures).
        double? systemChargePct = null;
        string chargeSource = PowerStatusSource;
        if (powerOk && status.BatteryLifePercent <= 100)
        {
            systemChargePct = status.BatteryLifePercent;
        }
        else if (!hasIncompleteCoverage && observedCount == 1 && deviceTelemetries[0].ChargePercent.Availability == MetricAvailabilityState.Available)
        {
            systemChargePct = deviceTelemetries[0].ChargePercent.Value;
            chargeSource = BatteryIoctlSource;
        }

        double? remainingSec = null;
        if (powerOk && status.BatteryLifeTime >= 0 && unchecked((uint)status.BatteryLifeTime) != NativeMethods.BatteryUnknownTime)
        {
            remainingSec = status.BatteryLifeTime;
        }

        uint? summaryPowerState = (!hasIncompleteCoverage && ioctlDevices.Count == 1) ? ioctlDevices[0].PowerState : null;
        if (ioctlDevices.Count > 1 || (hasIncompleteCoverage && ioctlDevices.Count >= 1))
        {
            if (ioctlDevices.Any(d => (d.PowerState & NativeMethods.BatteryCharging) != 0))
            {
                summaryPowerState = NativeMethods.BatteryCharging;
            }
            else if (ioctlDevices.Any(d => (d.PowerState & NativeMethods.BatteryDischarging) != 0))
            {
                summaryPowerState = NativeMethods.BatteryDischarging;
            }
        }
        string chargeState = DetermineChargeState(powerOk, status, systemChargePct, summaryPowerState);

        bool isRelativeSummary = false;
        string summaryCapUnit = "mWh";
        double? summaryDesign = null;
        double? summaryFull = null;
        double? summaryWear = null;
        double? summaryCycles = null;
        double? summaryPowerW = null;
        string capSource = BatteryIoctlSource;
        string powerSource = BatteryIoctlSource;
        string? limitationNote = null;
        MetricAvailabilityState summaryMissingState = MetricAvailabilityState.Unsupported;
        string capUnavailableReason = "Capacity is not exposed in compatible units by battery firmware.";
        string powerUnavailableReason = "Instantaneous battery charge/discharge power is not exposed.";
        string wearUnavailableReason = "Battery wear requires compatible design and full charge capacity readings.";

        if (hasIncompleteCoverage)
        {
            // R2: Partial multi-battery or incomplete enumeration coverage MUST NEVER emit subset aggregates
            // as if they were complete system-wide capacity, wear, cycle, or power totals.
            isRelativeSummary = ioctlDevices.Any(d => d.IsCapacityRelative);
            summaryCapUnit = isRelativeSummary ? "relative" : "mWh";
            summaryMissingState = MetricAvailabilityState.TemporarilyUnavailable;
            string detail = enumeration.EnumerationFailureReason
                ?? $"Observed {observedCount} of {Math.Max(detectedCount, observedCount + enumeration.FailedDevices.Count)} detected battery pack(s); {enumeration.FailedDevices.Count} pack(s) could not be queried.";
            capUnavailableReason = $"Partial battery observation coverage ({detail}): aggregate system capacity is withheld so an observed subset is not presented as complete.";
            wearUnavailableReason = $"Partial battery observation coverage ({detail}): aggregate system wear is withheld; inspect individual observed packs below.";
            powerUnavailableReason = $"Partial battery observation coverage ({detail}): aggregate system power rate is withheld; inspect individual observed packs below.";
            limitationNote = $"Incomplete battery observation coverage: {detail} System-wide charge and AC status remain active, and successfully observed battery packs are shown individually.";
        }
        else if (observedCount == 1)
        {
            BatteryDeviceTelemetry single = deviceTelemetries[0];
            isRelativeSummary = single.IsRelativeCapacity;
            summaryCapUnit = single.CapacityUnit;
            summaryDesign = single.DesignCapacity.Value;
            summaryFull = single.FullChargeCapacity.Value;
            summaryWear = single.BatteryWear.Value;
            summaryCycles = single.ChargeCycles.Value;
            summaryPowerW = single.PowerRate.Availability == MetricAvailabilityState.Available ? single.PowerRate.Value : null;
            if (single.PowerRate.Availability != MetricAvailabilityState.Available && !string.IsNullOrWhiteSpace(single.PowerRate.Reason))
            {
                powerUnavailableReason = single.PowerRate.Reason;
            }
            if (isRelativeSummary)
            {
                limitationNote = "Battery firmware sets BATTERY_CAPACITY_RELATIVE: capacities are dimensionless relative values (not mWh) and absolute power rate (W) is unsupported. Wear percentage is computed only from compatible relative design and full-charge readings.";
            }
        }
        else if (observedCount > 1)
        {
            var observedTelemetries = deviceTelemetries.Where(d => !d.ObservationFailed).ToList();
            bool anyRelative = observedTelemetries.Any(d => d.IsRelativeCapacity);
            isRelativeSummary = anyRelative;
            bool allAbsoluteWithCapacities = !anyRelative
                && observedTelemetries.All(d =>
                    d.DesignCapacity.Availability == MetricAvailabilityState.Available
                    && d.FullChargeCapacity.Availability == MetricAvailabilityState.Available);

            if (allAbsoluteWithCapacities)
            {
                summaryCapUnit = "mWh";
                summaryDesign = observedTelemetries.Sum(d => d.DesignCapacity.Value!.Value);
                summaryFull = observedTelemetries.Sum(d => d.FullChargeCapacity.Value!.Value);
                summaryWear = ComputeCompatibleRatioPercent(
                    summaryFull, "mWh", "system:aggregate",
                    summaryDesign, "mWh", "system:aggregate",
                    isWearRatio: true);
                limitationNote = $"Multiple batteries detected ({observedTelemetries.Count}); aggregate absolute capacities (mWh) combine compatible packs alongside individual per-battery readings and system-wide power status.";
            }
            else
            {
                summaryCapUnit = anyRelative ? "relative" : "mWh";
                wearUnavailableReason = "Multiple batteries have relative or incomplete capacity measurements; aggregate capacity and wear cannot combine incompatible operands. Inspect individual battery details.";
                limitationNote = $"Multiple batteries detected ({observedTelemetries.Count}) with relative or incomplete capacity metadata; incompatible pack measurements are kept strictly separate while system-wide charge and AC status remain active.";
            }

            if (!anyRelative && observedTelemetries.All(d => d.PowerRate.Availability == MetricAvailabilityState.Available))
            {
                summaryPowerW = Math.Round(observedTelemetries.Sum(d => d.PowerRate.Value!.Value), 3);
            }
            else
            {
                powerUnavailableReason = "Aggregate power rate (W) is unavailable because one or more batteries do not report compatible absolute wattage readings.";
            }
        }
        else
        {
            // Zero IOCTL batteries detected and enumeration was not incomplete: use WMI fallback only for single-battery absolute systems.
            capSource = BatteryWmiSource;
            powerSource = BatteryWmiSource;
            summaryDesign = !inventory.IsRelativeCapacity ? (wmiFallbackDesignMWh ?? inventory.DesignCapacityMWh) : null;
            summaryFull = !inventory.IsRelativeCapacity ? wmiFallbackFullMWh : null;
            summaryWear = ComputeCompatibleRatioPercent(
                summaryFull, "mWh", DeviceId,
                summaryDesign, "mWh", DeviceId,
                isWearRatio: true);
            summaryCycles = wmiFallbackCycles;
            summaryPowerW = wmiFallbackPowerRateW;
            if (inventory.BatteryCount > 1)
            {
                hasIncompleteCoverage = true;
                limitationNote = "Multiple batteries reported, but per-battery IOCTL telemetry was unavailable; displaying system-wide Windows power status only.";
            }
        }

        double maxSummaryCapValid = isRelativeSummary ? 100_000_000 : 1_000_000;

        return new BatteryTelemetry(
            HasBattery: true,
            AcAdapterStatus: acStatus,
            ChargeState: chargeState,
            ChargePercent: TelemetryMetric.FromReading(DeviceId, "battery:charge", "BatteryCharge", systemChargePct, "%", timestamp, chargeSource, 0, 100),
            DesignCapacity: TelemetryMetric.FromReading(DeviceId, "battery:capacity:design", "BatteryCapacity", summaryDesign, summaryCapUnit, timestamp, capSource, 1, maxSummaryCapValid, summaryMissingState, capUnavailableReason),
            FullChargeCapacity: TelemetryMetric.FromReading(DeviceId, "battery:capacity:full", "BatteryCapacity", summaryFull, summaryCapUnit, timestamp, capSource, 1, maxSummaryCapValid, summaryMissingState, capUnavailableReason),
            BatteryWear: TelemetryMetric.FromReading(DeviceId, "battery:wear", "BatteryWear", summaryWear, "%", timestamp, capSource, 0, 100, summaryMissingState, wearUnavailableReason),
            ChargeCycles: TelemetryMetric.FromReading(DeviceId, "battery:cycles", "BatteryCycles", summaryCycles, "cycles", timestamp, capSource, 1, 100_000, summaryMissingState, "Battery cycle count is not exposed by ACPI firmware."),
            EstimatedRemainingTime: TelemetryMetric.FromReading(DeviceId, "battery:remainingTime", "BatteryRemainingTime", remainingSec, "s", timestamp, PowerStatusSource, 0, 1_000_000, MetricAvailabilityState.TemporarilyUnavailable, "Runtime estimate is only available while discharging."),
            PowerRate: isRelativeSummary || !summaryPowerW.HasValue
                ? TelemetryMetric.Unavailable(DeviceId, "battery:power", "Power", "W", timestamp, powerSource, summaryMissingState, powerUnavailableReason)
                : TelemetryMetric.FromReading(DeviceId, "battery:power", "Power", summaryPowerW, "W", timestamp, powerSource, -500, 500, summaryMissingState, powerUnavailableReason),
            IsRelativeCapacity: isRelativeSummary,
            MeasurementLimitationNote: limitationNote,
            Devices: deviceTelemetries,
            DetectedBatteryCount: detectedCount > 0 ? detectedCount : (observedCount > 0 ? observedCount : Math.Max(1, inventory.BatteryCount)),
            ObservedBatteryCount: observedCount,
            HasIncompleteBatteryCoverage: hasIncompleteCoverage);
    }

    /// <summary>
    /// V-20: Computes a percentage ratio (wear or charge) ONLY when numerator and denominator originate from
    /// the same device identity and share identical non-empty physical/relative unit semantics.
    /// </summary>
    internal static double? ComputeCompatibleRatioPercent(
        double? numerator,
        string? numeratorUnit,
        string? numeratorDeviceId,
        double? denominator,
        string? denominatorUnit,
        string? denominatorDeviceId,
        bool isWearRatio)
    {
        if (!numerator.HasValue || !denominator.HasValue
            || !double.IsFinite(numerator.Value) || !double.IsFinite(denominator.Value)
            || numerator.Value < 0 || denominator.Value <= 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(numeratorUnit)
            || string.IsNullOrWhiteSpace(denominatorUnit)
            || !numeratorUnit.Equals(denominatorUnit, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(numeratorDeviceId)
            || string.IsNullOrWhiteSpace(denominatorDeviceId)
            || !numeratorDeviceId.Equals(denominatorDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        double ratio = numerator.Value / denominator.Value;
        double pct = isWearRatio
            ? (1.0 - ratio) * 100.0
            : ratio * 100.0;
        return Math.Round(Math.Clamp(pct, 0.0, 100.0), 2);
    }

    internal static BatteryIoctlReading? ParseIoctlStructures(
        string deviceId,
        string name,
        bool hasInfo,
        NativeMethods.BatteryInformation bi,
        bool hasStatus,
        NativeMethods.BatteryStatus bs)
    {
        if (!hasInfo && !hasStatus)
        {
            return null;
        }

        uint capabilities = hasInfo ? bi.Capabilities : 0u;
        bool isRelative = hasInfo && (capabilities & NativeMethods.BatteryCapacityRelative) != 0;

        double? designRaw = null;
        double? fullRaw = null;
        double? cycles = null;
        string? chem = null;

        if (hasInfo)
        {
            if (bi.DesignedCapacity > 0 && bi.DesignedCapacity != NativeMethods.BatteryUnknownCapacity)
            {
                designRaw = bi.DesignedCapacity;
            }
            if (bi.FullChargedCapacity > 0 && bi.FullChargedCapacity != NativeMethods.BatteryUnknownCapacity)
            {
                fullRaw = bi.FullChargedCapacity;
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

        double? remRaw = null;
        double? rateW = null;
        bool unknownRate = false;
        uint powerState = 0;

        if (hasStatus)
        {
            powerState = bs.PowerState;
            if (bs.Capacity != NativeMethods.BatteryUnknownCapacity)
            {
                remRaw = bs.Capacity;
            }
            if (bs.Rate == NativeMethods.BatteryUnknownRate)
            {
                unknownRate = true;
            }
            else if (!isRelative && hasInfo)
            {
                // Per Microsoft BATTERY_STATUS documentation, Rate is in mW ONLY when BATTERY_CAPACITY_RELATIVE is NOT set.
                rateW = Math.Round(bs.Rate / 1000.0, 3);
            }
            else
            {
                // Capabilities unknown or BATTERY_CAPACITY_RELATIVE set: NEVER interpret Rate as watts!
                unknownRate = true;
            }
        }

        return new BatteryIoctlReading(
            DeviceId: deviceId,
            Name: name,
            Chemistry: chem,
            Capabilities: capabilities,
            IsCapacityRelative: isRelative,
            DesignCapacityRaw: designRaw,
            FullChargeCapacityRaw: fullRaw,
            RemainingCapacityRaw: remRaw,
            CycleCount: cycles,
            PowerRateW: rateW,
            HasUnknownOrUnsupportedRate: unknownRate,
            PowerState: powerState);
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

    /// <summary>
    /// R2: Acquisition-boundary battery enumeration helper. Tracks every detected interface separately
    /// from successfully queried readings so unreadable batteries or truncated enumerations are never
    /// silently dropped or misclassified as a complete single-battery system.
    /// </summary>
    internal static BatteryEnumerationSnapshot CollectBatteryEnumeration(
        Func<uint, BatteryInterfaceProbeOutcome> probeInterface,
        int maxInterfaces = 16)
    {
        var observed = new List<BatteryIoctlReading>();
        var failed = new List<BatteryObservationFailure>();
        int detectedCount = 0;
        bool enumerationIncomplete = false;
        string? enumerationFailureReason = null;

        for (uint memberIndex = 0; memberIndex < (uint)maxInterfaces; memberIndex++)
        {
            BatteryInterfaceProbeOutcome outcome;
            try
            {
                outcome = probeInterface(memberIndex);
            }
            catch (Exception ex)
            {
                enumerationIncomplete = true;
                enumerationFailureReason = $"Battery interface enumeration failed at index {memberIndex}: {ex.Message}";
                break;
            }

            if (outcome.EnumerationError)
            {
                enumerationIncomplete = true;
                enumerationFailureReason = outcome.EnumerationErrorReason ?? $"Battery interface enumeration error at index {memberIndex}.";
                break;
            }

            if (!outcome.InterfaceExists)
            {
                break;
            }

            detectedCount++;
            if (outcome.Reading is not null)
            {
                observed.Add(outcome.Reading);
            }
            else
            {
                failed.Add(new BatteryObservationFailure(
                    DeviceId: $"battery:{memberIndex}",
                    Name: $"Battery #{memberIndex + 1}",
                    Reason: outcome.FailureReason ?? "Battery device interface could not be opened or queried."));
            }
        }

        // Check if additional battery interfaces exist beyond maxInterfaces cap.
        if (!enumerationIncomplete && detectedCount == maxInterfaces)
        {
            try
            {
                var overflow = probeInterface((uint)maxInterfaces);
                if (overflow.InterfaceExists || overflow.EnumerationError)
                {
                    enumerationIncomplete = true;
                    enumerationFailureReason = $"More than {maxInterfaces} battery device interfaces were detected; enumeration was truncated.";
                }
            }
            catch
            {
                enumerationIncomplete = true;
                enumerationFailureReason = $"Unable to confirm end of battery interface enumeration past index {maxInterfaces}.";
            }
        }

        return new BatteryEnumerationSnapshot(
            DetectedInterfaceCount: detectedCount,
            EnumerationIncomplete: enumerationIncomplete,
            EnumerationFailureReason: enumerationFailureReason,
            ObservedDevices: observed,
            FailedDevices: failed);
    }

    private static BatteryEnumerationSnapshot QueryAllBatteryIoctls()
    {
        const int ErrorNoMoreItems = 259;
        Guid guid = NativeMethods.GuidDevInterfaceBattery;
        IntPtr hDevInfo = NativeMethods.SetupDiGetClassDevs(
            ref guid,
            IntPtr.Zero,
            IntPtr.Zero,
            NativeMethods.DigcfPresent | NativeMethods.DigcfDeviceInterface);

        if (hDevInfo == IntPtr.Zero || hDevInfo == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            return new BatteryEnumerationSnapshot(
                DetectedInterfaceCount: 0,
                EnumerationIncomplete: true,
                EnumerationFailureReason: $"SetupDiGetClassDevs failed for battery interface class (Win32 error {err}).",
                ObservedDevices: Array.Empty<BatteryIoctlReading>(),
                FailedDevices: Array.Empty<BatteryObservationFailure>());
        }

        try
        {
            return CollectBatteryEnumeration(memberIndex =>
            {
                var ifData = new NativeMethods.SpDeviceInterfaceData
                {
                    CbSize = (uint)Marshal.SizeOf<NativeMethods.SpDeviceInterfaceData>()
                };

                if (!NativeMethods.SetupDiEnumDeviceInterfaces(hDevInfo, IntPtr.Zero, ref guid, memberIndex, ref ifData))
                {
                    int enumErr = Marshal.GetLastWin32Error();
                    if (enumErr == ErrorNoMoreItems || enumErr == 0)
                    {
                        return new BatteryInterfaceProbeOutcome(false, false, null, null, null);
                    }
                    return new BatteryInterfaceProbeOutcome(false, true, $"SetupDiEnumDeviceInterfaces failed at index {memberIndex} (Win32 error {enumErr}).", null, null);
                }

                _ = NativeMethods.SetupDiGetDeviceInterfaceDetail(hDevInfo, ref ifData, IntPtr.Zero, 0, out uint reqSize, IntPtr.Zero);
                if (reqSize <= 4)
                {
                    return new BatteryInterfaceProbeOutcome(true, false, null, null, "SetupDiGetDeviceInterfaceDetail returned no device path.");
                }

                IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (!NativeMethods.SetupDiGetDeviceInterfaceDetail(hDevInfo, ref ifData, detailBuf, reqSize, out _, IntPtr.Zero))
                    {
                        int detailErr = Marshal.GetLastWin32Error();
                        return new BatteryInterfaceProbeOutcome(true, false, null, null, $"SetupDiGetDeviceInterfaceDetail failed (Win32 error {detailErr}).");
                    }

                    string? devicePath = Marshal.PtrToStringUni(IntPtr.Add(detailBuf, 4));
                    if (string.IsNullOrWhiteSpace(devicePath))
                    {
                        return new BatteryInterfaceProbeOutcome(true, false, null, null, "Battery device interface path was empty.");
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
                        int openErr = Marshal.GetLastWin32Error();
                        return new BatteryInterfaceProbeOutcome(true, false, null, null, $"Unable to open battery device handle (Win32 error {openErr}).");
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
                                int tagErr = Marshal.GetLastWin32Error();
                                return new BatteryInterfaceProbeOutcome(true, false, null, null, $"IOCTL_BATTERY_QUERY_TAG failed (Win32 error {tagErr}).");
                            }

                            uint tag = (uint)Marshal.ReadInt32(pOut);
                            if (tag == 0)
                            {
                                return new BatteryInterfaceProbeOutcome(true, false, null, null, "Battery reported tag 0 (pack absent or not ready).");
                            }

                            var bqi = new NativeMethods.BatteryQueryInformation
                            {
                                BatteryTag = tag,
                                InformationLevel = NativeMethods.BatteryInformationLevel
                            };
                            Marshal.StructureToPtr(bqi, pIn, false);

                            NativeMethods.BatteryInformation bi = default;
                            bool hasInfo = NativeMethods.DeviceIoControl(
                                hBattery,
                                NativeMethods.IoctlBatteryQueryInformation,
                                pIn,
                                (uint)Marshal.SizeOf<NativeMethods.BatteryQueryInformation>(),
                                pOut,
                                (uint)Marshal.SizeOf<NativeMethods.BatteryInformation>(),
                                out _,
                                IntPtr.Zero);
                            if (hasInfo)
                            {
                                bi = Marshal.PtrToStructure<NativeMethods.BatteryInformation>(pOut);
                            }

                            var bws = new NativeMethods.BatteryWaitStatus { BatteryTag = tag };
                            Marshal.StructureToPtr(bws, pIn, false);

                            NativeMethods.BatteryStatus bs = default;
                            bool hasStatus = NativeMethods.DeviceIoControl(
                                hBattery,
                                NativeMethods.IoctlBatteryQueryStatus,
                                pIn,
                                (uint)Marshal.SizeOf<NativeMethods.BatteryWaitStatus>(),
                                pOut,
                                (uint)Marshal.SizeOf<NativeMethods.BatteryStatus>(),
                                out _,
                                IntPtr.Zero);
                            if (hasStatus)
                            {
                                bs = Marshal.PtrToStructure<NativeMethods.BatteryStatus>(pOut);
                            }

                            string devId = $"battery:{memberIndex}";
                            string devName = $"Battery #{memberIndex + 1}";
                            BatteryIoctlReading? parsed = ParseIoctlStructures(devId, devName, hasInfo, bi, hasStatus, bs);
                            if (parsed is null)
                            {
                                return new BatteryInterfaceProbeOutcome(true, false, null, null, "Neither BATTERY_INFORMATION nor BATTERY_STATUS IOCTL succeeded for this battery pack.");
                            }

                            return new BatteryInterfaceProbeOutcome(true, false, null, parsed, null);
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
            });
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
