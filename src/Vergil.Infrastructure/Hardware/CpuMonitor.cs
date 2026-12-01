using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using Vergil.Core.Privilege;
using Vergil.Core.Telemetry;

namespace Vergil.Infrastructure.Hardware;

/// <summary>
/// Read-only CPU discovery and live telemetry using strictly standard-user Windows APIs
/// (GetLogicalProcessorInformationEx, Win32_Processor, NtQuerySystemInformation,
/// CallNtPowerInformation, and auxiliary ACPI Thermal Zone Performance Counters for the Cooling view).
/// Never accesses kernel drivers (PawnIO/WinRing0) and never substitutes unrelated ACPI thermal zones
/// for CPU package temperature.
/// </summary>
internal sealed class CpuMonitor : IDisposable
{
    private const string DeviceId = "cpu:0";
    private const string KernelUtilizationSource = "Windows Kernel (NtQuerySystemInformation)";
    private const string PowerApiSource = "Windows Power API (CallNtPowerInformation)";

    private NativeMethods.SystemProcessorPerformanceInformation[]? _previousPerCpuTimes;
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasOverallBaseline;
    private PerformanceCounter? _processorPerformanceCounter;
    private readonly List<(string ZoneName, PerformanceCounter Counter)> _thermalZoneCounters = new();
    private bool _countersInitialized;

    public CpuInventory DiscoverInventory()
    {
        string name = "Unknown Processor";
        string manufacturer = "Unknown";
        string architecture = RuntimeInformation.ProcessArchitecture.ToString();
        double? baseClockMHz = null;
        string? socket = null;
        bool? virtualization = null;
        int? wmiCores = null;
        int? wmiLogical = null;

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, Manufacturer, MaxClockSpeed, NumberOfCores, NumberOfLogicalProcessors, SocketDesignation, VirtualizationFirmwareEnabled, Architecture FROM Win32_Processor");
            foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
            {
                using (obj)
                {
                    name = (obj["Name"]?.ToString() ?? name).Trim();
                    manufacturer = (obj["Manufacturer"]?.ToString() ?? manufacturer).Trim();
                    socket = obj["SocketDesignation"]?.ToString()?.Trim();
                    if (obj["MaxClockSpeed"] is uint maxClock && maxClock > 0)
                    {
                        baseClockMHz = maxClock;
                    }
                    if (obj["NumberOfCores"] is uint c && c > 0)
                    {
                        wmiCores = (int)c;
                    }
                    if (obj["NumberOfLogicalProcessors"] is uint l && l > 0)
                    {
                        wmiLogical = (int)l;
                    }
                    if (obj["VirtualizationFirmwareEnabled"] is bool virt)
                    {
                        virtualization = virt;
                    }
                    if (obj["Architecture"] is ushort archCode)
                    {
                        architecture = archCode switch
                        {
                            0 => "x86",
                            5 => "ARM",
                            9 => "x64",
                            12 => "ARM64",
                            _ => architecture
                        };
                    }
                    break;
                }
            }
        }
        catch
        {
            // Fall back to Win32 topology APIs if WMI is unavailable.
        }

        var topology = QueryCoreTopology();
        var (l1Kb, l2Kb, l3Kb) = QueryCacheSizesKB();

        int logicalCount = Environment.ProcessorCount;
        if (wmiLogical.HasValue && wmiLogical.Value > 0)
        {
            logicalCount = wmiLogical.Value;
        }

        int physicalCount = topology.Count > 0
            ? topology.Count
            : (wmiCores ?? logicalCount);

        if (topology.Count == 0)
        {
            var fallbackTopology = new List<CpuCoreMapping>(physicalCount);
            int threadsPerCore = Math.Max(1, logicalCount / Math.Max(1, physicalCount));
            for (int c = 0; c < physicalCount; c++)
            {
                var logicals = new List<int>();
                for (int t = 0; t < threadsPerCore && (c * threadsPerCore + t) < logicalCount; t++)
                {
                    logicals.Add(c * threadsPerCore + t);
                }
                fallbackTopology.Add(new CpuCoreMapping(c, logicals));
            }
            topology = fallbackTopology;
        }

        InitializeCounters();

        return new CpuInventory(
            DeviceId: DeviceId,
            Name: name,
            Manufacturer: manufacturer,
            Architecture: architecture,
            PhysicalCoreCount: physicalCount,
            LogicalProcessorCount: logicalCount,
            BaseClockMHz: baseClockMHz,
            L1CacheKB: l1Kb,
            L2CacheKB: l2Kb,
            L3CacheKB: l3Kb,
            SocketDesignation: socket,
            VirtualizationSupported: virtualization,
            CoreTopology: topology);
    }

    public CpuTelemetry Sample(
        CpuInventory inventory,
        DateTimeOffset timestamp,
        AdvancedSensorSnapshotPayload? advanced,
        ref int sensorErrorCount)
    {
        // 1. Per-logical-processor utilization via NtQuerySystemInformation
        double?[] perLogicalUtil = SamplePerLogicalUtilization(inventory.LogicalProcessorCount, ref sensorErrorCount);
        double? overallUtil = SampleOverallUtilization();
        if (!overallUtil.HasValue)
        {
            var validLogicals = perLogicalUtil.Where(v => v.HasValue).Select(v => v!.Value).ToList();
            if (validLogicals.Count > 0)
            {
                overallUtil = validLogicals.Average();
            }
        }

        var overallUtilMetric = TelemetryMetric.FromReading(
            DeviceId,
            "cpu:utilization:total",
            "Utilization",
            overallUtil,
            "%",
            timestamp,
            KernelUtilizationSource,
            minValid: 0,
            maxValid: 100,
            missingState: MetricAvailabilityState.TemporarilyUnavailable,
            missingReason: "Awaiting second kernel time sample for utilization delta.");

        // 2. Operating frequencies via CallNtPowerInformation (+ % Processor Performance scaling when valid)
        // Never duplicate a single global frequency across individual cores as if independently measured.
        var (perLogicalFreq, globalAvgFreq, hasDistinctPerCoreFreq, freqSource) =
            SamplePerLogicalFrequencies(inventory.LogicalProcessorCount, inventory.BaseClockMHz);

        var avgFreqMetric = TelemetryMetric.FromReading(
            DeviceId,
            "cpu:frequency:average",
            "Frequency",
            globalAvgFreq,
            "MHz",
            timestamp,
            freqSource,
            minValid: 100,
            maxValid: 12000,
            missingState: MetricAvailabilityState.Unsupported,
            missingReason: "Operating frequency is unavailable from Windows user-mode power interfaces.");

        // 3. Build physical core and logical processor telemetry using verified topology
        var logicalToPhysical = new Dictionary<int, int>();
        foreach (var core in inventory.CoreTopology)
        {
            foreach (int lp in core.LogicalProcessorIndices)
            {
                logicalToPhysical[lp] = core.PhysicalCoreIndex;
            }
        }

        const string globalOnlyFreqReason =
            "Only a global CPU operating frequency is available from Windows user-mode power APIs; independent per-core clocks are not exposed.";

        var logicalMetrics = new List<CpuLogicalTelemetry>(inventory.LogicalProcessorCount);
        for (int i = 0; i < inventory.LogicalProcessorCount; i++)
        {
            int physIndex = logicalToPhysical.TryGetValue(i, out int p) ? p : i;
            var lpUtil = TelemetryMetric.FromReading(
                DeviceId,
                $"cpu:logical:{i}:utilization",
                "Utilization",
                i < perLogicalUtil.Length ? perLogicalUtil[i] : null,
                "%",
                timestamp,
                KernelUtilizationSource,
                minValid: 0,
                maxValid: 100,
                missingState: MetricAvailabilityState.TemporarilyUnavailable,
                missingReason: "Awaiting kernel time baseline.");

            var lpFreq = hasDistinctPerCoreFreq
                ? TelemetryMetric.FromReading(
                    DeviceId,
                    $"cpu:logical:{i}:frequency",
                    "Frequency",
                    i < perLogicalFreq.Length ? perLogicalFreq[i] : null,
                    "MHz",
                    timestamp,
                    PowerApiSource,
                    minValid: 100,
                    maxValid: 12000,
                    missingState: MetricAvailabilityState.Unsupported,
                    missingReason: globalOnlyFreqReason)
                : TelemetryMetric.Unavailable(
                    DeviceId,
                    $"cpu:logical:{i}:frequency",
                    "Frequency",
                    "MHz",
                    timestamp,
                    PowerApiSource,
                    MetricAvailabilityState.Unsupported,
                    globalOnlyFreqReason);

            logicalMetrics.Add(new CpuLogicalTelemetry(i, physIndex, lpUtil, lpFreq));
        }

        var physicalMetrics = new List<CpuCoreTelemetry>(inventory.CoreTopology.Count);
        foreach (var core in inventory.CoreTopology)
        {
            var coreUtils = core.LogicalProcessorIndices
                .Where(idx => idx >= 0 && idx < perLogicalUtil.Length && perLogicalUtil[idx].HasValue)
                .Select(idx => perLogicalUtil[idx]!.Value)
                .ToList();

            var coreFreqs = hasDistinctPerCoreFreq
                ? core.LogicalProcessorIndices
                    .Where(idx => idx >= 0 && idx < perLogicalFreq.Length && perLogicalFreq[idx].HasValue)
                    .Select(idx => perLogicalFreq[idx]!.Value)
                    .ToList()
                : new List<double>();

            var coreUtilMetric = TelemetryMetric.FromReading(
                DeviceId,
                $"cpu:core:{core.PhysicalCoreIndex}:utilization",
                "Utilization",
                coreUtils.Count > 0 ? coreUtils.Average() : null,
                "%",
                timestamp,
                KernelUtilizationSource,
                minValid: 0,
                maxValid: 100,
                missingState: MetricAvailabilityState.TemporarilyUnavailable,
                missingReason: "Awaiting kernel time baseline.");

            var coreFreqMetric = hasDistinctPerCoreFreq
                ? TelemetryMetric.FromReading(
                    DeviceId,
                    $"cpu:core:{core.PhysicalCoreIndex}:frequency",
                    "Frequency",
                    coreFreqs.Count > 0 ? coreFreqs.Average() : null,
                    "MHz",
                    timestamp,
                    PowerApiSource,
                    minValid: 100,
                    maxValid: 12000,
                    missingState: MetricAvailabilityState.Unsupported,
                    missingReason: globalOnlyFreqReason)
                : TelemetryMetric.Unavailable(
                    DeviceId,
                    $"cpu:core:{core.PhysicalCoreIndex}:frequency",
                    "Frequency",
                    "MHz",
                    timestamp,
                    PowerApiSource,
                    MetricAvailabilityState.Unsupported,
                    globalOnlyFreqReason);

            physicalMetrics.Add(new CpuCoreTelemetry(
                core.PhysicalCoreIndex,
                core.LogicalProcessorIndices,
                coreUtilMetric,
                coreFreqMetric));
        }

        // 4. Primary CPU package temperature:
        // In Standard Mode (advanced == null), CPU package thermal sensors are not exposed by Windows user-mode APIs.
        // In Advanced Mode, readings are accepted ONLY from verified driverless vendor APIs (e.g., Official AMD ADL2 PMLog APU)
        // and strictly validated through TelemetryValidator (rejecting 0.0 °C, non-finite values, and ACPI thermal zones).
        bool isVerifiedDriverlessCpuTemp = advanced is not null
            && !string.IsNullOrWhiteSpace(advanced.CpuTemperatureSource)
            && advanced.CpuTemperatureSource.Contains("AMD ADL2", StringComparison.OrdinalIgnoreCase);
        bool hasVerifiedAdvancedCpuTemp = advanced is not null && (advanced.IsPawnIoAvailable || isVerifiedDriverlessCpuTemp);

        bool isIntelCpu =
            (inventory.Manufacturer?.Contains("Intel", StringComparison.OrdinalIgnoreCase) ?? false)
            || (inventory.Name?.Contains("Intel", StringComparison.OrdinalIgnoreCase) ?? false);

        string cpuTempUnavailableReason = advanced is null
            ? (isIntelCpu
                ? "CPU package temperature requires kernel-level MSR access on Intel processors; VERGIL does not install kernel drivers. ACPI thermal zones are shown separately under Cooling."
                : "Windows user-mode APIs do not expose CPU package temperature. ACPI thermal zones are shown separately under Cooling.")
            : (!hasVerifiedAdvancedCpuTemp
                ? "Advanced Monitoring is active, but no driverless vendor API exposed CPU package temperature on this processor (MSR access requires kernel drivers that VERGIL does not install)."
                : "CPU package thermal sensor did not return a valid operating reading.");

        MetricAvailabilityState cpuUnavailableState = advanced is null && !isIntelCpu
            ? MetricAvailabilityState.AccessDenied
            : MetricAvailabilityState.Unsupported;

        TelemetryMetric tempMetric = TelemetryValidator.ValidateCpuTemperature(
            deviceId: DeviceId,
            sensorId: "cpu:temperature:primary",
            rawTempC: hasVerifiedAdvancedCpuTemp ? advanced!.CpuTemperatureC : null,
            timestamp: timestamp,
            dataSource: hasVerifiedAdvancedCpuTemp && !string.IsNullOrWhiteSpace(advanced!.CpuTemperatureSource)
                ? advanced.CpuTemperatureSource
                : "CPU Thermal Sensor",
            isVerifiedCpuThermalSource: hasVerifiedAdvancedCpuTemp,
            unavailableState: cpuUnavailableState,
            unavailableReason: cpuTempUnavailableReason);

        string? primaryTempSource = tempMetric.Availability == MetricAvailabilityState.Available
            ? tempMetric.DataSource
            : null;

        // 5. Package Power (strictly validated — never substituted with 0.0 W)
        bool isVerifiedDriverlessCpuPower = advanced is not null
            && !string.IsNullOrWhiteSpace(advanced.CpuPowerSource)
            && advanced.CpuPowerSource.Contains("AMD ADL2", StringComparison.OrdinalIgnoreCase);
        bool hasVerifiedAdvancedCpuPower = advanced is not null && (advanced.IsPawnIoAvailable || isVerifiedDriverlessCpuPower);

        string cpuPowerUnavailableReason = advanced is null
            ? (isIntelCpu
                ? "CPU package power (RAPL MSR) requires kernel-level access on Intel processors; VERGIL does not install kernel drivers."
                : "Windows user-mode APIs do not expose CPU package power (RAPL/SMU sensors require kernel-level MSR access).")
            : (!hasVerifiedAdvancedCpuPower
                ? "Advanced Monitoring is active, but no driverless vendor API exposed CPU package power on this processor (MSR access requires kernel drivers that VERGIL does not install)."
                : "CPU package power sensor did not return a valid positive reading.");

        TelemetryMetric powerMetric = TelemetryValidator.ValidateCpuPackagePower(
            deviceId: DeviceId,
            sensorId: "cpu:power:package",
            rawPowerW: hasVerifiedAdvancedCpuPower ? advanced!.CpuPackagePowerW : null,
            timestamp: timestamp,
            dataSource: hasVerifiedAdvancedCpuPower && !string.IsNullOrWhiteSpace(advanced!.CpuPowerSource)
                ? advanced.CpuPowerSource
                : "CPU Package Power",
            isVerifiedCpuPowerSource: hasVerifiedAdvancedCpuPower,
            unavailableState: cpuUnavailableState,
            unavailableReason: cpuPowerUnavailableReason);

        // 6. Thermal throttling
        bool? isThrottling = (hasVerifiedAdvancedCpuTemp || hasVerifiedAdvancedCpuPower) ? advanced!.CpuThermalThrottling : null;
        string throttleReason = advanced is null
            ? "CPU thermal throttling registers (MSR) are not exposed to standard user-mode APIs."
            : "Advanced Monitoring is active, but CPU thermal throttling MSRs require kernel-mode access that VERGIL does not install.";
        TelemetryMetric throttleMetric = isThrottling.HasValue
            ? TelemetryMetric.FromReading(
                DeviceId,
                "cpu:thermal:throttling",
                "ThermalThrottling",
                isThrottling.Value ? 1 : 0,
                string.Empty,
                timestamp,
                advanced?.CpuTemperatureSource ?? "Vergil.Elevated (Thermal Status)",
                minValid: 0,
                maxValid: 1)
            : TelemetryMetric.Unavailable(
                DeviceId,
                "cpu:thermal:throttling",
                "ThermalThrottling",
                string.Empty,
                timestamp,
                "CPU Thermal Status MSR",
                cpuUnavailableState,
                throttleReason);

        return new CpuTelemetry(
            DeviceId: DeviceId,
            OverallUtilization: overallUtilMetric,
            Temperature: tempMetric,
            PrimaryTemperatureSource: primaryTempSource,
            AverageFrequency: avgFreqMetric,
            PackagePower: powerMetric,
            ThermalThrottling: throttleMetric,
            IsThermalThrottling: isThrottling,
            PhysicalCores: physicalMetrics,
            LogicalProcessors: logicalMetrics);
    }

    public IReadOnlyList<(string ZoneName, double? TempC)> SampleAllThermalZones()
    {
        var results = new List<(string, double?)>(_thermalZoneCounters.Count);
        foreach (var (zoneName, counter) in _thermalZoneCounters)
        {
            try
            {
                float kelvin = counter.NextValue();
                if (float.IsFinite(kelvin) && kelvin > 200f && kelvin < 450f)
                {
                    results.Add((zoneName, Math.Round(kelvin - 273.15, 2)));
                }
                else
                {
                    results.Add((zoneName, null));
                }
            }
            catch
            {
                results.Add((zoneName, null));
            }
        }
        return results;
    }

    private void InitializeCounters()
    {
        if (_countersInitialized)
        {
            return;
        }

        _countersInitialized = true;

        try
        {
            if (PerformanceCounterCategory.Exists("Processor Information"))
            {
                _processorPerformanceCounter = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total", readOnly: true);
                _ = _processorPerformanceCounter.NextValue();
            }
        }
        catch
        {
            _processorPerformanceCounter?.Dispose();
            _processorPerformanceCounter = null;
        }

        try
        {
            if (PerformanceCounterCategory.Exists("Thermal Zone Information"))
            {
                var cat = new PerformanceCounterCategory("Thermal Zone Information");
                string[] instances = cat.GetInstanceNames();
                foreach (string instance in instances)
                {
                    try
                    {
                        var counter = new PerformanceCounter("Thermal Zone Information", "Temperature", instance, readOnly: true);
                        _ = counter.NextValue();
                        _thermalZoneCounters.Add((instance, counter));
                    }
                    catch
                    {
                        // Skip inaccessible individual thermal zone counters.
                    }
                }
            }
        }
        catch
        {
            // Thermal Zone Information category not present or inaccessible.
        }
    }

    private double? SampleOverallUtilization()
    {
        if (!NativeMethods.GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
        {
            return null;
        }

        ulong idle = idleFt.ToUInt64();
        ulong kernel = kernelFt.ToUInt64();
        ulong user = userFt.ToUInt64();

        if (!_hasOverallBaseline)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasOverallBaseline = true;
            return null;
        }

        ulong idleDelta = idle >= _prevIdle ? idle - _prevIdle : 0;
        ulong kernelDelta = kernel >= _prevKernel ? kernel - _prevKernel : 0;
        ulong userDelta = user >= _prevUser ? user - _prevUser : 0;

        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        // Kernel time includes idle time on Windows.
        ulong totalDelta = kernelDelta + userDelta;
        if (totalDelta == 0)
        {
            return null;
        }

        double busy = totalDelta >= idleDelta ? (totalDelta - idleDelta) : 0;
        return Math.Clamp((busy / totalDelta) * 100.0, 0.0, 100.0);
    }

    private double?[] SamplePerLogicalUtilization(int logicalCount, ref int sensorErrorCount)
    {
        var result = new double?[logicalCount];
        int structSize = Marshal.SizeOf<NativeMethods.SystemProcessorPerformanceInformation>();
        int bufferSize = structSize * logicalCount;
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);

        try
        {
            int status = NativeMethods.NtQuerySystemInformation(
                NativeMethods.SystemProcessorPerformanceInformationClass,
                buffer,
                bufferSize,
                out int returnLength);

            if (status != 0 || returnLength < structSize)
            {
                sensorErrorCount++;
                return result;
            }

            int count = Math.Min(logicalCount, returnLength / structSize);
            var current = new NativeMethods.SystemProcessorPerformanceInformation[count];
            for (int i = 0; i < count; i++)
            {
                current[i] = Marshal.PtrToStructure<NativeMethods.SystemProcessorPerformanceInformation>(
                    IntPtr.Add(buffer, i * structSize));
            }

            if (_previousPerCpuTimes is not null && _previousPerCpuTimes.Length == count)
            {
                for (int i = 0; i < count; i++)
                {
                    long idleDelta = current[i].IdleTime - _previousPerCpuTimes[i].IdleTime;
                    long kernelDelta = current[i].KernelTime - _previousPerCpuTimes[i].KernelTime;
                    long userDelta = current[i].UserTime - _previousPerCpuTimes[i].UserTime;
                    long totalDelta = kernelDelta + userDelta;

                    if (totalDelta > 0)
                    {
                        double busy = Math.Max(0, totalDelta - idleDelta);
                        result[i] = Math.Clamp((busy / totalDelta) * 100.0, 0.0, 100.0);
                    }
                }
            }

            _previousPerCpuTimes = current;
        }
        catch
        {
            sensorErrorCount++;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return result;
    }

    private (double?[] PerLogical, double? GlobalAverage, bool HasDistinctPerLogical, string Source) SamplePerLogicalFrequencies(
        int logicalCount,
        double? baseClockMHz)
    {
        var result = new double?[logicalCount];
        int structSize = Marshal.SizeOf<NativeMethods.ProcessorPowerInformation>();
        uint bufferSize = (uint)(structSize * logicalCount);
        IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);

        double? perfScale = null;
        if (_processorPerformanceCounter is not null)
        {
            try
            {
                float perfPct = _processorPerformanceCounter.NextValue();
                if (float.IsFinite(perfPct) && perfPct > 5f && perfPct < 300f)
                {
                    perfScale = perfPct / 100.0;
                }
            }
            catch
            {
                // Ignore counter glitch.
            }
        }

        bool usedGlobalFallback = false;
        var rawCurrentMhz = new List<uint>(logicalCount);
        double? maxMhzReference = null;

        try
        {
            uint status = NativeMethods.CallNtPowerInformation(
                NativeMethods.ProcessorInformationLevel,
                IntPtr.Zero,
                0,
                buffer,
                bufferSize);

            if (status == 0)
            {
                for (int i = 0; i < logicalCount; i++)
                {
                    var info = Marshal.PtrToStructure<NativeMethods.ProcessorPowerInformation>(
                        IntPtr.Add(buffer, i * structSize));

                    if (info.MaxMhz > 0 && !maxMhzReference.HasValue)
                    {
                        maxMhzReference = info.MaxMhz;
                    }

                    if (info.CurrentMhz > 0)
                    {
                        rawCurrentMhz.Add(info.CurrentMhz);
                        if (perfScale.HasValue && info.MaxMhz > 0 && info.CurrentMhz == info.MaxMhz)
                        {
                            // Global % Processor Performance scaling applies uniformly, not per-core.
                            usedGlobalFallback = true;
                            result[i] = info.MaxMhz * perfScale.Value;
                        }
                        else
                        {
                            result[i] = info.CurrentMhz;
                        }
                    }
                    else if (perfScale.HasValue && baseClockMHz.HasValue)
                    {
                        usedGlobalFallback = true;
                        result[i] = baseClockMHz.Value * perfScale.Value;
                    }
                }
            }
        }
        catch
        {
            // Ignore power API failure cleanly.
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        var valid = result.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        double? globalAvg = valid.Count > 0 ? valid.Average() : null;

        // If every logical processor returned the exact same pinned value or used global _Total scaling,
        // treat the reading strictly as a global frequency rather than fabricating per-core measurements.
        bool hasDistinctRaw = !usedGlobalFallback && rawCurrentMhz.Count > 1 && rawCurrentMhz.Distinct().Count() > 1;
        string source = usedGlobalFallback
            ? "Windows Power API (Global _Total % Processor Performance)"
            : (hasDistinctRaw ? PowerApiSource : "Windows Power API (Global Operating Frequency)");

        return (hasDistinctRaw ? result : new double?[logicalCount], globalAvg, hasDistinctRaw, source);
    }

    private static IReadOnlyList<CpuCoreMapping> QueryCoreTopology()
    {
        uint length = 0;
        NativeMethods.GetLogicalProcessorInformationEx(
            NativeMethods.LogicalProcessorRelationship.RelationProcessorCore,
            IntPtr.Zero,
            ref length);

        if (length == 0 || Marshal.GetLastWin32Error() != NativeMethods.ErrorInsufficientBuffer)
        {
            return Array.Empty<CpuCoreMapping>();
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)length);
        try
        {
            if (!NativeMethods.GetLogicalProcessorInformationEx(
                    NativeMethods.LogicalProcessorRelationship.RelationProcessorCore,
                    buffer,
                    ref length))
            {
                return Array.Empty<CpuCoreMapping>();
            }

            var cores = new List<CpuCoreMapping>();
            int offset = 0;
            int coreIndex = 0;

            while (offset < (int)length)
            {
                IntPtr current = IntPtr.Add(buffer, offset);
                uint relationship = (uint)Marshal.ReadInt32(current, 0);
                int size = Marshal.ReadInt32(current, 4);
                if (size <= 0)
                {
                    break;
                }

                if (relationship == (uint)NativeMethods.LogicalProcessorRelationship.RelationProcessorCore)
                {
                    // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX layout:
                    // 0..3: Relationship, 4..7: Size
                    // PROCESSOR_RELATIONSHIP starts at offset 8:
                    // +0: Flags (byte), +1: EfficiencyClass (byte), +2..21: Reserved[20], +22..23: GroupCount (ushort)
                    // +24: GroupMask[] (GROUP_AFFINITY, 16 bytes on x64, 12 bytes on x86)
                    ushort groupCount = (ushort)Marshal.ReadInt16(current, 8 + 22);
                    int affinityOffset = 8 + 24;
                    int affinitySize = Marshal.SizeOf<NativeMethods.GroupAffinity>();
                    var logicals = new List<int>();

                    for (int g = 0; g < groupCount; g++)
                    {
                        var affinity = Marshal.PtrToStructure<NativeMethods.GroupAffinity>(
                            IntPtr.Add(current, affinityOffset + g * affinitySize));
                        ulong mask = affinity.Mask.ToUInt64();
                        int groupBase = affinity.Group * 64;
                        for (int bit = 0; bit < 64; bit++)
                        {
                            if ((mask & (1UL << bit)) != 0)
                            {
                                logicals.Add(groupBase + bit);
                            }
                        }
                    }

                    if (logicals.Count > 0)
                    {
                        cores.Add(new CpuCoreMapping(coreIndex++, logicals));
                    }
                }

                offset += size;
            }

            return cores;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static (int? L1Kb, int? L2Kb, int? L3Kb) QueryCacheSizesKB()
    {
        uint length = 0;
        NativeMethods.GetLogicalProcessorInformationEx(
            NativeMethods.LogicalProcessorRelationship.RelationCache,
            IntPtr.Zero,
            ref length);

        if (length == 0 || Marshal.GetLastWin32Error() != NativeMethods.ErrorInsufficientBuffer)
        {
            return (null, null, null);
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)length);
        try
        {
            if (!NativeMethods.GetLogicalProcessorInformationEx(
                    NativeMethods.LogicalProcessorRelationship.RelationCache,
                    buffer,
                    ref length))
            {
                return (null, null, null);
            }

            long l1 = 0, l2 = 0, l3 = 0;
            int offset = 0;

            while (offset < (int)length)
            {
                IntPtr current = IntPtr.Add(buffer, offset);
                uint relationship = (uint)Marshal.ReadInt32(current, 0);
                int size = Marshal.ReadInt32(current, 4);
                if (size <= 0)
                {
                    break;
                }

                if (relationship == (uint)NativeMethods.LogicalProcessorRelationship.RelationCache)
                {
                    // CACHE_RELATIONSHIP at offset 8:
                    // +0: Level (byte), +1: Associativity (byte), +2..3: LineSize (ushort), +4..7: CacheSize (uint)
                    byte level = Marshal.ReadByte(current, 8);
                    uint cacheBytes = (uint)Marshal.ReadInt32(current, 8 + 4);
                    switch (level)
                    {
                        case 1: l1 += cacheBytes; break;
                        case 2: l2 += cacheBytes; break;
                        case 3: l3 += cacheBytes; break;
                    }
                }

                offset += size;
            }

            return (
                l1 > 0 ? (int)(l1 / 1024) : null,
                l2 > 0 ? (int)(l2 / 1024) : null,
                l3 > 0 ? (int)(l3 / 1024) : null);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Dispose()
    {
        _processorPerformanceCounter?.Dispose();
        _processorPerformanceCounter = null;
        foreach (var (_, counter) in _thermalZoneCounters)
        {
            counter.Dispose();
        }
        _thermalZoneCounters.Clear();
    }
}
