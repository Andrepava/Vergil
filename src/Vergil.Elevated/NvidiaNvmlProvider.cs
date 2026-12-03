using System.Runtime.InteropServices;
using System.Text;
using Vergil.Core.Privilege;
using Vergil.Core.Telemetry;

namespace Vergil.Elevated;

/// <summary>
/// Read-only GPU telemetry provider using the official NVIDIA Management Library (NVML)
/// shipped in C:\Windows\System32\nvml.dll by official NVIDIA drivers.
/// Never wakes sleeping (D3) dedicated NVIDIA GPUs: checks Windows PnP D0 state before
/// initializing NVML or querying devices.
/// </summary>
internal sealed class NvidiaNvmlProvider : IDisposable
{
    private const string DataSourceLabel = "Vergil.Elevated (Official NVIDIA NVML / nvml.dll)";
    private const int NvmlSuccess = 0;
    private const uint NvmlTemperatureGpu = 0;
    private const uint NvmlTemperatureThresholdShutdown = 0;
    private const uint NvmlTemperatureThresholdSlowdown = 1;
    private const uint NvmlClockGraphics = 0;
    private const uint NvmlClockMem = 2;

    private bool _initialized;
    private bool _dllChecked;
    private bool _dllAvailable;

    public void Sample(
        IReadOnlyList<AdvancedSensorProvider.DisplayAdapterPowerState> displayD0States,
        List<ElevatedGpuSensorReading> gpus,
        List<ElevatedFanReading> fans,
        List<string> notes)
    {
        // Determine NVIDIA display adapters known from Windows PnP/WMI before touching nvml.dll.
        var nvidiaAdapters = displayD0States
            .Where(a => a.Vendor.Equals("NVIDIA", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // If Windows PnP reports all NVIDIA GPUs are currently in low-power D3 sleep, skip nvmlInit_v2 completely
        // so we do not wake the dedicated GPU on hybrid laptops.
        if (nvidiaAdapters.Count > 0 && nvidiaAdapters.All(a => !a.IsD0))
        {
            foreach (var adapter in nvidiaAdapters)
            {
                gpus.Add(new ElevatedGpuSensorReading(
                    Name: adapter.Name,
                    Vendor: "NVIDIA",
                    IsDedicated: true,
                    WasSkippedAsAsleep: true,
                    TemperatureC: null,
                    HotspotTemperatureC: null,
                    UtilizationPercent: null,
                    CoreClockMHz: null,
                    MemoryClockMHz: null,
                    PowerW: null,
                    FanSpeedRpm: null,
                    DataSource: "Windows PnP Power State (Skipped D3 Sleep)",
                    PnpDeviceId: adapter.PnpDeviceId,
                    PciBusId: adapter.PciBusId,
                    AdapterUuid: null,
                    PciVendorId: adapter.PciVendorId,
                    PciDeviceId: adapter.PciDeviceId));
            }
            return;
        }

        if (!EnsureInitialized(notes))
        {
            return;
        }

        try
        {
            if (nvmlDeviceGetCount_v2(out uint count) != NvmlSuccess || count == 0)
            {
                return;
            }

            for (uint i = 0; i < count; i++)
            {
                if (nvmlDeviceGetHandleByIndex_v2(i, out IntPtr device) != NvmlSuccess || device == IntPtr.Zero)
                {
                    continue;
                }

                string name = ReadDeviceName(device, i);
                var (pciBusId, pciVenId, pciDevId) = TryReadPciInfo(device);
                string? uuid = TryReadDeviceUuid(device);

                // V-19: Match per-adapter PnP power/identity strictly by PCI Bus ID (never colliding on identical names).
                AdvancedSensorProvider.DisplayAdapterPowerState? matchedPnp = MatchDisplayAdapter(nvidiaAdapters, pciBusId, name);
                string? pnpDeviceId = matchedPnp?.PnpDeviceId;

                if (matchedPnp is { IsD0: false })
                {
                    gpus.Add(new ElevatedGpuSensorReading(
                        Name: name,
                        Vendor: "NVIDIA",
                        IsDedicated: true,
                        WasSkippedAsAsleep: true,
                        TemperatureC: null,
                        HotspotTemperatureC: null,
                        UtilizationPercent: null,
                        CoreClockMHz: null,
                        MemoryClockMHz: null,
                        PowerW: null,
                        FanSpeedRpm: null,
                        DataSource: "Windows PnP Power State (Skipped D3 Sleep)",
                        PnpDeviceId: pnpDeviceId,
                        PciBusId: pciBusId ?? matchedPnp.PciBusId,
                        AdapterUuid: uuid,
                        PciVendorId: pciVenId ?? matchedPnp.PciVendorId,
                        PciDeviceId: pciDevId ?? matchedPnp.PciDeviceId));
                    continue;
                }

                double? tempC = null;
                if (nvmlDeviceGetTemperature(device, NvmlTemperatureGpu, out uint rawTemp) == NvmlSuccess
                    && TelemetryValidator.IsPlausibleOperatingTemperatureC(rawTemp))
                {
                    tempC = rawTemp;
                }

                // V-28: Query device-reported NVML thermal slowdown/shutdown limit when supported by driver.
                var (criticalTempC, criticalTempSource) = TryReadCriticalTemperatureThreshold(device);

                double? coreClockMHz = null;
                if (nvmlDeviceGetClockInfo(device, NvmlClockGraphics, out uint rawCore) == NvmlSuccess
                    && rawCore > 0 && rawCore <= 10000)
                {
                    coreClockMHz = rawCore;
                }

                double? memClockMHz = null;
                if (nvmlDeviceGetClockInfo(device, NvmlClockMem, out uint rawMem) == NvmlSuccess
                    && rawMem > 0 && rawMem <= 20000)
                {
                    memClockMHz = rawMem;
                }

                double? powerW = null;
                if (nvmlDeviceGetPowerUsage(device, out uint rawMw) == NvmlSuccess)
                {
                    double watts = rawMw / 1000.0;
                    if (watts >= 0.05 && watts <= 1500.0)
                    {
                        powerW = Math.Round(watts, 2);
                    }
                }

                double? utilPct = null;
                if (nvmlDeviceGetUtilizationRates(device, out NvmlUtilization util) == NvmlSuccess
                    && util.Gpu <= 100)
                {
                    utilPct = util.Gpu;
                }

                double? fanRpm = TryReadFanRpm(device);
                if (fanRpm.HasValue)
                {
                    fans.Add(new ElevatedFanReading(name, "GPU Fan 0", fanRpm.Value, DataSourceLabel, IsMeasuredTachometer: true));
                }

                gpus.Add(new ElevatedGpuSensorReading(
                    Name: name,
                    Vendor: "NVIDIA",
                    IsDedicated: true,
                    WasSkippedAsAsleep: false,
                    TemperatureC: tempC,
                    HotspotTemperatureC: null,
                    UtilizationPercent: utilPct,
                    CoreClockMHz: coreClockMHz,
                    MemoryClockMHz: memClockMHz,
                    PowerW: powerW,
                    FanSpeedRpm: fanRpm,
                    DataSource: DataSourceLabel,
                    PnpDeviceId: pnpDeviceId,
                    PciBusId: pciBusId ?? matchedPnp?.PciBusId,
                    AdapterUuid: uuid,
                    PciVendorId: pciVenId ?? matchedPnp?.PciVendorId,
                    PciDeviceId: pciDevId ?? matchedPnp?.PciDeviceId,
                    CriticalTemperatureC: criticalTempC,
                    CriticalTemperatureSource: criticalTempSource));
            }
        }
        catch (Exception ex)
        {
            notes.Add($"Official NVIDIA NVML query skipped: {ex.Message}");
        }
    }

    private static AdvancedSensorProvider.DisplayAdapterPowerState? MatchDisplayAdapter(
        List<AdvancedSensorProvider.DisplayAdapterPowerState> nvidiaAdapters,
        string? pciBusId,
        string nvmlName)
    {
        if (!string.IsNullOrWhiteSpace(pciBusId))
        {
            var bdfMatches = nvidiaAdapters
                .Where(a => !string.IsNullOrWhiteSpace(a.PciBusId)
                    && a.PciBusId.Equals(pciBusId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (bdfMatches.Count == 1)
            {
                return bdfMatches[0];
            }
        }

        // Only fall back to name if there is strictly a single NVIDIA adapter in Windows PnP.
        if (nvidiaAdapters.Count == 1)
        {
            var single = nvidiaAdapters[0];
            if (single.Name.Contains(nvmlName, StringComparison.OrdinalIgnoreCase)
                || nvmlName.Contains(single.Name, StringComparison.OrdinalIgnoreCase))
            {
                return single;
            }
        }

        return null;
    }

    private static (string? PciBusId, uint? PciVendorId, uint? PciDeviceId) TryReadPciInfo(IntPtr device)
    {
        try
        {
            if (nvmlDeviceGetPciInfo_v3(device, out NvmlPciInfo pci) == NvmlSuccess)
            {
                string busId = $"{pci.Domain:x4}:{pci.Bus:x2}:{pci.Device:x2}.0";
                uint ven = pci.PciDeviceId & 0xFFFFu;
                uint dev = (pci.PciDeviceId >> 16) & 0xFFFFu;
                return (busId, ven > 0 ? ven : null, dev > 0 ? dev : null);
            }
        }
        catch
        {
            // Older NVML DLLs may not export v3; fall back cleanly.
        }
        return (null, null, null);
    }

    private static string? TryReadDeviceUuid(IntPtr device)
    {
        try
        {
            byte[] buf = new byte[96];
            if (nvmlDeviceGetUUID(device, buf, (uint)buf.Length) == NvmlSuccess)
            {
                int nul = Array.IndexOf(buf, (byte)0);
                string decoded = Encoding.ASCII.GetString(buf, 0, nul >= 0 ? nul : buf.Length).Trim();
                if (!string.IsNullOrWhiteSpace(decoded))
                {
                    return decoded;
                }
            }
        }
        catch
        {
            // Optional UUID metadata.
        }
        return null;
    }

    private static (double? TempC, string? Source) TryReadCriticalTemperatureThreshold(IntPtr device)
    {
        try
        {
            if (nvmlDeviceGetTemperatureThreshold(device, NvmlTemperatureThresholdSlowdown, out uint slowdownC) == NvmlSuccess
                && slowdownC >= 60 && slowdownC <= 130)
            {
                return (slowdownC, "Official NVIDIA NVML (Hardware Slowdown Threshold)");
            }

            if (nvmlDeviceGetTemperatureThreshold(device, NvmlTemperatureThresholdShutdown, out uint shutdownC) == NvmlSuccess
                && shutdownC >= 60 && shutdownC <= 130)
            {
                return (shutdownC, "Official NVIDIA NVML (Hardware Shutdown Threshold)");
            }
        }
        catch
        {
            // Optional device-specific thermal limit.
        }
        return (null, null);
    }

    private bool EnsureInitialized(List<string> notes)
    {
        if (_initialized)
        {
            return true;
        }

        if (!_dllChecked)
        {
            _dllChecked = true;
            _dllAvailable = File.Exists(Path.Combine(Environment.SystemDirectory, "nvml.dll"));
        }

        if (!_dllAvailable)
        {
            return false;
        }

        try
        {
            int rc = nvmlInit_v2();
            if (rc == NvmlSuccess)
            {
                _initialized = true;
                return true;
            }
            notes.Add($"Official NVIDIA NVML initialization returned status code {rc}.");
            return false;
        }
        catch (Exception ex)
        {
            notes.Add($"Official NVIDIA NVML unavailable: {ex.Message}");
            _dllAvailable = false;
            return false;
        }
    }

    private static string ReadDeviceName(IntPtr device, uint index)
    {
        byte[] buf = new byte[128];
        if (nvmlDeviceGetName(device, buf, (uint)buf.Length) == NvmlSuccess)
        {
            int nul = Array.IndexOf(buf, (byte)0);
            string decoded = Encoding.ASCII.GetString(buf, 0, nul >= 0 ? nul : buf.Length).Trim();
            if (!string.IsNullOrWhiteSpace(decoded))
            {
                return decoded;
            }
        }
        return $"NVIDIA GPU {index}";
    }

    private static double? TryReadFanRpm(IntPtr device)
    {
        try
        {
            var info = new NvmlFanSpeedInfo
            {
                Version = (uint)(Marshal.SizeOf<NvmlFanSpeedInfo>() | (1 << 24)),
                Fan = 0,
                Speed = 0
            };

            if (nvmlDeviceGetFanSpeedRPM(device, ref info) == NvmlSuccess
                && info.Speed <= 20000)
            {
                return info.Speed;
            }
        }
        catch
        {
            // nvmlDeviceGetFanSpeedRPM is unsupported on older drivers or EC-controlled laptop GPUs.
        }
        return null;
    }

    public void Dispose()
    {
        if (_initialized)
        {
            _initialized = false;
            try { _ = nvmlShutdown(); } catch { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlFanSpeedInfo
    {
        public uint Version;
        public uint Fan;
        public uint Speed;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct NvmlPciInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)]
        public string BusIdLegacy;
        public uint Domain;
        public uint Bus;
        public uint Device;
        public uint PciDeviceId;
        public uint PciSubSystemId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string BusId;
    }

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetCount_v2(out uint deviceCount);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetName(IntPtr device, [Out] byte[] name, uint length);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetTemperature(IntPtr device, uint sensorType, out uint temp);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetClockInfo(IntPtr device, uint clockType, out uint clockMHz);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint powerMilliwatts);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetFanSpeedRPM(IntPtr device, ref NvmlFanSpeedInfo fanSpeed);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetPciInfo_v3(IntPtr device, out NvmlPciInfo pci);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetUUID(IntPtr device, [Out] byte[] uuid, uint length);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int nvmlDeviceGetTemperatureThreshold(IntPtr device, uint thresholdType, out uint temp);
}
