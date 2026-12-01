using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using Vergil.Core.Privilege;
using Vergil.Core.Telemetry;

namespace Vergil.Infrastructure.Hardware;

/// <summary>
/// Read-only multi-GPU discovery (DXGI + Win32_VideoController) and passive telemetry monitor.
/// Uses passive Windows PDH counters (GPU Engine, GPU Adapter Memory) for utilization and VRAM/shared memory,
/// without active vendor GPU polling (NVAPI/NVML/ADL/IGCL) or WDDM perf-data wake calls so inactive
/// dedicated GPUs on hybrid laptops remain undisturbed.
/// </summary>
internal sealed class GpuMonitor
{
    private const string DxgiSource = "Windows DXGI";
    private const string PdhGpuEngineSource = "Windows Performance Counters (GPU Engine)";
    private const string PdhGpuMemorySource = "Windows Performance Counters (GPU Adapter Memory)";
    private const double BytesPerMiB = 1024.0 * 1024.0;
    private const double BytesPerGiB = 1024.0 * 1024.0 * 1024.0;

    private readonly Dictionary<string, CounterSample> _previousEngineSamples = new(StringComparer.OrdinalIgnoreCase);

    public (IReadOnlyList<GpuDeviceInfo> Gpus, bool IsHybridGpuSystem) DiscoverInventory()
    {
        var wmiDrivers = QueryWmiVideoControllers();
        var discovered = new List<(string Name, string Vendor, GpuAdapterKind Kind, string? Luid, long? DedicatedBytes, long? SharedBytes, string? DriverVer, string? DriverDate)>();

        try
        {
            Guid factoryGuid = typeof(NativeMethods.IDxgiFactory1).GUID;
            int hr = NativeMethods.CreateDXGIFactory1(ref factoryGuid, out var factory);
            if (hr == 0 && factory is not null)
            {
                try
                {
                    uint index = 0;
                    while (true)
                    {
                        int enumHr = factory.EnumAdapters1(index++, out var adapter);
                        if (enumHr != 0 || adapter is null)
                        {
                            break;
                        }

                        try
                        {
                            if (adapter.GetDesc1(out var desc) != 0)
                            {
                                continue;
                            }

                            // Exclude Microsoft Basic Render Driver / software warp adapters.
                            if ((desc.Flags & NativeMethods.DxgiAdapterFlagSoftware) != 0)
                            {
                                continue;
                            }

                            string name = (desc.Description ?? "Graphics Adapter").Trim();
                            string vendor = DecodeVendor(desc.VendorId);
                            long dedicatedBytes = (long)desc.DedicatedVideoMemory.ToUInt64();
                            long sharedBytes = (long)desc.SharedSystemMemory.ToUInt64();
                            GpuAdapterKind kind = ClassifyAdapter(desc.VendorId, name, dedicatedBytes);
                            string luid = FormatLuid(desc.AdapterLuid);

                            var driverMatch = MatchDriverInfo(wmiDrivers, name);

                            discovered.Add((
                                name,
                                vendor,
                                kind,
                                luid,
                                dedicatedBytes > 0 ? dedicatedBytes : null,
                                sharedBytes > 0 ? sharedBytes : null,
                                driverMatch.DriverVersion,
                                driverMatch.DriverDate));
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(adapter);
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(factory);
                }
            }
        }
        catch
        {
            // Fall back to Win32_VideoController if DXGI fails.
        }

        if (discovered.Count == 0 && wmiDrivers.Count > 0)
        {
            foreach (var vc in wmiDrivers)
            {
                if (vc.Name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string vendor = InferVendorFromName(vc.Name);
                GpuAdapterKind kind = InferKindFromName(vc.Name, vc.AdapterRamBytes);
                discovered.Add((
                    vc.Name,
                    vendor,
                    kind,
                    null,
                    vc.AdapterRamBytes,
                    null,
                    vc.DriverVersion,
                    vc.DriverDate));
            }
        }

        bool hasIntegrated = discovered.Any(g => g.Kind == GpuAdapterKind.Integrated);
        bool hasDedicated = discovered.Any(g => g.Kind == GpuAdapterKind.Dedicated);
        bool isHybridGpuSystem = hasIntegrated && hasDedicated;

        var gpus = new List<GpuDeviceInfo>(discovered.Count);
        for (int i = 0; i < discovered.Count; i++)
        {
            var g = discovered[i];
            string note = BuildLimitationNote(g.Kind, isHybridGpuSystem);

            gpus.Add(new GpuDeviceInfo(
                DeviceId: $"gpu:{i}",
                Name: g.Name,
                Vendor: g.Vendor,
                AdapterKind: g.Kind,
                Luid: g.Luid,
                DedicatedVramBytes: g.DedicatedBytes,
                SharedSystemMemoryBytes: g.SharedBytes,
                DriverVersion: g.DriverVer,
                DriverDate: g.DriverDate,
                PassiveMonitoringOnly: true,
                MonitoringLimitationNote: note));
        }

        return (gpus, isHybridGpuSystem);
    }

    internal static string BuildLimitationNote(GpuAdapterKind kind, bool isHybridGpuSystem)
    {
        if (kind == GpuAdapterKind.Dedicated && isHybridGpuSystem)
        {
            return "Passive Windows DXGI/PDH telemetry only. Active vendor polling is disabled on hybrid multi-GPU systems to avoid waking an inactive dedicated GPU.";
        }

        if (kind == GpuAdapterKind.Integrated)
        {
            return "Passive Windows DXGI/PDH telemetry (utilization and memory). Vendor thermal, clock, and power sensors are not actively polled.";
        }

        return "Passive Windows DXGI/PDH telemetry only. Active vendor GPU polling is disabled until validated for safe read-only use.";
    }

    public IReadOnlyList<GpuTelemetry> Sample(
        IReadOnlyList<GpuDeviceInfo> inventory,
        DateTimeOffset timestamp,
        AdvancedSensorSnapshotPayload? advanced,
        ref int sensorErrorCount)
    {
        if (inventory.Count == 0)
        {
            return Array.Empty<GpuTelemetry>();
        }

        Dictionary<string, (double? DedicatedMB, double? SharedMB)> pdhMemory = ReadPdhAdapterMemory(ref sensorErrorCount);
        Dictionary<string, double> pdhUtil = ReadPdhEngineUtilization();

        var results = new List<GpuTelemetry>(inventory.Count);

        for (int i = 0; i < inventory.Count; i++)
        {
            GpuDeviceInfo gpu = inventory[i];
            ElevatedGpuSensorReading? elev = MatchElevatedGpu(advanced?.Gpus, gpu);
            string luidKey = gpu.Luid ?? string.Empty;

            // 1. Utilization via passive Windows PDH GPU Engine counters (or opt-in elevated vendor reading when active)
            double? utilVal = null;
            string utilSource = PdhGpuEngineSource;
            if (!string.IsNullOrEmpty(luidKey) && pdhUtil.TryGetValue(luidKey, out double pdhU))
            {
                utilVal = Math.Clamp(pdhU, 0.0, 100.0);
            }
            else if (elev is { WasSkippedAsAsleep: false, UtilizationPercent: double elevUtil })
            {
                utilVal = Math.Clamp(elevUtil, 0.0, 100.0);
                utilSource = elev.DataSource;
            }

            var utilMetric = TelemetryMetric.FromReading(
                gpu.DeviceId,
                $"{gpu.DeviceId}:utilization",
                "Utilization",
                utilVal,
                "%",
                timestamp,
                utilSource,
                minValid: 0,
                maxValid: 100,
                missingState: MetricAvailabilityState.TemporarilyUnavailable,
                missingReason: "Awaiting GPU engine counter baseline or adapter activity.");

            // 2. Dedicated VRAM Total vs Used and Shared Memory Used (binary GiB, clearly distinguished)
            double? dedicatedTotalGiB = gpu.DedicatedVramBytes.HasValue
                ? gpu.DedicatedVramBytes.Value / BytesPerGiB
                : null;

            double? dedicatedUsedGiB = null;
            double? sharedUsedGiB = null;

            if (!string.IsNullOrEmpty(luidKey) && pdhMemory.TryGetValue(luidKey, out var memPair))
            {
                dedicatedUsedGiB = memPair.DedicatedMB.HasValue ? memPair.DedicatedMB.Value / 1024.0 : null;
                sharedUsedGiB = memPair.SharedMB.HasValue ? memPair.SharedMB.Value / 1024.0 : null;
            }

            var vramTotalMetric = TelemetryMetric.FromReading(
                gpu.DeviceId,
                $"{gpu.DeviceId}:vram:dedicated:total",
                "MemoryCapacity",
                dedicatedTotalGiB,
                "GiB",
                timestamp,
                DxgiSource,
                minValid: 0,
                missingState: MetricAvailabilityState.Unsupported,
                missingReason: "Dedicated VRAM capacity is not reported for this adapter.");

            var vramUsedMetric = TelemetryMetric.FromReading(
                gpu.DeviceId,
                $"{gpu.DeviceId}:vram:dedicated:used",
                "MemoryUsage",
                dedicatedUsedGiB,
                "GiB",
                timestamp,
                PdhGpuMemorySource,
                minValid: 0,
                missingState: MetricAvailabilityState.Unsupported,
                missingReason: "Dedicated VRAM usage counter is unavailable for this adapter.");

            var sharedUsedMetric = TelemetryMetric.FromReading(
                gpu.DeviceId,
                $"{gpu.DeviceId}:memory:shared:used",
                "MemoryUsage",
                sharedUsedGiB,
                "GiB",
                timestamp,
                PdhGpuMemorySource,
                minValid: 0,
                missingState: MetricAvailabilityState.Unsupported,
                missingReason: "Shared system GPU memory counter is unavailable.");

            // 3. Vendor-dependent sensors (available ONLY when Advanced Monitoring + Active GPU Polling opt-in returns validated active readings).
            bool isVendorSupportedByElevated =
                gpu.Vendor.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                || gpu.Vendor.Contains("AMD", StringComparison.OrdinalIgnoreCase)
                || gpu.Vendor.Contains("ATI", StringComparison.OrdinalIgnoreCase);
            bool isAsleep = elev?.WasSkippedAsAsleep == true;
            bool hasActiveElevatedReading = elev is not null && !isAsleep;
            bool activePollingDisabledByUser = advanced is not null
                && advanced.DiagnosticsNotes.Any(n => n.Contains("disabled by user preference", StringComparison.OrdinalIgnoreCase));

            string passiveReason = isAsleep
                ? "Dedicated GPU is currently in low-power D3 sleep; skipped to avoid waking it."
                : !isVendorSupportedByElevated
                    ? $"No driverless NVML/ADL2 vendor sensor provider is available for {gpu.Vendor} adapters; Windows DXGI/PDH utilization and memory remain active."
                    : (advanced is not null && !activePollingDisabledByUser
                        ? "Advanced Monitoring is active, but the vendor API (NVML/ADL2) did not expose this sensor for this adapter."
                        : (gpu.MonitoringLimitationNote ?? "Passive DXGI/PDH monitoring is active; enable Advanced Monitoring with active GPU polling for vendor sensors (NVML/ADL2)."));

            string unsupportedWhenActiveReason = "Active vendor GPU polling (NVML/ADL2) is enabled, but this adapter or driver did not expose this sensor.";
            string missingReasonForActive = hasActiveElevatedReading ? unsupportedWhenActiveReason : passiveReason;

            string fanReason = gpu.AdapterKind == GpuAdapterKind.Integrated
                ? "Integrated GPUs do not expose an independent GPU fan sensor."
                : missingReasonForActive;

            // Distinguish permanently unsupported vendor sensors from temporarily unavailable (sleeping / passive / disabled) ones.
            bool isConfirmedUnsupportedVendorSensor =
                !isVendorSupportedByElevated
                || hasActiveElevatedReading
                || (advanced is not null && !activePollingDisabledByUser && !isAsleep);

            MetricAvailabilityState vendorMissingState = isConfirmedUnsupportedVendorSensor
                ? MetricAvailabilityState.Unsupported
                : MetricAvailabilityState.TemporarilyUnavailable;

            MetricAvailabilityState fanMissingState = gpu.AdapterKind == GpuAdapterKind.Integrated
                ? MetricAvailabilityState.Unsupported
                : vendorMissingState;

            var tempMetric = hasActiveElevatedReading && elev!.TemperatureC.HasValue
                ? TelemetryMetric.FromReading(gpu.DeviceId, $"{gpu.DeviceId}:temperature", "Temperature", elev.TemperatureC, "°C", timestamp, elev.DataSource, TelemetryValidator.MinValidCpuTemperatureC, TelemetryValidator.MaxValidCpuTemperatureC, MetricAvailabilityState.Unsupported, missingReasonForActive)
                : BuildUnavailableVendorMetric(gpu, "temperature", "Temperature", "°C", timestamp, vendorMissingState, missingReasonForActive);

            var hotspotMetric = hasActiveElevatedReading && elev!.HotspotTemperatureC.HasValue
                ? TelemetryMetric.FromReading(gpu.DeviceId, $"{gpu.DeviceId}:temperature:hotspot", "Temperature", elev.HotspotTemperatureC, "°C", timestamp, elev.DataSource, TelemetryValidator.MinValidCpuTemperatureC, TelemetryValidator.MaxValidCpuTemperatureC, MetricAvailabilityState.Unsupported, missingReasonForActive)
                : BuildUnavailableVendorMetric(gpu, "temperature:hotspot", "Temperature", "°C", timestamp, vendorMissingState, missingReasonForActive);

            var coreClockMetric = hasActiveElevatedReading && elev!.CoreClockMHz.HasValue
                ? TelemetryMetric.FromReading(gpu.DeviceId, $"{gpu.DeviceId}:clock:core", "Frequency", elev.CoreClockMHz, "MHz", timestamp, elev.DataSource, 1, 10000, MetricAvailabilityState.Unsupported, missingReasonForActive)
                : BuildUnavailableVendorMetric(gpu, "clock:core", "Frequency", "MHz", timestamp, vendorMissingState, missingReasonForActive);

            var memClockMetric = hasActiveElevatedReading && elev!.MemoryClockMHz.HasValue
                ? TelemetryMetric.FromReading(gpu.DeviceId, $"{gpu.DeviceId}:clock:memory", "Frequency", elev.MemoryClockMHz, "MHz", timestamp, elev.DataSource, 1, 20000, MetricAvailabilityState.Unsupported, missingReasonForActive)
                : BuildUnavailableVendorMetric(gpu, "clock:memory", "Frequency", "MHz", timestamp, vendorMissingState, missingReasonForActive);

            var powerMetric = hasActiveElevatedReading && elev!.PowerW.HasValue
                ? TelemetryMetric.FromReading(gpu.DeviceId, $"{gpu.DeviceId}:power", "Power", elev.PowerW, "W", timestamp, elev.DataSource, 0.05, 1500, MetricAvailabilityState.Unsupported, missingReasonForActive)
                : BuildUnavailableVendorMetric(gpu, "power", "Power", "W", timestamp, vendorMissingState, missingReasonForActive);

            var fanMetric = hasActiveElevatedReading && elev!.FanSpeedRpm.HasValue
                ? TelemetryMetric.FromReading(gpu.DeviceId, $"{gpu.DeviceId}:fan", "FanSpeed", elev.FanSpeedRpm, "RPM", timestamp, elev.DataSource, 0, 20000, fanMissingState, fanReason)
                : BuildUnavailableVendorMetric(gpu, "fan", "FanSpeed", "RPM", timestamp, fanMissingState, fanReason);

            results.Add(new GpuTelemetry(
                DeviceId: gpu.DeviceId,
                Name: gpu.Name,
                AdapterKind: gpu.AdapterKind,
                PassiveMonitoringOnly: !hasActiveElevatedReading,
                MonitoringLimitationNote: hasActiveElevatedReading ? null : passiveReason,
                Utilization: utilMetric,
                Temperature: tempMetric,
                HotspotTemperature: hotspotMetric,
                CoreFrequency: coreClockMetric,
                MemoryFrequency: memClockMetric,
                DedicatedVramUsed: vramUsedMetric,
                DedicatedVramTotal: vramTotalMetric,
                SharedMemoryUsed: sharedUsedMetric,
                Power: powerMetric,
                FanSpeed: fanMetric));
        }

        return results;
    }

    private static ElevatedGpuSensorReading? MatchElevatedGpu(
        IReadOnlyList<ElevatedGpuSensorReading>? readings,
        GpuDeviceInfo gpu)
    {
        if (readings is null || readings.Count == 0)
        {
            return null;
        }

        foreach (var r in readings)
        {
            if (r.Name.Equals(gpu.Name, StringComparison.OrdinalIgnoreCase)
                || r.Name.Contains(gpu.Name, StringComparison.OrdinalIgnoreCase)
                || gpu.Name.Contains(r.Name, StringComparison.OrdinalIgnoreCase))
            {
                return r;
            }
        }

        var vendorMatches = readings.Where(r => r.Vendor.Equals(gpu.Vendor, StringComparison.OrdinalIgnoreCase)).ToList();
        return vendorMatches.Count == 1 ? vendorMatches[0] : null;
    }

    private static TelemetryMetric BuildUnavailableVendorMetric(
        GpuDeviceInfo gpu,
        string sensorSuffix,
        string metricType,
        string unit,
        DateTimeOffset timestamp,
        MetricAvailabilityState missingState,
        string missingReason) =>
        TelemetryMetric.Unavailable(
            gpu.DeviceId,
            $"{gpu.DeviceId}:{sensorSuffix}",
            metricType,
            unit,
            timestamp,
            "Vendor GPU API (Disabled)",
            missingState,
            missingReason);

    private Dictionary<string, (double? DedicatedMB, double? SharedMB)> ReadPdhAdapterMemory(ref int sensorErrorCount)
    {
        var map = new Dictionary<string, (double? DedicatedMB, double? SharedMB)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!PerformanceCounterCategory.Exists("GPU Adapter Memory"))
            {
                return map;
            }

            var category = new PerformanceCounterCategory("GPU Adapter Memory");
            InstanceDataCollectionCollection data = category.ReadCategory();

            InstanceDataCollection? dedicatedCol = data["Dedicated Usage"];
            InstanceDataCollection? sharedCol = data["Shared Usage"];

            if (dedicatedCol is not null)
            {
                foreach (InstanceData item in dedicatedCol.Values)
                {
                    string? luid = ExtractLuidToken(item.InstanceName);
                    if (luid is null) continue;
                    double mb = item.RawValue / BytesPerMiB;
                    map.TryGetValue(luid, out var existing);
                    map[luid] = (mb >= 0 ? mb : existing.DedicatedMB, existing.SharedMB);
                }
            }

            if (sharedCol is not null)
            {
                foreach (InstanceData item in sharedCol.Values)
                {
                    string? luid = ExtractLuidToken(item.InstanceName);
                    if (luid is null) continue;
                    double mb = item.RawValue / BytesPerMiB;
                    map.TryGetValue(luid, out var existing);
                    map[luid] = (existing.DedicatedMB, mb >= 0 ? mb : existing.SharedMB);
                }
            }
        }
        catch
        {
            sensorErrorCount++;
        }

        return map;
    }

    private Dictionary<string, double> ReadPdhEngineUtilization()
    {
        var totalsByLuidAndEngine = new Dictionary<(string Luid, string Engine), double>();
        var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (!PerformanceCounterCategory.Exists("GPU Engine"))
            {
                return new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            }

            var category = new PerformanceCounterCategory("GPU Engine");
            InstanceDataCollectionCollection data = category.ReadCategory();
            InstanceDataCollection? utilCol = data["Utilization Percentage"];
            if (utilCol is null)
            {
                return new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            }

            foreach (InstanceData item in utilCol.Values)
            {
                string instance = item.InstanceName;
                activeKeys.Add(instance);

                if (_previousEngineSamples.TryGetValue(instance, out CounterSample prev))
                {
                    float pct = CounterSample.Calculate(prev, item.Sample);
                    if (float.IsFinite(pct) && pct >= 0f && pct <= 100f)
                    {
                        string? luid = ExtractLuidToken(instance);
                        if (luid is not null)
                        {
                            string engType = ExtractEngineType(instance);
                            var key = (luid, engType);
                            totalsByLuidAndEngine.TryGetValue(key, out double cur);
                            totalsByLuidAndEngine[key] = Math.Min(100.0, cur + pct);
                        }
                    }
                }

                _previousEngineSamples[instance] = item.Sample;
            }

            // Prune exited process engine instances so dictionary stays bounded.
            if (_previousEngineSamples.Count > activeKeys.Count)
            {
                foreach (string staleKey in _previousEngineSamples.Keys.Where(k => !activeKeys.Contains(k)).ToList())
                {
                    _previousEngineSamples.Remove(staleKey);
                }
            }
        }
        catch
        {
            return new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        }

        // Report maximum active engine group utilization per GPU LUID (matching Windows Task Manager semantics).
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var ((luid, _), value) in totalsByLuidAndEngine)
        {
            if (!result.TryGetValue(luid, out double currentMax) || value > currentMax)
            {
                result[luid] = value;
            }
        }

        return result;
    }

    private static string FormatLuid(NativeMethods.Luid luid) =>
        $"luid_0x{(uint)luid.HighPart:X8}_0x{luid.LowPart:X8}";

    private static string? ExtractLuidToken(string instanceName)
    {
        int idx = instanceName.IndexOf("luid_0x", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        // Format: luid_0x00000000_0x00012345 (26 chars)
        int end = idx + 26;
        if (end > instanceName.Length) return null;
        return instanceName.Substring(idx, 26);
    }

    private static string ExtractEngineType(string instanceName)
    {
        int idx = instanceName.IndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
        return idx >= 0 ? instanceName.Substring(idx + 8) : "Other";
    }

    private static string DecodeVendor(uint vendorId) => vendorId switch
    {
        0x10DE => "NVIDIA",
        0x1002 => "AMD",
        0x8086 => "Intel",
        0x1414 => "Microsoft",
        0x5143 => "Qualcomm",
        _ => $"Vendor 0x{vendorId:X4}"
    };

    private static GpuAdapterKind ClassifyAdapter(uint vendorId, string name, long dedicatedBytes)
    {
        if (vendorId == 0x10DE)
        {
            return GpuAdapterKind.Dedicated;
        }

        if (vendorId == 0x8086)
        {
            // Discrete Intel Arc GPUs typically have >= 2 GiB dedicated VRAM and "Arc" branding.
            if (name.Contains("Arc", StringComparison.OrdinalIgnoreCase) && dedicatedBytes >= (long)(2 * BytesPerGiB))
            {
                return GpuAdapterKind.Dedicated;
            }
            return GpuAdapterKind.Integrated;
        }

        if (vendorId == 0x1002)
        {
            if (dedicatedBytes >= (long)(1.5 * BytesPerGiB)
                || name.Contains("RX ", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Radeon PRO", StringComparison.OrdinalIgnoreCase)
                || name.Contains("FirePro", StringComparison.OrdinalIgnoreCase))
            {
                return GpuAdapterKind.Dedicated;
            }
            return GpuAdapterKind.Integrated;
        }

        return dedicatedBytes >= (long)(1.5 * BytesPerGiB) ? GpuAdapterKind.Dedicated : GpuAdapterKind.Unknown;
    }

    private static string InferVendorFromName(string name)
    {
        if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || name.Contains("GeForce", StringComparison.OrdinalIgnoreCase)) return "NVIDIA";
        if (name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || name.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) return "AMD";
        if (name.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return "Intel";
        return "Unknown";
    }

    private static GpuAdapterKind InferKindFromName(string name, long? ramBytes)
    {
        if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || name.Contains("GeForce", StringComparison.OrdinalIgnoreCase)) return GpuAdapterKind.Dedicated;
        if (name.Contains("Intel", StringComparison.OrdinalIgnoreCase) && !name.Contains("Arc", StringComparison.OrdinalIgnoreCase)) return GpuAdapterKind.Integrated;
        if (ramBytes.HasValue && ramBytes.Value >= (long)(2 * BytesPerGiB)) return GpuAdapterKind.Dedicated;
        return GpuAdapterKind.Unknown;
    }

    private sealed record WmiVideoController(string Name, string? DriverVersion, string? DriverDate, long? AdapterRamBytes);

    private static List<WmiVideoController> QueryWmiVideoControllers()
    {
        var list = new List<WmiVideoController>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, DriverVersion, DriverDate, AdapterRAM FROM Win32_VideoController");
            foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
            {
                using (obj)
                {
                    string name = obj["Name"]?.ToString()?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    string? driverVer = obj["DriverVersion"]?.ToString()?.Trim();
                    string? rawDate = obj["DriverDate"]?.ToString()?.Trim();
                    string? formattedDate = FormatCimDate(rawDate);
                    long? ram = obj["AdapterRAM"] is uint u && u > 0 ? u : null;

                    list.Add(new WmiVideoController(name, driverVer, formattedDate, ram));
                }
            }
        }
        catch
        {
            // Optional WMI driver metadata.
        }
        return list;
    }

    private static (string? DriverVersion, string? DriverDate) MatchDriverInfo(List<WmiVideoController> drivers, string dxgiName)
    {
        foreach (var d in drivers)
        {
            if (d.Name.Equals(dxgiName, StringComparison.OrdinalIgnoreCase)
                || d.Name.Contains(dxgiName, StringComparison.OrdinalIgnoreCase)
                || dxgiName.Contains(d.Name, StringComparison.OrdinalIgnoreCase))
            {
                return (d.DriverVersion, d.DriverDate);
            }
        }
        return (null, null);
    }

    private static string? FormatCimDate(string? cimDate)
    {
        if (string.IsNullOrWhiteSpace(cimDate) || cimDate.Length < 8)
        {
            return null;
        }
        return $"{cimDate[..4]}-{cimDate.Substring(4, 2)}-{cimDate.Substring(6, 2)}";
    }
}
