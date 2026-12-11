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
        uint? PowerState,
        bool UnitsKnown = true,
        string Source = BatteryIoctlSource);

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
        IReadOnlyList<BatteryObservationFailure> FailedDevices,
        bool WmiPopulationUnverified = false,
        bool WmiStaticPopulationComplete = false)
    {
        public bool HasIncompleteCoverage =>
            EnumerationIncomplete || WmiPopulationUnverified
            || FailedDevices.Count > 0
            || DetectedInterfaceCount > ObservedDevices.Count;
    }

    private static readonly BatteryEnumerationSnapshot EmptyEnumeration = new(0, false, null, [], []);
    private static readonly TimeSpan MetadataInterval = TimeSpan.FromSeconds(30);
    private DateTimeOffset _nextUnknownProbe;
    private BatteryMetadata? _metadata;
    private int _knownWin32Count;
    private DateTimeOffset _metadataReadAt;
    private readonly Func<BatteryEnumerationSnapshot> _readInterfaces;
    private readonly Func<BatteryEnumerationSnapshot> _readWmi;
    private readonly Func<(bool Ok, NativeMethods.SystemPowerStatus Status)> _readPower;

    internal sealed record BatteryMetadata(int Count, string? Name, string? Chemistry, double? DesignMWh, bool EnumerationComplete = true);
    private readonly Func<BatteryMetadata> _readMetadata;

    internal BatteryMonitor(Func<(bool, NativeMethods.SystemPowerStatus)>? readPower = null,
        Func<BatteryEnumerationSnapshot>? readInterfaces = null, Func<BatteryEnumerationSnapshot>? readWmi = null,
        Func<BatteryMetadata>? readMetadata = null)
    {
        _readPower = readPower ?? (() => (NativeMethods.GetSystemPowerStatus(out var status), status));
        _readInterfaces = readInterfaces ?? QueryAllBatteryIoctls;
        _readWmi = readWmi ?? ReadWmiBatteries;
        _readMetadata = readMetadata ?? ReadBatteryMetadata;
    }

    private static bool? Presence(bool ok, byte flag) =>
        !ok || flag == 255 ? null : flag == 128 ? false : (flag & ~15) == 0 ? true : null;

    public BatteryInventory DiscoverInventory()
    {
        var (ok, status) = _readPower();
        bool? present = Presence(ok, status.BatteryFlag);
        var now = DateTimeOffset.UtcNow;
        _metadata = null;
        _knownWin32Count = 0;
        _nextUnknownProbe = DateTimeOffset.MinValue;
        return AcquireInventory(present, 0, now, out _);
    }

    private BatteryEnumerationSnapshot ReadPacks()
    {
        var native = _readInterfaces();
        return native.DetectedInterfaceCount == 0 && !native.HasIncompleteCoverage ? _readWmi() : native;
    }

    private BatteryInventory AcquireInventory(bool? presence, int previousCount, DateTimeOffset now,
        out BatteryEnumerationSnapshot enumeration)
    {
        if (presence == false)
        {
            _metadata = null;
            _knownWin32Count = 0;
            _nextUnknownProbe = DateTimeOffset.MinValue;
            enumeration = EmptyEnumeration;
            return new(false, null, null, null, null);
        }

        enumeration = ReadPacks();
        bool refresh = _metadata is null || now - _metadataReadAt >= MetadataInterval;
        if (refresh)
        {
            _metadata = _readMetadata();
            _knownWin32Count = _metadata.EnumerationComplete ? _metadata.Count : Math.Max(_knownWin32Count, _metadata.Count);
            _metadataReadAt = now;
        }
        var metadata = _metadata!;
        var packs = enumeration.ObservedDevices;
        if (packs.Count > 0) presence = true;
        _nextUnknownProbe = presence is null ? now + MetadataInterval : DateTimeOffset.MinValue;
        if (metadata.Count > 0) presence = true;

        // A fresh Win32 census can corroborate the population after a WMI query fails.
        // Between censuses require a completed static-data sweep identifying every observed pack too.
        bool populationCorroborated = metadata.EnumerationComplete && metadata.Count > 0 && metadata.Count == packs.Count
            && (refresh || (packs.Count >= previousCount && enumeration.WmiStaticPopulationComplete));
        if (enumeration.WmiPopulationUnverified && populationCorroborated)
            enumeration = enumeration with { WmiPopulationUnverified = false };

        int count = Math.Max(_knownWin32Count, Math.Max(enumeration.DetectedInterfaceCount,
            packs.Count + enumeration.FailedDevices.Count));
        if (enumeration.HasIncompleteCoverage || (packs.Count == 0 && metadata.Count == 0))
            count = Math.Max(count, previousCount);

        return BuildInventory(presence, count, enumeration, metadata, refresh);
    }

    private static BatteryInventory BuildInventory(bool? presence, int count,
        BatteryEnumerationSnapshot enumeration, BatteryMetadata metadata, bool freshMetadata)
    {
        var packs = enumeration.ObservedDevices;
        bool singleMetadata = metadata.EnumerationComplete && metadata.Count == 1 && count == 1;
        double? design = singleMetadata && (packs.Count == 0 || freshMetadata || !enumeration.HasIncompleteCoverage)
            ? metadata.DesignMWh : null;
        if (packs.Count > 0 && !enumeration.HasIncompleteCoverage && packs.Count == count
            && packs.All(p => p.UnitsKnown && !p.IsCapacityRelative && p.DesignCapacityRaw is > 0 and <= 1_000_000))
            design = packs.Sum(p => p.DesignCapacityRaw!.Value);

        bool relative = packs.Any(p => p.IsCapacityRelative);
        return new BatteryInventory(
            HasBattery: presence == true,
            DeviceId: presence == true ? DeviceId : null,
            Name: singleMetadata ? metadata.Name : null,
            Chemistry: DecodeIoctlChemistry(packs.FirstOrDefault(p => p.Chemistry is not null)?.Chemistry)
                ?? (singleMetadata ? metadata.Chemistry : null),
            DesignCapacityMWh: relative ? null : design,
            IsRelativeCapacity: relative,
            BatteryCount: presence == true ? Math.Max(1, count) : count,
            PresenceUnknown: presence is null);
    }

    private static BatteryMetadata ReadBatteryMetadata()
    {
        int count = 0;
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, Chemistry, DesignCapacity FROM Win32_Battery");
            using var rows = searcher.Get();
            string? name = null, chemistry = null;
            double? design = null;
            foreach (ManagementObject row in rows.OfType<ManagementObject>())
            {
                using (row)
                {
                    count++;
                    name = row["Name"] as string;
                    chemistry = row["Chemistry"] is ushort code ? DecodeWmiChemistry(code) : null;
                    design = row["DesignCapacity"] is uint capacity and > 0 and <= 1_000_000 ? capacity : null;
                }
            }
            return count == 1 ? new(count, name, chemistry, design) : new(count, null, null, null);
        }
        catch (ManagementException) { }
        catch (UnauthorizedAccessException) { }
        catch (COMException) { }
        return new(count, null, null, null, EnumerationComplete: false);
    }

    public BatteryTelemetry Sample(BatteryInventory inventory, DateTimeOffset timestamp, out BatteryInventory current)
    {
        var (ok, status) = _readPower();
        bool? present = Presence(ok, status.BatteryFlag);
        if (present is null && timestamp < _nextUnknownProbe)
        {
            current = inventory.HasBattery || inventory.PresenceUnknown ? inventory : inventory with { PresenceUnknown = true };
            return BuildTelemetry(current, ok, status, EmptyEnumeration, timestamp);
        }

        current = AcquireInventory(present, inventory.BatteryCount, timestamp, out var enumeration);
        return BuildTelemetry(current, ok, status, enumeration, timestamp);
    }

    internal static BatteryTelemetry BuildTelemetry(
        BatteryInventory inventory,
        bool powerOk,
        NativeMethods.SystemPowerStatus status,
        IReadOnlyList<BatteryIoctlReading> ioctlDevices,
        DateTimeOffset timestamp) =>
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
            timestamp);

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
        DateTimeOffset timestamp)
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
            string desktopReason = inventory.PresenceUnknown ? "Battery presence is currently unknown."
                : "No compatible battery hardware detected (desktop or AC-only system).";
            var availability = inventory.PresenceUnknown ? MetricAvailabilityState.TemporarilyUnavailable : MetricAvailabilityState.Unsupported;
            return new BatteryTelemetry(
                HasBattery: false,
                AcAdapterStatus: acStatus,
                ChargeState: inventory.PresenceUnknown ? "Unknown" : "NotPresent",
                ChargePercent: TelemetryMetric.FromReading(DeviceId, "battery:charge", "BatteryCharge",
                    inventory.PresenceUnknown && powerOk && status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : null,
                    "%", timestamp, PowerStatusSource, 0, 100, availability, desktopReason),
                DesignCapacity: TelemetryMetric.Unavailable(DeviceId, "battery:capacity:design", "BatteryCapacity", "mWh", timestamp, BatteryIoctlSource, availability, desktopReason),
                FullChargeCapacity: TelemetryMetric.Unavailable(DeviceId, "battery:capacity:full", "BatteryCapacity", "mWh", timestamp, BatteryIoctlSource, availability, desktopReason),
                BatteryWear: TelemetryMetric.Unavailable(DeviceId, "battery:wear", "BatteryWear", "%", timestamp, BatteryIoctlSource, availability, desktopReason),
                ChargeCycles: TelemetryMetric.Unavailable(DeviceId, "battery:cycles", "BatteryCycles", "cycles", timestamp, BatteryIoctlSource, availability, desktopReason),
                EstimatedRemainingTime: TelemetryMetric.Unavailable(DeviceId, "battery:remainingTime", "BatteryRemainingTime", "s", timestamp, PowerStatusSource, availability, desktopReason),
                PowerRate: TelemetryMetric.Unavailable(DeviceId, "battery:power", "Power", "W", timestamp, BatteryIoctlSource, availability, desktopReason),
                IsRelativeCapacity: false,
                MeasurementLimitationNote: null,
                Devices: Array.Empty<BatteryDeviceTelemetry>(),
                DetectedBatteryCount: 0,
                ObservedBatteryCount: 0,
                HasIncompleteBatteryCoverage: false, PresenceUnknown: inventory.PresenceUnknown);
        }

        IReadOnlyList<BatteryIoctlReading> ioctlDevices = enumeration.ObservedDevices;
        int detectedCount = Math.Max(
            Math.Max(enumeration.DetectedInterfaceCount, ioctlDevices.Count + enumeration.FailedDevices.Count),
            inventory.BatteryCount);
        int observedCount = ioctlDevices.Count;
        bool hasIncompleteCoverage = enumeration.HasIncompleteCoverage
            || (detectedCount > 0 && detectedCount > observedCount);

        // Build per-battery telemetry records preserving individual battery identity, units, compatible ratios,
        // and explicit observation-failure records for any detected pack that could not be queried.
        var deviceTelemetries = new List<BatteryDeviceTelemetry>(ioctlDevices.Count + enumeration.FailedDevices.Count);
        foreach (BatteryIoctlReading dev in ioctlDevices)
        {
            string capUnit = !dev.UnitsKnown ? "unknown" : dev.IsCapacityRelative ? "relative" : "mWh";
            double maxCapValid = !dev.UnitsKnown ? uint.MaxValue - 1d : dev.IsCapacityRelative ? 100_000_000 : 1_000_000;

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

            string devChargeState = PackChargeState(dev.PowerState);
            string rateMissingReason = !dev.UnitsKnown ? "Capacity and rate units are unknown." : dev.IsCapacityRelative
                ? "Battery firmware reports relative capacity units (BATTERY_CAPACITY_RELATIVE); absolute power rate (W) is unsupported."
                : (dev.HasUnknownOrUnsupportedRate
                    ? "The provider did not report a supported instantaneous power rate."
                    : "Instantaneous battery charge/discharge power is not exposed.");

            var devPowerMetric = dev.IsCapacityRelative || !dev.PowerRateW.HasValue
                ? TelemetryMetric.Unavailable(dev.DeviceId, $"{dev.DeviceId}:power", "Power", "W", timestamp, dev.Source, MetricAvailabilityState.Unsupported, rateMissingReason)
                : TelemetryMetric.FromReading(dev.DeviceId, $"{dev.DeviceId}:power", "Power", dev.PowerRateW, "W", timestamp, dev.Source, -500, 500, MetricAvailabilityState.Unsupported, rateMissingReason);

            deviceTelemetries.Add(new BatteryDeviceTelemetry(
                DeviceId: dev.DeviceId,
                Name: dev.Name,
                Chemistry: DecodeIoctlChemistry(dev.Chemistry),
                IsRelativeCapacity: dev.IsCapacityRelative,
                CapacityUnit: capUnit,
                ChargeState: devChargeState,
                ChargePercent: TelemetryMetric.FromReading(dev.DeviceId, $"{dev.DeviceId}:charge", "BatteryCharge", devChargePct, "%", timestamp, dev.Source, 0, 100, MetricAvailabilityState.Unsupported, "Remaining and full-charge capacities are required to compute per-battery charge percentage."),
                DesignCapacity: TelemetryMetric.FromReading(dev.DeviceId, $"{dev.DeviceId}:capacity:design", "BatteryCapacity", dev.DesignCapacityRaw, capUnit, timestamp, dev.Source, 1, maxCapValid, MetricAvailabilityState.Unsupported, "Design capacity is not exposed by battery firmware."),
                FullChargeCapacity: TelemetryMetric.FromReading(dev.DeviceId, $"{dev.DeviceId}:capacity:full", "BatteryCapacity", dev.FullChargeCapacityRaw, capUnit, timestamp, dev.Source, 1, maxCapValid, MetricAvailabilityState.Unsupported, "Full charge capacity is not exposed by battery firmware."),
                BatteryWear: TelemetryMetric.FromReading(dev.DeviceId, $"{dev.DeviceId}:wear", "BatteryWear", devWearPct, "%", timestamp, dev.Source, 0, 100, MetricAvailabilityState.Unsupported, "Battery wear requires compatible design and full charge capacity readings from the same battery."),
                ChargeCycles: TelemetryMetric.FromReading(dev.DeviceId, $"{dev.DeviceId}:cycles", "BatteryCycles", dev.CycleCount, "cycles", timestamp, dev.Source, 1, 100_000, MetricAvailabilityState.Unsupported, "Battery cycle count is not exposed by ACPI firmware."),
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
            chargeSource = deviceTelemetries[0].ChargePercent.DataSource;
        }

        double? remainingSec = null;
        if (powerOk && status.BatteryLifeTime >= 0 && unchecked((uint)status.BatteryLifeTime) != NativeMethods.BatteryUnknownTime)
        {
            remainingSec = status.BatteryLifeTime;
        }

        // A complete set of agreeing pack observations can supply a fallback when Windows
        // does not report a system charge state. A mixed or partial set cannot.
        var packStates = deviceTelemetries.Select(d => d.ChargeState).Distinct().ToArray();
        uint? summaryPowerState = !hasIncompleteCoverage && packStates.Length == 1
            ? ioctlDevices[0].PowerState : null;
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
            if (detectedCount == 1 && inventory.DesignCapacityMWh.HasValue)
            {
                // Refreshed inventory may independently establish a single Win32 battery's design.
                summaryDesign = inventory.DesignCapacityMWh;
                capSource = BatteryWmiSource;
            }
            isRelativeSummary = ioctlDevices.Any(d => d.IsCapacityRelative);
            summaryCapUnit = isRelativeSummary ? "relative" : "mWh";
            summaryMissingState = MetricAvailabilityState.TemporarilyUnavailable;
            string detail = enumeration.EnumerationFailureReason
                ?? (enumeration.WmiPopulationUnverified ? "A battery WMI query failed before pack coverage was established." : null)
                ?? $"Observed {observedCount} of {Math.Max(detectedCount, observedCount + enumeration.FailedDevices.Count)} detected battery pack(s); {enumeration.FailedDevices.Count} pack(s) could not be queried.";
            capUnavailableReason = $"Partial battery observation coverage ({detail}): aggregate system capacity is withheld so an observed subset is not presented as complete.";
            wearUnavailableReason = $"Partial battery observation coverage ({detail}): aggregate system wear is withheld; inspect individual observed packs below.";
            powerUnavailableReason = $"Partial battery observation coverage ({detail}): aggregate system power rate is withheld; inspect individual observed packs below.";
            limitationNote = $"Incomplete battery observation coverage: {detail} System-wide charge and AC status remain active, and successfully observed battery packs are shown individually.";
        }
        else if (observedCount == 1)
        {
            BatteryDeviceTelemetry single = deviceTelemetries[0];
            capSource = single.DesignCapacity.DataSource;
            powerSource = single.PowerRate.DataSource;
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
            capSource = observedTelemetries[0].DesignCapacity.DataSource;
            powerSource = observedTelemetries[0].PowerRate.DataSource;
            bool anyRelative = observedTelemetries.Any(d => d.IsRelativeCapacity);
            isRelativeSummary = anyRelative;
            bool allAbsolute = observedTelemetries.All(d => d.CapacityUnit == "mWh");
            if (allAbsolute)
            {
                if (observedTelemetries.All(d => d.DesignCapacity.Availability == MetricAvailabilityState.Available))
                    summaryDesign = observedTelemetries.Sum(d => d.DesignCapacity.Value!.Value);
                if (observedTelemetries.All(d => d.FullChargeCapacity.Availability == MetricAvailabilityState.Available))
                    summaryFull = observedTelemetries.Sum(d => d.FullChargeCapacity.Value!.Value);
                summaryWear = ComputeCompatibleRatioPercent(summaryFull, "mWh", "system:aggregate",
                    summaryDesign, "mWh", "system:aggregate", isWearRatio: true);
                limitationNote = $"Multiple batteries detected ({observedTelemetries.Count}); totals require a compatible reading from every pack.";
            }
            else
            {
                summaryCapUnit = anyRelative ? "relative" : "unknown";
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
            // Win32_Battery.DesignCapacity has documented mWh units. It is an independent
            // inventory observation and cannot be an operand for wear from another provider.
            capSource = BatteryWmiSource;
            summaryDesign = inventory.DesignCapacityMWh;
            if (inventory.BatteryCount > 1)
            {
                hasIncompleteCoverage = true;
                limitationNote = "Multiple batteries reported, but per-battery IOCTL telemetry was unavailable; displaying system-wide Windows power status only.";
            }
        }

        double maxSummaryCapValid = summaryCapUnit == "unknown" ? uint.MaxValue - 1d : isRelativeSummary ? 100_000_000 : 1_000_000;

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

        double maxCapacity = numeratorUnit == "relative" ? 100_000_000 : 1_000_000;
        if (numeratorUnit is not ("relative" or "mWh") || numerator > maxCapacity || denominator > maxCapacity
            || (isWearRatio && numerator <= 0) || (!isWearRatio && numerator > denominator))
            return null;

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
            uint maxCapacity = isRelative ? 100_000_000u : 1_000_000u;
            if (bi.DesignedCapacity > 0 && bi.DesignedCapacity <= maxCapacity)
            {
                designRaw = bi.DesignedCapacity;
            }
            if (bi.FullChargedCapacity > 0 && bi.FullChargedCapacity <= maxCapacity)
            {
                fullRaw = bi.FullChargedCapacity;
            }
            if (bi.CycleCount is > 0 and < uint.MaxValue)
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
        uint? powerState = null;

        if (hasStatus)
        {
            powerState = bs.PowerState;
            if (hasInfo && bs.Capacity != NativeMethods.BatteryUnknownCapacity)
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
            PowerState: powerState, UnitsKnown: hasInfo);
    }

    private static string PackChargeState(uint? state)
    {
        if (state is null || (state.Value & ~0x0Fu) != 0) return "Unknown";
        return (state.Value & (NativeMethods.BatteryCharging | NativeMethods.BatteryDischarging)) switch
        {
            NativeMethods.BatteryCharging => "Charging",
            NativeMethods.BatteryDischarging => "Discharging",
            0 => "Idle",
            _ => "Unknown"
        };
    }

    internal static string DetermineChargeState(
        bool powerOk,
        NativeMethods.SystemPowerStatus status,
        double? chargePct,
        uint? ioctlPowerState)
    {
        if (Presence(powerOk, status.BatteryFlag) == true)
        {
            if ((status.BatteryFlag & 8) != 0) return "Charging";
            if (status.ACLineStatus == 0) return "Discharging";
            if (status.ACLineStatus == 1) return chargePct >= 99 ? "Full" : "Not Charging";
        }

        return PackChargeState(ioctlPowerState);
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
                                    out uint tagBytes,
                                    IntPtr.Zero) || tagBytes != 4)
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
                                out uint infoBytes,
                                IntPtr.Zero) && infoBytes == Marshal.SizeOf<NativeMethods.BatteryInformation>();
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
                                out uint statusBytes,
                                IntPtr.Zero) && statusBytes == Marshal.SizeOf<NativeMethods.BatteryStatus>();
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

    internal sealed record WmiBatteryRow(string Class, string? Instance, uint? Tag, uint? Capabilities = null,
        uint? Capacity = null, uint? Cycles = null, uint? ChargeRate = null, uint? DischargeRate = null,
        uint? PowerState = null);

    private static BatteryEnumerationSnapshot ReadWmiBatteries()
    {
        var scope = new ManagementScope(@"\\.\root\WMI");
        return ReadWmiBatteries((name, properties) => ReadWmiRows(scope, name, properties));
    }

    internal static BatteryEnumerationSnapshot ReadWmiBatteries(Func<string, string, IEnumerable<WmiBatteryRow>> queryRows)
    {
        var rows = new List<WmiBatteryRow>();
        bool queryFailed = false;
        bool staticQueryComplete = false;
        foreach (var (name, properties) in new[] {
            ("BatteryStaticData", "Capabilities, DesignedCapacity"),
            ("BatteryFullChargedCapacity", "FullChargedCapacity"),
            ("BatteryCycleCount", "CycleCount"),
            ("BatteryStatus", "RemainingCapacity, ChargeRate, DischargeRate, Charging, Discharging")
        })
        {
            int initialCount = rows.Count;
            try
            {
                rows.AddRange(queryRows(name, properties));
                if (name == "BatteryStaticData") staticQueryComplete = true;
            }
            catch (ManagementException ex) when (rows.Count == initialCount
                && ex.ErrorCode is ManagementStatus.InvalidClass or ManagementStatus.NotSupported)
            {
                // An unsupported class supplies no metric. Other classes can still enumerate the packs.
            }
            catch (ManagementException) { queryFailed = true; }
            catch (UnauthorizedAccessException) { queryFailed = true; }
            catch (COMException) { queryFailed = true; }
        }
        return JoinWmiBatteries(rows, queryFailed, staticQueryComplete);
    }

    private static IEnumerable<WmiBatteryRow> ReadWmiRows(ManagementScope scope, string name, string properties)
    {
        using var query = new ManagementObjectSearcher(scope,
            new ObjectQuery($"SELECT InstanceName, Tag, Active, {properties} FROM {name}"));
        using var result = query.Get();
        foreach (ManagementObject row in result.OfType<ManagementObject>())
        {
            using (row)
            {
                if (row["Active"] is false) continue;
                string? id = row["InstanceName"] as string;
                object? Optional(string key)
                {
                    try { return row[key]; }
                    catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.NotFound) { return null; }
                }
                uint? Field(string key) => Optional(key) switch { uint u => u, int i when i >= 0 => (uint)i, _ => null };
                uint? tag = Field("Tag");
                yield return name switch
                {
                    "BatteryStaticData" => new(name, id, tag, Field("Capabilities"), Field("DesignedCapacity")),
                    "BatteryFullChargedCapacity" => new(name, id, tag, Capacity: Field("FullChargedCapacity")),
                    "BatteryCycleCount" => new(name, id, tag, Cycles: Field("CycleCount")),
                    _ => new(name, id, tag, Capacity: Field("RemainingCapacity"), ChargeRate: Field("ChargeRate"),
                        DischargeRate: Field("DischargeRate"), PowerState:
                            WmiPackPowerState(Optional("Charging") as bool?, Optional("Discharging") as bool?))
                };
            }
        }
    }

    internal static uint? WmiPackPowerState(bool? charging, bool? discharging)
    {
        if (charging == true || discharging == true)
            return (charging == true ? NativeMethods.BatteryCharging : 0)
                | (discharging == true ? NativeMethods.BatteryDischarging : 0);
        return charging == false && discharging == false ? 0u : null;
    }

    internal static BatteryEnumerationSnapshot JoinWmiBatteries(IReadOnlyList<WmiBatteryRow> rows,
        bool queryFailed = false, bool staticPopulationComplete = false)
    {
        var packs = new List<BatteryIoctlReading>();
        bool incomplete = rows.Any(r => string.IsNullOrWhiteSpace(r.Instance) || r.Tag is null or 0);
        var groups = rows.Where(r => !string.IsNullOrWhiteSpace(r.Instance))
            .GroupBy(r => r.Instance!, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);
        int count = 0;
        foreach (var group in groups)
        {
            count++;
            if (group.Any(r => r.Tag is null or 0) || group.Select(r => r.Tag).Distinct().Count() != 1)
            {
                incomplete = true;
                continue;
            }
            WmiBatteryRow? Unique(string name)
            {
                var matches = group.Where(r => r.Class == name).ToArray();
                return matches.Length == 1 ? matches[0] : null;
            }
            var info = Unique("BatteryStaticData");
            staticPopulationComplete &= info is not null;
            var status = Unique("BatteryStatus");
            bool known = info?.Capabilities is uint capabilities && capabilities != uint.MaxValue;
            bool relative = known && (info!.Capabilities & NativeMethods.BatteryCapacityRelative) != 0;
            static uint? Capacity(uint? value) => value < uint.MaxValue ? value : null;
            double? watts = null;
            if (known && !relative && status is not null)
            {
                uint? charge = status.ChargeRate, discharge = status.DischargeRate;
                if (charge is > 0 and < int.MaxValue && discharge is null or 0) watts = charge / 1000d;
                if (discharge is > 0 and < int.MaxValue && charge is null or 0) watts = -discharge / 1000d;
                if (charge == 0 && discharge == 0) watts = 0;
            }
            // Instance names and tags remain inside acquisition. Only a display ordinal leaves this method.
            packs.Add(new BatteryIoctlReading($"battery:wmi:{count}", $"Battery #{count}", null,
                info?.Capabilities ?? 0, relative, Capacity(info?.Capacity), Capacity(Unique("BatteryFullChargedCapacity")?.Capacity),
                Capacity(status?.Capacity), Unique("BatteryCycleCount")?.Cycles, watts, !watts.HasValue,
                status?.PowerState, known, BatteryWmiSource));
        }
        return new(count, incomplete, incomplete ? "Battery WMI instance identity was unavailable or inconsistent." : null,
            packs, [], WmiPopulationUnverified: queryFailed, WmiStaticPopulationComplete: staticPopulationComplete);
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
