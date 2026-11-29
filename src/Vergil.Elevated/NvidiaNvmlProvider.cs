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
    private const uint NvmlClockGraphics = 0;
    private const uint NvmlClockMem = 2;

    private bool _initialized;
    private bool _dllChecked;
    private bool _dllAvailable;

    public void Sample(
        IReadOnlyDictionary<string, (string Vendor, bool IsD0)> displayD0States,
        List<ElevatedGpuSensorReading> gpus,
        List<ElevatedFanReading> fans,
        List<string> notes)
    {
        // Determine NVIDIA display adapters known from Windows PnP/WMI before touching nvml.dll.
        var nvidiaAdapters = displayD0States
            .Where(kv => kv.Value.Vendor.Equals("NVIDIA", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // If Windows PnP reports all NVIDIA GPUs are currently in low-power D3 sleep, skip nvmlInit_v2 completely
        // so we do not wake the dedicated GPU on hybrid laptops.
        if (nvidiaAdapters.Count > 0 && nvidiaAdapters.All(kv => !kv.Value.IsD0))
        {
            foreach (var (name, _) in nvidiaAdapters)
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
                    DataSource: "Windows PnP Power State (Skipped D3 Sleep)"));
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

                // Double-check per-adapter PnP sleep state if multiple NVIDIA GPUs exist.
                bool knownAsleep = nvidiaAdapters.Any(kv =>
                    !kv.Value.IsD0
                    && (kv.Key.Contains(name, StringComparison.OrdinalIgnoreCase)
                        || name.Contains(kv.Key, StringComparison.OrdinalIgnoreCase)));
                if (knownAsleep)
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
                        DataSource: "Windows PnP Power State (Skipped D3 Sleep)"));
                    continue;
                }

                double? tempC = null;
                if (nvmlDeviceGetTemperature(device, NvmlTemperatureGpu, out uint rawTemp) == NvmlSuccess
                    && TelemetryValidator.IsPlausibleOperatingTemperatureC(rawTemp))
                {
                    tempC = rawTemp;
                }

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
                    fans.Add(new ElevatedFanReading(name, "GPU Fan 0", fanRpm.Value, DataSourceLabel));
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
                    DataSource: DataSourceLabel));
            }
        }
        catch (Exception ex)
        {
            notes.Add($"Official NVIDIA NVML query skipped: {ex.Message}");
        }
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
}
