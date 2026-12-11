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
    private readonly object _identitySync = new();
    private readonly Dictionary<string, (string PersistentId, string? PnpDeviceId, string? PciBusId, string? AdapterUuid)> _sessionVerifiedPersistentIds = new(StringComparer.OrdinalIgnoreCase);

    public (IReadOnlyList<GpuDeviceInfo> Gpus, bool IsHybridGpuSystem) DiscoverInventory()
    {
        var wmiDrivers = QueryWmiVideoControllers();
        var rawDxgi = new List<(string Name, string Vendor, GpuAdapterKind Kind, string? Luid, long? DedicatedBytes, long? SharedBytes, uint? PciVendorId, uint? PciDeviceId, uint? PciSubsystemId)>();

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

                            rawDxgi.Add((
                                name,
                                vendor,
                                kind,
                                luid,
                                dedicatedBytes > 0 ? dedicatedBytes : null,
                                sharedBytes > 0 ? sharedBytes : null,
                                desc.VendorId > 0 ? desc.VendorId : null,
                                desc.DeviceId > 0 ? desc.DeviceId : null,
                                desc.SubSysId > 0 ? desc.SubSysId : null));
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

        var discovered = new List<(string Name, string Vendor, GpuAdapterKind Kind, string? Luid, long? DedicatedBytes, long? SharedBytes, string? DriverVer, string? DriverDate, string? PnpDeviceId, string? PciBusId, uint? PciVendorId, uint? PciDeviceId, uint? PciSubsystemId, bool HasVerifiedIdentity)>();

        if (rawDxgi.Count > 0)
        {
            foreach (var d in rawDxgi)
            {
                // Count how many DXGI adapters share this exact PCI (VendorId, DeviceId, SubsystemId) or (VendorId, DeviceId) tuple.
                // Only link a WMI PNPDeviceID/PciBusId when the PCI hardware ID uniquely identifies 1 DXGI adapter -> 1 WMI controller,
                // preventing arbitrary pairing when two physically identical GPUs are installed (V-19).
                var wmiMatch = MatchWmiControllerConservatively(wmiDrivers, rawDxgi, d);
                bool hasVerifiedId = !string.IsNullOrWhiteSpace(wmiMatch?.PnpDeviceId) || !string.IsNullOrWhiteSpace(wmiMatch?.PciBusId);

                discovered.Add((
                    d.Name,
                    d.Vendor,
                    d.Kind,
                    d.Luid,
                    d.DedicatedBytes,
                    d.SharedBytes,
                    wmiMatch?.DriverVersion,
                    wmiMatch?.DriverDate,
                    wmiMatch?.PnpDeviceId,
                    wmiMatch?.PciBusId,
                    d.PciVendorId ?? wmiMatch?.PciVendorId,
                    d.PciDeviceId ?? wmiMatch?.PciDeviceId,
                    d.PciSubsystemId ?? wmiMatch?.PciSubsystemId,
                    hasVerifiedId));
            }
        }
        else if (wmiDrivers.Count > 0)
        {
            foreach (var vc in wmiDrivers)
            {
                if (vc.Name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string vendor = vc.PciVendorId.HasValue ? DecodeVendor(vc.PciVendorId.Value) : InferVendorFromName(vc.Name);
                GpuAdapterKind kind = vc.PciVendorId.HasValue
                    ? ClassifyAdapter(vc.PciVendorId.Value, vc.Name, vc.AdapterRamBytes ?? 0)
                    : InferKindFromName(vc.Name, vc.AdapterRamBytes);
                bool hasVerifiedId = !string.IsNullOrWhiteSpace(vc.PnpDeviceId) || !string.IsNullOrWhiteSpace(vc.PciBusId);

                discovered.Add((
                    vc.Name,
                    vendor,
                    kind,
                    null,
                    vc.AdapterRamBytes,
                    null,
                    vc.DriverVersion,
                    vc.DriverDate,
                    vc.PnpDeviceId,
                    vc.PciBusId,
                    vc.PciVendorId,
                    vc.PciDeviceId,
                    vc.PciSubsystemId,
                    hasVerifiedId));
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
                DeviceId: GpuIdentityKey.BuildSessionHardwareId(g.Luid, i),
                Name: g.Name,
                Vendor: g.Vendor,
                AdapterKind: g.Kind,
                Luid: g.Luid,
                DedicatedVramBytes: g.DedicatedBytes,
                SharedSystemMemoryBytes: g.SharedBytes,
                DriverVersion: g.DriverVer,
                DriverDate: g.DriverDate,
                PassiveMonitoringOnly: true,
                MonitoringLimitationNote: note,
                PnpDeviceId: g.PnpDeviceId,
                PciBusId: g.PciBusId,
                PciVendorId: g.PciVendorId,
                PciDeviceId: g.PciDeviceId,
                PciSubsystemId: g.PciSubsystemId));
        }

        lock (_identitySync) _sessionVerifiedPersistentIds.Clear();
        return (AssignInventoryIdentities(gpus), isHybridGpuSystem);
    }

    internal static IReadOnlyList<GpuDeviceInfo> AssignInventoryIdentities(IReadOnlyList<GpuDeviceInfo> candidates)
    {
        var duplicates = candidates.SelectMany(g => GpuIdentityKey.IdentityClaims(g.PnpDeviceId, g.PciBusId))
            .GroupBy(key => key).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        return candidates.Select((gpu, index) =>
        {
            bool conflict = GpuIdentityKey.IdentityClaims(gpu.PnpDeviceId, gpu.PciBusId).Any(duplicates.Contains);
            string? persistent = GpuIdentityKey.TryBuildPersistentHardwareId(gpu.PnpDeviceId, gpu.PciBusId,
                gpu.PciVendorId, gpu.PciDeviceId, null, out var key) && !conflict ? key : null;
            bool uniqueLuid = gpu.Luid is not null && candidates.Count(other =>
                string.Equals(other.Luid, gpu.Luid, StringComparison.OrdinalIgnoreCase)) == 1;
            return gpu with
            {
                DeviceId = persistent ?? (uniqueLuid ? GpuIdentityKey.BuildSessionHardwareId(gpu.Luid, index)
                    : $"gpu:session:instance:{Guid.NewGuid():N}"),
                Luid = uniqueLuid ? gpu.Luid : null,
                HasVerifiedIdentity = persistent is not null,
                PersistentHardwareId = persistent,
                IdentityConflict = conflict
            };
        }).ToArray();
    }

    internal static string BuildStableDeviceId(
        string? pnpDeviceId,
        string? pciBusId,
        uint? pciVendorId,
        uint? pciDeviceId,
        string? luid,
        int fallbackIndex,
        string? adapterUuid = null)
    {
        if (GpuIdentityKey.TryBuildPersistentHardwareId(pnpDeviceId, pciBusId, pciVendorId, pciDeviceId, adapterUuid, out string persistentId))
        {
            return persistentId;
        }

        return GpuIdentityKey.BuildSessionHardwareId(luid, fallbackIndex);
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
        return SampleCore(inventory, timestamp, advanced, pdhMemory, pdhUtil);
    }

    internal IReadOnlyList<GpuTelemetry> SampleCore(
        IReadOnlyList<GpuDeviceInfo> inventory,
        DateTimeOffset timestamp,
        AdvancedSensorSnapshotPayload? advanced,
        IReadOnlyDictionary<string, (double? DedicatedMB, double? SharedMB)> pdhMemory,
        IReadOnlyDictionary<string, double> pdhUtil)
    {
        if (inventory.Count == 0)
        {
            return Array.Empty<GpuTelemetry>();
        }

        var results = new List<GpuTelemetry>(inventory.Count);

        for (int i = 0; i < inventory.Count; i++)
        {
            GpuDeviceInfo gpu = inventory[i];
            var (elev, ambiguityNote) = MatchElevatedGpu(advanced?.Gpus, gpu, inventory);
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

            string passiveReason = !string.IsNullOrWhiteSpace(ambiguityNote)
                ? ambiguityNote
                : isAsleep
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

            if (ambiguityNote is not null)
            {
                lock (_identitySync) _sessionVerifiedPersistentIds.Remove(gpu.DeviceId);
            }
            var (persistentHardwareId, resolvedPnp, resolvedPciBus, resolvedUuid) = ResolveCanonicalPersistentIdentity(gpu, elev, inventory);
            bool hasVerifiedPersistentId = !string.IsNullOrWhiteSpace(persistentHardwareId);

            // R1 (V-19 / 011D-R2): Keep live GpuTelemetry.DeviceId strictly identical to the stable session
            // inventory DeviceId so mid-session identity enrichment or toggling Advanced Monitoring never
            // fragments in-session history; carry canonical verified PersistentHardwareId separately.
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
                FanSpeed: fanMetric,
                PnpDeviceId: resolvedPnp,
                PciBusId: resolvedPciBus,
                AdapterUuid: resolvedUuid,
                CriticalTemperatureC: hasActiveElevatedReading ? elev?.CriticalTemperatureC : null,
                CriticalTemperatureSource: hasActiveElevatedReading ? elev?.CriticalTemperatureSource : null,
                HasVerifiedPersistentIdentity: hasVerifiedPersistentId,
                PersistentHardwareId: persistentHardwareId));
        }

        return results;
    }

    private (string? PersistentHardwareId, string? PnpDeviceId, string? PciBusId, string? AdapterUuid) ResolveCanonicalPersistentIdentity(
        GpuDeviceInfo gpu,
        ElevatedGpuSensorReading? elev,
        IReadOnlyList<GpuDeviceInfo> inventory)
    {
        string? resolvedPnp = gpu.PnpDeviceId ?? elev?.PnpDeviceId;
        string? resolvedPciBus = gpu.PciBusId ?? elev?.PciBusId;
        string? resolvedUuid = elev?.AdapterUuid;

        if (gpu.IdentityConflict) return (null, resolvedPnp, resolvedPciBus, null);

        // 1. Inventory already established a verified persistent hardware identity at discovery: keep it canonical.
        if (gpu.HasVerifiedIdentity && GpuIdentityKey.IsVerifiedPersistentHardwareId(gpu.PersistentHardwareId))
        {
            return (gpu.PersistentHardwareId!.Trim().ToLowerInvariant(), resolvedPnp, resolvedPciBus, resolvedUuid);
        }

        if (gpu.HasVerifiedIdentity && GpuIdentityKey.IsVerifiedPersistentHardwareId(gpu.DeviceId))
        {
            return (gpu.DeviceId.Trim().ToLowerInvariant(), resolvedPnp, resolvedPciBus, resolvedUuid);
        }

        // 2. Session-local inventory adapter enriched mid-session by a reliably matched elevated provider reading:
        //    derive the single canonical persistent key and remember it for this session DeviceId so toggling
        //    Advanced Monitoring off and back on preserves consistent persistent attribution without splitting DeviceId.
        lock (_identitySync)
        {
            if (elev is not null
                && GpuIdentityKey.TryBuildPersistentHardwareId(
                    resolvedPnp,
                    resolvedPciBus,
                    gpu.PciVendorId ?? elev.PciVendorId,
                    gpu.PciDeviceId ?? elev.PciDeviceId,
                    resolvedUuid,
                    out string enrichedPersistent))
            {
                bool claimedByOtherInventory = inventory.Any(other =>
                    !other.DeviceId.Equals(gpu.DeviceId, StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(other.PersistentHardwareId, enrichedPersistent, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(other.DeviceId, enrichedPersistent, StringComparison.OrdinalIgnoreCase)));

                bool claimedByOtherSessionAdapter = _sessionVerifiedPersistentIds.Any(kv =>
                    !kv.Key.Equals(gpu.DeviceId, StringComparison.OrdinalIgnoreCase)
                    && kv.Value.PersistentId.Equals(enrichedPersistent, StringComparison.OrdinalIgnoreCase));

                if (!claimedByOtherInventory && !claimedByOtherSessionAdapter)
                {
                    // Once a session adapter establishes a canonical persistent key, keep it stable if already cached
                    // unless an upgrade from lower-priority key shouldn't split persisted history; keep first verified key.
                    if (_sessionVerifiedPersistentIds.TryGetValue(gpu.DeviceId, out var existing))
                    {
                        if (Different(existing.PnpDeviceId, resolvedPnp) || Different(existing.PciBusId, resolvedPciBus)
                            || Different(existing.AdapterUuid, resolvedUuid))
                        {
                            _sessionVerifiedPersistentIds.Remove(gpu.DeviceId);
                            return (null, resolvedPnp, resolvedPciBus, resolvedUuid);
                        }
                        return (
                            existing.PersistentId,
                            resolvedPnp ?? existing.PnpDeviceId,
                            resolvedPciBus ?? existing.PciBusId,
                            resolvedUuid ?? existing.AdapterUuid);
                    }

                    _sessionVerifiedPersistentIds[gpu.DeviceId] = (enrichedPersistent, resolvedPnp, resolvedPciBus, resolvedUuid);
                    return (enrichedPersistent, resolvedPnp, resolvedPciBus, resolvedUuid);
                }
            }

            if (_sessionVerifiedPersistentIds.TryGetValue(gpu.DeviceId, out var cached))
            {
                return (
                    cached.PersistentId,
                    resolvedPnp ?? cached.PnpDeviceId,
                    resolvedPciBus ?? cached.PciBusId,
                    resolvedUuid ?? cached.AdapterUuid);
            }
        }

        return (null, resolvedPnp, resolvedPciBus, resolvedUuid);
    }

    /// <summary>
    /// V-19: Strictly correlates an elevated vendor GPU reading to a physical DXGI/WMI adapter without
    /// cross-attributing readings between identically named or same-vendor/same-role adapters.
    /// Priority: (1) exact PnP device ID, (2) exact PCI Bus ID (validated against PCI vendor/device ID if present),
    /// (3) unique PCI Vendor+Device ID across both inventory and readings, (4) strictly unambiguous 1:1 fallback
    /// only when neither side contradicts the other's hardware identity.
    /// </summary>
    internal static (ElevatedGpuSensorReading? Match, string? AmbiguityNote) MatchElevatedGpu(
        IReadOnlyList<ElevatedGpuSensorReading>? readings,
        GpuDeviceInfo gpu,
        IReadOnlyList<GpuDeviceInfo> allInventory)
    {
        if (readings is null || readings.Count == 0)
        {
            return (null, null);
        }

        if (gpu.IdentityConflict)
            return (null, "Conflicting inventory identity. Vendor readings cannot be attributed to this adapter.");

        var (match, note) = FindElevatedCandidate(readings, gpu, allInventory);
        if (match is null) return (null, note);
        var claims = GpuIdentityKey.IdentityClaims(match.PnpDeviceId, match.PciBusId, match.AdapterUuid).ToHashSet();
        if (HasContradictingHardwareId(gpu, match)
            || allInventory.Any(other => !ReferenceEquals(other, gpu) &&
                (GpuIdentityKey.IdentityClaims(other.PnpDeviceId, other.PciBusId).Any(claims.Contains)
                 || ReferenceEquals(FindElevatedCandidate(readings, other, allInventory).Match, match)))
            || readings.Any(other => !ReferenceEquals(other, match) &&
                GpuIdentityKey.IdentityClaims(other.PnpDeviceId, other.PciBusId, other.AdapterUuid).Any(claims.Contains)))
            return (null, "Conflicting provider identity. Vendor readings cannot be attributed to this adapter.");

        return (match, null);
    }

    private static (ElevatedGpuSensorReading? Match, string? AmbiguityNote) FindElevatedCandidate(
        IReadOnlyList<ElevatedGpuSensorReading> readings, GpuDeviceInfo gpu, IReadOnlyList<GpuDeviceInfo> allInventory)
    {
        // Tier 1: Exact PnP Device Instance ID match
        if (!string.IsNullOrWhiteSpace(gpu.PnpDeviceId))
        {
            var pnpMatches = readings
                .Where(r => !string.IsNullOrWhiteSpace(r.PnpDeviceId)
                    && r.PnpDeviceId.Equals(gpu.PnpDeviceId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (pnpMatches.Count == 1)
            {
                return (pnpMatches[0], null);
            }
            if (pnpMatches.Count > 1)
            {
                return (null, "Multiple elevated GPU readings matched the same PnP device ID; vendor sensor attribution withheld to prevent cross-device mixing.");
            }
        }

        // Tier 2: Exact PCI Bus ID (domain:bus:device.function) match
        if (!string.IsNullOrWhiteSpace(gpu.PciBusId))
        {
            var busMatches = readings
                .Where(r => !string.IsNullOrWhiteSpace(r.PciBusId)
                    && r.PciBusId.Equals(gpu.PciBusId, StringComparison.OrdinalIgnoreCase)
                    && (!gpu.PciVendorId.HasValue || !r.PciVendorId.HasValue || gpu.PciVendorId.Value == r.PciVendorId.Value)
                    && (!gpu.PciDeviceId.HasValue || !r.PciDeviceId.HasValue || gpu.PciDeviceId.Value == r.PciDeviceId.Value))
                .ToList();
            if (busMatches.Count == 1)
            {
                return (busMatches[0], null);
            }
            if (busMatches.Count > 1)
            {
                return (null, "Multiple elevated GPU readings reported the same PCI bus address; vendor sensor attribution withheld to prevent cross-device mixing.");
            }
        }

        // Tier 3: Unique PCI Vendor + Device ID across BOTH inventory and elevated readings
        if (gpu.PciVendorId.HasValue && gpu.PciDeviceId.HasValue)
        {
            int inventoryWithSamePciId = allInventory.Count(g =>
                g.PciVendorId == gpu.PciVendorId && g.PciDeviceId == gpu.PciDeviceId);

            // Exclude readings that explicitly assert a DIFFERENT PnP ID or PCI Bus ID than this adapter.
            var pciMatches = readings
                .Where(r => r.PciVendorId == gpu.PciVendorId
                    && r.PciDeviceId == gpu.PciDeviceId
                    && !HasContradictingHardwareId(gpu, r))
                .ToList();

            if (inventoryWithSamePciId == 1 && pciMatches.Count == 1)
            {
                return (pciMatches[0], null);
            }

            if (inventoryWithSamePciId > 1 || pciMatches.Count > 1)
            {
                return (null, "Multiple graphics adapters share the same PCI vendor/device ID without unique PCI bus or PnP verification; vendor sensor attribution withheld to prevent cross-device mixing.");
            }
        }

        // Tier 4: Strictly unambiguous 1:1 vendor+role fallback (never cross-attributes when >1 GPU shares vendor+role
        // or when readings carry a different verified PnP/PCI identity).
        bool expectDedicated = gpu.AdapterKind == GpuAdapterKind.Dedicated;
        int sameVendorRoleInventory = allInventory.Count(g =>
            g.Vendor.Equals(gpu.Vendor, StringComparison.OrdinalIgnoreCase)
            && (g.AdapterKind == gpu.AdapterKind || g.AdapterKind == GpuAdapterKind.Unknown));

        var compatibleReadings = readings
            .Where(r => r.Vendor.Equals(gpu.Vendor, StringComparison.OrdinalIgnoreCase)
                && (gpu.AdapterKind == GpuAdapterKind.Unknown || r.IsDedicated == expectDedicated)
                && !HasContradictingHardwareId(gpu, r))
            .ToList();

        if (sameVendorRoleInventory == 1 && compatibleReadings.Count == 1)
        {
            ElevatedGpuSensorReading candidate = compatibleReadings[0];
            bool nameConsistent = candidate.Name.Equals(gpu.Name, StringComparison.OrdinalIgnoreCase)
                || candidate.Name.Contains(gpu.Name, StringComparison.OrdinalIgnoreCase)
                || gpu.Name.Contains(candidate.Name, StringComparison.OrdinalIgnoreCase);

            // If both sides have verified non-matching PCI Vendor/Device IDs, reject (replacement or different model).
            bool pciIdContradiction = gpu.PciVendorId.HasValue && candidate.PciVendorId.HasValue && gpu.PciVendorId != candidate.PciVendorId
                || (gpu.PciDeviceId.HasValue && candidate.PciDeviceId.HasValue && gpu.PciDeviceId != candidate.PciDeviceId);

            if (!pciIdContradiction && (nameConsistent || allInventory.Count(g => g.Vendor.Equals(gpu.Vendor, StringComparison.OrdinalIgnoreCase)) == 1))
            {
                return (candidate, null);
            }
        }

        bool anyVendorReadingPresent = readings.Any(r => r.Vendor.Equals(gpu.Vendor, StringComparison.OrdinalIgnoreCase));
        if (anyVendorReadingPresent)
        {
            return (null, "Unable to establish a unique hardware identity match between Windows DXGI and the vendor GPU API; vendor telemetry attribution withheld to avoid cross-device mixing.");
        }

        return (null, null);
    }

    private static bool Different(string? first, string? second) =>
        first is not null && second is not null && !string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static bool HasContradictingHardwareId(GpuDeviceInfo gpu, ElevatedGpuSensorReading reading)
    {
        if (!string.IsNullOrWhiteSpace(gpu.PnpDeviceId)
            && !string.IsNullOrWhiteSpace(reading.PnpDeviceId)
            && !gpu.PnpDeviceId.Equals(reading.PnpDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(gpu.PciBusId)
            && !string.IsNullOrWhiteSpace(reading.PciBusId)
            && !gpu.PciBusId.Equals(reading.PciBusId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return (gpu.PciVendorId.HasValue && reading.PciVendorId.HasValue && gpu.PciVendorId != reading.PciVendorId)
            || (gpu.PciDeviceId.HasValue && reading.PciDeviceId.HasValue && gpu.PciDeviceId != reading.PciDeviceId);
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

    private sealed record WmiVideoController(
        string Name,
        string? DriverVersion,
        string? DriverDate,
        long? AdapterRamBytes,
        string? PnpDeviceId,
        string? PciBusId,
        uint? PciVendorId,
        uint? PciDeviceId,
        uint? PciSubsystemId);

    private static List<WmiVideoController> QueryWmiVideoControllers()
    {
        var list = new List<WmiVideoController>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, DriverVersion, DriverDate, AdapterRAM, PNPDeviceID FROM Win32_VideoController");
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
                    string? pnpId = obj["PNPDeviceID"]?.ToString()?.Trim();
                    string? pciBusId = !string.IsNullOrWhiteSpace(pnpId) ? TryGetPassivePciBusId(pnpId) : null;
                    var (pciVen, pciDev, pciSubsys) = ParsePciTokens(pnpId);

                    list.Add(new WmiVideoController(name, driverVer, formattedDate, ram, pnpId, pciBusId, pciVen, pciDev, pciSubsys));
                }
            }
        }
        catch
        {
            // Optional WMI driver metadata.
        }
        return list;
    }

    private static WmiVideoController? MatchWmiControllerConservatively(
        List<WmiVideoController> wmiDrivers,
        List<(string Name, string Vendor, GpuAdapterKind Kind, string? Luid, long? DedicatedBytes, long? SharedBytes, uint? PciVendorId, uint? PciDeviceId, uint? PciSubsystemId)> allDxgi,
        (string Name, string Vendor, GpuAdapterKind Kind, string? Luid, long? DedicatedBytes, long? SharedBytes, uint? PciVendorId, uint? PciDeviceId, uint? PciSubsystemId) current)
    {
        if (wmiDrivers.Count == 0) return null;

        // 1. Unique match on (PciVendorId, PciDeviceId, PciSubsystemId)
        if (current.PciVendorId.HasValue && current.PciDeviceId.HasValue && current.PciSubsystemId.HasValue)
        {
            int dxgiCount = allDxgi.Count(x =>
                x.PciVendorId == current.PciVendorId
                && x.PciDeviceId == current.PciDeviceId
                && x.PciSubsystemId == current.PciSubsystemId);
            var wmiMatches = wmiDrivers.Where(w =>
                w.PciVendorId == current.PciVendorId
                && w.PciDeviceId == current.PciDeviceId
                && w.PciSubsystemId == current.PciSubsystemId).ToList();
            if (dxgiCount == 1 && wmiMatches.Count == 1)
            {
                return wmiMatches[0];
            }
        }

        // 2. Unique match on (PciVendorId, PciDeviceId)
        if (current.PciVendorId.HasValue && current.PciDeviceId.HasValue)
        {
            int dxgiCount = allDxgi.Count(x =>
                x.PciVendorId == current.PciVendorId
                && x.PciDeviceId == current.PciDeviceId);
            var wmiMatches = wmiDrivers.Where(w =>
                w.PciVendorId == current.PciVendorId
                && w.PciDeviceId == current.PciDeviceId).ToList();
            if (dxgiCount == 1 && wmiMatches.Count == 1)
            {
                var match = wmiMatches[0];
                return current.PciSubsystemId.HasValue && match.PciSubsystemId.HasValue && current.PciSubsystemId != match.PciSubsystemId ? null : match;
            }
            if (dxgiCount > 1 || wmiMatches.Count > 1)
            {
                // Multiple physically identical GPUs: do NOT guess which DXGI LUID maps to which WMI PnP instance.
                // Return driver metadata only (stripped of PnP/PCI identity) if all matching controllers share the same driver version.
                string? sharedVer = wmiMatches.Select(w => w.DriverVersion).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
                    ? wmiMatches[0].DriverVersion : null;
                string? sharedDate = wmiMatches.Select(w => w.DriverDate).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
                    ? wmiMatches[0].DriverDate : null;
                return sharedVer is not null || sharedDate is not null
                    ? new WmiVideoController(current.Name, sharedVer, sharedDate, null, null, null, null, null, null)
                    : null;
            }
        }

        // 3. Unique name match across BOTH DXGI and WMI
        int dxgiNameCount = allDxgi.Count(x => x.Name.Equals(current.Name, StringComparison.OrdinalIgnoreCase));
        var wmiNameMatches = wmiDrivers.Where(w =>
            w.Name.Equals(current.Name, StringComparison.OrdinalIgnoreCase)
            || w.Name.Contains(current.Name, StringComparison.OrdinalIgnoreCase)
            || current.Name.Contains(w.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (dxgiNameCount == 1 && wmiNameMatches.Count == 1)
        {
            var match = wmiNameMatches[0];
            if ((current.PciVendorId.HasValue && match.PciVendorId.HasValue && current.PciVendorId != match.PciVendorId)
                || (current.PciDeviceId.HasValue && match.PciDeviceId.HasValue && current.PciDeviceId != match.PciDeviceId))
                return null;
            return match;
        }

        return null;
    }

    private static (uint? VendorId, uint? DeviceId, uint? SubsystemId) ParsePciTokens(string? pnpDeviceId)
    {
        if (string.IsNullOrWhiteSpace(pnpDeviceId))
        {
            return (null, null, null);
        }

        uint? ven = TryParseHex(pnpDeviceId, "VEN_", 4);
        uint? dev = TryParseHex(pnpDeviceId, "DEV_", 4);
        uint? subsys = TryParseHex(pnpDeviceId, "SUBSYS_", 8);
        return (ven, dev, subsys);
    }

    private static uint? TryParseHex(string input, string prefix, int hexLen)
    {
        int idx = input.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0 || idx + prefix.Length + hexLen > input.Length)
        {
            return null;
        }
        ReadOnlySpan<char> slice = input.AsSpan(idx + prefix.Length, hexLen);
        return uint.TryParse(slice, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uint val)
            ? val
            : null;
    }

    private static string? TryGetPassivePciBusId(string pnpDeviceId)
    {
        try
        {
            if (NativeMethods.CM_Locate_DevNodeW(out uint devInst, pnpDeviceId, 0) != 0)
            {
                return null;
            }
            if (!TryReadDevNodeUInt32(devInst, NativeMethods.DevPKeyDeviceBusNumber, out uint bus)
                || !TryReadDevNodeUInt32(devInst, NativeMethods.DevPKeyDeviceAddress, out uint address))
            {
                return null;
            }
            uint device = (address >> 16) & 0xFFFF;
            uint function = address & 0xFFFF;
            return $"0000:{bus:x2}:{device:x2}.{function:x1}";
        }
        catch
        {
            return null;
        }
    }

    private static bool TryReadDevNodeUInt32(uint devInst, NativeMethods.DevPropKey key, out uint value)
    {
        value = 0;
        uint propType = 0;
        uint bufSize = 4;
        IntPtr buf = Marshal.AllocHGlobal(4);
        try
        {
            if (NativeMethods.CM_Get_DevNode_PropertyW(devInst, ref key, out propType, buf, ref bufSize, 0) == 0 && bufSize >= 4)
            {
                value = (uint)Marshal.ReadInt32(buf, 0);
                return true;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
        return false;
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
