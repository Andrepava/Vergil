using System.Runtime.InteropServices;
using Vergil.Core.Privilege;
using Vergil.Core.Telemetry;

namespace Vergil.Elevated;

/// <summary>
/// Read-only AMD GPU (and verified APU PMLog) telemetry provider using the official
/// AMD Display Library 2 (C:\Windows\System32\atiadlxx.dll) shipped by AMD Radeon drivers.
/// Zero PawnIO or third-party kernel drivers required.
/// </summary>
internal sealed class AmdAdlProvider : IDisposable
{
    private const string DataSourceLabel = "Vergil.Elevated (Official AMD ADL2 / atiadlxx.dll)";
    private const string ApuCpuDataSourceLabel = "Vergil.Elevated (Official AMD ADL2 PMLog APU)";
    private const int AdlOk = 0;
    private const int AmdVendorId = 0x1002;
    private const int AdlMaxPath = 256;
    private const int AdlPmLogMaxSensors = 256;
    private const int AdlFanCtrlSpeedTypeRpm = 2;

    // Official AMD ADL_PMLOG_SENSORS indices (from adl_defines.h)
    private const int PmLogClkGfxClk = 1;
    private const int PmLogClkMemClk = 2;
    private const int PmLogTemperatureEdge = 8;
    private const int PmLogFanRpm = 14;
    private const int PmLogSocPower = 17;
    private const int PmLogInfoActivityGfx = 19;
    private const int PmLogAsicPower = 23;
    private const int PmLogTemperatureHotspot = 27;
    private const int PmLogTemperatureGfx = 28;
    private const int PmLogGfxPower = 30;
    private const int PmLogTemperatureCpu = 32;
    private const int PmLogCpuPower = 33;
    private const int PmLogBoardPower = 73;

    // ADLODNTemperatureType
    private const int OdnTempEdge = 1;
    private const int OdnTempHotspot = 7;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr AdlMainMallocCallback(int size);

    // Keep callback delegate rooted for lifetime of ADL2 context.
    private readonly AdlMainMallocCallback _mallocCallback = size => Marshal.AllocHGlobal(size);

    private IntPtr _context = IntPtr.Zero;
    private bool _dllChecked;
    private bool _dllAvailable;

    public void Sample(
        DateTimeOffset timestamp,
        IReadOnlyList<AdvancedSensorProvider.DisplayAdapterPowerState> displayD0States,
        List<ElevatedGpuSensorReading> gpus,
        List<ElevatedFanReading> fans,
        List<string> notes,
        ref double? apuCpuTempC,
        ref string? apuCpuTempSource,
        ref double? apuCpuPowerW,
        ref string? apuCpuPowerSource)
    {
        var amdAdapters = displayD0States
            .Where(a => a.Vendor.Equals("AMD", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (!EnsureInitialized(notes))
        {
            return;
        }

        try
        {
            if (ADL2_Adapter_NumberOfAdapters_Get(_context, out int numAdapters) != AdlOk || numAdapters <= 0)
            {
                return;
            }

            int infoSize = Marshal.SizeOf<AdlAdapterInfo>();
            IntPtr buffer = Marshal.AllocHGlobal(infoSize * numAdapters);
            var seenBdf = new HashSet<(int Bus, int Dev, int Func)>();

            try
            {
                if (ADL2_Adapter_AdapterInfo_Get(_context, buffer, infoSize * numAdapters) != AdlOk)
                {
                    return;
                }

                for (int i = 0; i < numAdapters; i++)
                {
                    var info = Marshal.PtrToStructure<AdlAdapterInfo>(IntPtr.Add(buffer, i * infoSize));
                    if (info.VendorID != AmdVendorId || info.Exist == 0)
                    {
                        continue;
                    }

                    // Deduplicate logical display heads belonging to the same physical PCI GPU.
                    if (!seenBdf.Add((info.BusNumber, info.DeviceNumber, info.FunctionNumber)))
                    {
                        continue;
                    }

                    string name = string.IsNullOrWhiteSpace(info.AdapterName)
                        ? "AMD Radeon Graphics"
                        : info.AdapterName.Trim();

                    bool isIntegrated = name.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("Radeon Graphics", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("Vega", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("680M", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("780M", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("890M", StringComparison.OrdinalIgnoreCase);
                    bool isDedicated = !isIntegrated;

                    string? pciBusId = info.BusNumber >= 0 && info.DeviceNumber >= 0 && info.FunctionNumber >= 0
                        ? $"0000:{info.BusNumber:x2}:{info.DeviceNumber:x2}.{info.FunctionNumber:x1}"
                        : null;
                    string? rawPnp = string.IsNullOrWhiteSpace(info.PNPString) ? null : info.PNPString.Trim();
                    var (pnpVen, pnpDev) = AdvancedSensorProvider.ParsePciVendorAndDeviceIds(rawPnp);

                    AdvancedSensorProvider.DisplayAdapterPowerState? matchedPnp = MatchAmdDisplayAdapter(amdAdapters, rawPnp, pciBusId, name);
                    string? resolvedPnp = matchedPnp?.PnpDeviceId ?? rawPnp;
                    uint? resolvedVen = (uint)info.VendorID > 0 ? (uint)info.VendorID : (pnpVen ?? matchedPnp?.PciVendorId);
                    uint? resolvedDev = pnpDev ?? matchedPnp?.PciDeviceId;

                    if (isDedicated && matchedPnp is { IsD0: false })
                    {
                        gpus.Add(new ElevatedGpuSensorReading(
                            Name: name,
                            Vendor: "AMD",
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
                            PnpDeviceId: resolvedPnp,
                            PciBusId: pciBusId ?? matchedPnp.PciBusId,
                            AdapterUuid: null,
                            PciVendorId: resolvedVen,
                            PciDeviceId: resolvedDev));
                        continue;
                    }

                    double? tempC = null;
                    double? hotspotC = null;
                    double? coreClockMHz = null;
                    double? memClockMHz = null;
                    double? powerW = null;
                    double? utilPct = null;
                    double? fanRpm = null;

                    // 1. Primary path: official ADL2 PMLog (modern Radeon dGPUs & Ryzen Radeon APUs)
                    TryQueryPmLog(
                        info.AdapterIndex,
                        timestamp,
                        ref tempC,
                        ref hotspotC,
                        ref coreClockMHz,
                        ref memClockMHz,
                        ref powerW,
                        ref utilPct,
                        ref fanRpm,
                        ref apuCpuTempC,
                        ref apuCpuTempSource,
                        ref apuCpuPowerW,
                        ref apuCpuPowerSource);

                    // 2. Fallback paths: OverdriveN -> Overdrive6 -> Overdrive5 for any still-missing metrics
                    TryQueryOverdriveFallbacks(
                        info.AdapterIndex,
                        ref tempC,
                        ref hotspotC,
                        ref coreClockMHz,
                        ref memClockMHz,
                        ref powerW,
                        ref utilPct,
                        ref fanRpm);

                    if (fanRpm.HasValue)
                    {
                        fans.Add(new ElevatedFanReading(name, "GPU Fan", fanRpm.Value, DataSourceLabel, IsMeasuredTachometer: true));
                    }

                    gpus.Add(new ElevatedGpuSensorReading(
                        Name: name,
                        Vendor: "AMD",
                        IsDedicated: isDedicated,
                        WasSkippedAsAsleep: false,
                        TemperatureC: tempC,
                        HotspotTemperatureC: hotspotC,
                        UtilizationPercent: utilPct,
                        CoreClockMHz: coreClockMHz,
                        MemoryClockMHz: memClockMHz,
                        PowerW: powerW,
                        FanSpeedRpm: fanRpm,
                        DataSource: DataSourceLabel,
                        PnpDeviceId: resolvedPnp,
                        PciBusId: pciBusId ?? matchedPnp?.PciBusId,
                        AdapterUuid: null,
                        PciVendorId: resolvedVen,
                        PciDeviceId: resolvedDev));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception ex)
        {
            notes.Add($"Official AMD ADL2 query skipped: {ex.Message}");
        }
    }

    private static AdvancedSensorProvider.DisplayAdapterPowerState? MatchAmdDisplayAdapter(
        List<AdvancedSensorProvider.DisplayAdapterPowerState> amdAdapters,
        string? pnpId,
        string? pciBusId,
        string adapterName)
    {
        if (!string.IsNullOrWhiteSpace(pnpId))
        {
            var exact = amdAdapters
                .Where(a => a.PnpDeviceId.Equals(pnpId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (exact.Count == 1) return exact[0];
        }

        if (!string.IsNullOrWhiteSpace(pciBusId))
        {
            var bdf = amdAdapters
                .Where(a => !string.IsNullOrWhiteSpace(a.PciBusId)
                    && a.PciBusId.Equals(pciBusId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (bdf.Count == 1) return bdf[0];
        }

        if (amdAdapters.Count == 1)
        {
            var single = amdAdapters[0];
            if (single.Name.Contains(adapterName, StringComparison.OrdinalIgnoreCase)
                || adapterName.Contains(single.Name, StringComparison.OrdinalIgnoreCase))
            {
                return single;
            }
        }

        return null;
    }

    private void TryQueryPmLog(
        int adapterIndex,
        DateTimeOffset timestamp,
        ref double? tempC,
        ref double? hotspotC,
        ref double? coreClockMHz,
        ref double? memClockMHz,
        ref double? powerW,
        ref double? utilPct,
        ref double? fanRpm,
        ref double? apuCpuTempC,
        ref string? apuCpuTempSource,
        ref double? apuCpuPowerW,
        ref string? apuCpuPowerSource)
    {
        try
        {
            var output = new AdlPmLogDataOutput
            {
                Size = Marshal.SizeOf<AdlPmLogDataOutput>(),
                Sensors = new AdlSingleSensorData[AdlPmLogMaxSensors]
            };

            if (ADL2_New_QueryPMLogData_Get(_context, adapterIndex, ref output) != AdlOk || output.Sensors is null)
            {
                return;
            }

            if (TryReadPmSensor(output.Sensors, PmLogTemperatureEdge, out int edgeT)
                && TelemetryValidator.IsPlausibleOperatingTemperatureC(edgeT))
            {
                tempC = edgeT;
            }
            else if (TryReadPmSensor(output.Sensors, PmLogTemperatureGfx, out int gfxT)
                && TelemetryValidator.IsPlausibleOperatingTemperatureC(gfxT))
            {
                tempC = gfxT;
            }

            if (TryReadPmSensor(output.Sensors, PmLogTemperatureHotspot, out int hotT)
                && TelemetryValidator.IsPlausibleOperatingTemperatureC(hotT))
            {
                hotspotC = hotT;
            }

            if (TryReadPmSensor(output.Sensors, PmLogClkGfxClk, out int gfxClk) && gfxClk > 0 && gfxClk <= 10000)
            {
                coreClockMHz = gfxClk;
            }

            if (TryReadPmSensor(output.Sensors, PmLogClkMemClk, out int memClk) && memClk > 0 && memClk <= 20000)
            {
                memClockMHz = memClk;
            }

            // Prefer ASIC / GFX / Board / SoC power (non-zero positive watts only)
            if (TryReadPmSensor(output.Sensors, PmLogAsicPower, out int asicW) && asicW > 0 && asicW <= 1500)
            {
                powerW = asicW;
            }
            else if (TryReadPmSensor(output.Sensors, PmLogGfxPower, out int gfxW) && gfxW > 0 && gfxW <= 1500)
            {
                powerW = gfxW;
            }
            else if (TryReadPmSensor(output.Sensors, PmLogBoardPower, out int boardW) && boardW > 0 && boardW <= 1500)
            {
                powerW = boardW;
            }
            else if (TryReadPmSensor(output.Sensors, PmLogSocPower, out int socW) && socW > 0 && socW <= 1500)
            {
                powerW = socW;
            }

            if (TryReadPmSensor(output.Sensors, PmLogInfoActivityGfx, out int act) && act >= 0 && act <= 100)
            {
                utilPct = act;
            }

            if (TryReadPmSensor(output.Sensors, PmLogFanRpm, out int rpm) && rpm >= 0 && rpm <= 20000)
            {
                fanRpm = rpm;
            }

            // Official AMD APU driver CPU temperature & power (strictly validated through TelemetryValidator; never accepts 0 °C / 0 W).
            if (!apuCpuTempC.HasValue && TryReadPmSensor(output.Sensors, PmLogTemperatureCpu, out int rawCpuT))
            {
                var validated = TelemetryValidator.ValidateCpuTemperature(
                    "cpu:0", "cpu:temperature:primary", rawCpuT, timestamp, ApuCpuDataSourceLabel, isVerifiedCpuThermalSource: true);
                if (validated.Availability == MetricAvailabilityState.Available && validated.Value.HasValue)
                {
                    apuCpuTempC = validated.Value.Value;
                    apuCpuTempSource = ApuCpuDataSourceLabel;
                }
            }

            if (!apuCpuPowerW.HasValue && TryReadPmSensor(output.Sensors, PmLogCpuPower, out int rawCpuW))
            {
                var validated = TelemetryValidator.ValidateCpuPackagePower(
                    "cpu:0", "cpu:power:package", rawCpuW, timestamp, ApuCpuDataSourceLabel, isVerifiedCpuPowerSource: true);
                if (validated.Availability == MetricAvailabilityState.Available && validated.Value.HasValue)
                {
                    apuCpuPowerW = validated.Value.Value;
                    apuCpuPowerSource = ApuCpuDataSourceLabel;
                }
            }
        }
        catch
        {
            // PMLog unsupported on older AMD drivers; Overdrive fallbacks will run next.
        }
    }

    private void TryQueryOverdriveFallbacks(
        int adapterIndex,
        ref double? tempC,
        ref double? hotspotC,
        ref double? coreClockMHz,
        ref double? memClockMHz,
        ref double? powerW,
        ref double? utilPct,
        ref double? fanRpm)
    {
        try
        {
            if (!tempC.HasValue
                && ADL2_OverdriveN_Temperature_Get(_context, adapterIndex, OdnTempEdge, out int rawMilliEdge) == AdlOk)
            {
                double t = rawMilliEdge / 1000.0;
                if (TelemetryValidator.IsPlausibleOperatingTemperatureC(t))
                {
                    tempC = Math.Round(t, 2);
                }
            }

            if (!hotspotC.HasValue
                && ADL2_OverdriveN_Temperature_Get(_context, adapterIndex, OdnTempHotspot, out int rawMilliHot) == AdlOk)
            {
                double t = rawMilliHot / 1000.0;
                if (TelemetryValidator.IsPlausibleOperatingTemperatureC(t))
                {
                    hotspotC = Math.Round(t, 2);
                }
            }

            if (!coreClockMHz.HasValue || !memClockMHz.HasValue || !utilPct.HasValue)
            {
                var perf = new AdlOdnPerformanceStatus();
                if (ADL2_OverdriveN_PerformanceStatus_Get(_context, adapterIndex, ref perf) == AdlOk)
                {
                    if (!coreClockMHz.HasValue && perf.CoreClock > 0)
                    {
                        double mhz = perf.CoreClock / 100.0;
                        if (mhz > 0 && mhz <= 10000) coreClockMHz = Math.Round(mhz, 1);
                    }
                    if (!memClockMHz.HasValue && perf.MemoryClock > 0)
                    {
                        double mhz = perf.MemoryClock / 100.0;
                        if (mhz > 0 && mhz <= 20000) memClockMHz = Math.Round(mhz, 1);
                    }
                    if (!utilPct.HasValue && perf.GpuActivityPercent >= 0 && perf.GpuActivityPercent <= 100)
                    {
                        utilPct = perf.GpuActivityPercent;
                    }
                }
            }

            if (!powerW.HasValue
                && ADL2_Overdrive6_CurrentPower_Get(_context, adapterIndex, 0, out int rawPower256) == AdlOk
                && rawPower256 > 0)
            {
                double w = rawPower256 / 256.0;
                if (w >= 0.05 && w <= 1500.0)
                {
                    powerW = Math.Round(w, 2);
                }
            }

            if (!tempC.HasValue)
            {
                var od5Temp = new AdlTemperature { Size = Marshal.SizeOf<AdlTemperature>() };
                if (ADL2_Overdrive5_Temperature_Get(_context, adapterIndex, 0, ref od5Temp) == AdlOk)
                {
                    double t = od5Temp.Temperature / 1000.0;
                    if (TelemetryValidator.IsPlausibleOperatingTemperatureC(t))
                    {
                        tempC = Math.Round(t, 2);
                    }
                }
            }

            if (!coreClockMHz.HasValue || !memClockMHz.HasValue || !utilPct.HasValue)
            {
                var act = new AdlPmActivity { Size = Marshal.SizeOf<AdlPmActivity>() };
                if (ADL2_Overdrive5_CurrentActivity_Get(_context, adapterIndex, ref act) == AdlOk)
                {
                    if (!coreClockMHz.HasValue && act.EngineClock > 0)
                    {
                        double mhz = act.EngineClock / 100.0;
                        if (mhz > 0 && mhz <= 10000) coreClockMHz = Math.Round(mhz, 1);
                    }
                    if (!memClockMHz.HasValue && act.MemoryClock > 0)
                    {
                        double mhz = act.MemoryClock / 100.0;
                        if (mhz > 0 && mhz <= 20000) memClockMHz = Math.Round(mhz, 1);
                    }
                    if (!utilPct.HasValue && act.ActivityPercent >= 0 && act.ActivityPercent <= 100)
                    {
                        utilPct = act.ActivityPercent;
                    }
                }
            }

            if (!fanRpm.HasValue)
            {
                var fan = new AdlFanSpeedValue
                {
                    Size = Marshal.SizeOf<AdlFanSpeedValue>(),
                    SpeedType = AdlFanCtrlSpeedTypeRpm
                };
                if (ADL2_Overdrive5_FanSpeed_Get(_context, adapterIndex, 0, ref fan) == AdlOk
                    && fan.FanSpeed >= 0 && fan.FanSpeed <= 20000)
                {
                    fanRpm = fan.FanSpeed;
                }
            }
        }
        catch
        {
            // Ignore unsupported legacy Overdrive entry points on specific adapters.
        }
    }

    private static bool TryReadPmSensor(AdlSingleSensorData[] sensors, int index, out int value)
    {
        if (index >= 0 && index < sensors.Length && sensors[index].Supported != 0)
        {
            value = sensors[index].Value;
            return true;
        }
        value = 0;
        return false;
    }

    private bool EnsureInitialized(List<string> notes)
    {
        if (_context != IntPtr.Zero)
        {
            return true;
        }

        if (!_dllChecked)
        {
            _dllChecked = true;
            _dllAvailable = File.Exists(Path.Combine(Environment.SystemDirectory, "atiadlxx.dll"));
        }

        if (!_dllAvailable)
        {
            return false;
        }

        try
        {
            int rc = ADL2_Main_Control_Create(_mallocCallback, enumConnectedAdapters: 1, out IntPtr ctx);
            if (rc == AdlOk && ctx != IntPtr.Zero)
            {
                _context = ctx;
                return true;
            }
            notes.Add($"Official AMD ADL2 initialization returned status code {rc}.");
            return false;
        }
        catch (Exception ex)
        {
            notes.Add($"Official AMD ADL2 unavailable: {ex.Message}");
            _dllAvailable = false;
            return false;
        }
    }

    public void Dispose()
    {
        if (_context != IntPtr.Zero)
        {
            IntPtr ctx = _context;
            _context = IntPtr.Zero;
            try { _ = ADL2_Main_Control_Destroy(ctx); } catch { }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct AdlAdapterInfo
    {
        public int Size;
        public int AdapterIndex;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string UDID;
        public int BusNumber;
        public int DeviceNumber;
        public int FunctionNumber;
        public int VendorID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string AdapterName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string DisplayName;
        public int Present;
        public int Exist;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string DriverPath;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string DriverPathExt;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string PNPString;
        public int OSDisplayIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlSingleSensorData
    {
        public int Supported;
        public int Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlPmLogDataOutput
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = AdlPmLogMaxSensors)]
        public AdlSingleSensorData[] Sensors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlOdnPerformanceStatus
    {
        public int CoreClock;
        public int MemoryClock;
        public int DcefClock;
        public int GfxClock;
        public int UvdClock;
        public int VceClock;
        public int GpuActivityPercent;
        public int CurrentCorePerformanceLevel;
        public int CurrentMemoryPerformanceLevel;
        public int CurrentDcefPerformanceLevel;
        public int CurrentGfxPerformanceLevel;
        public int UvdPerformanceLevel;
        public int VcePerformanceLevel;
        public int CurrentBusSpeed;
        public int CurrentBusLanes;
        public int MaximumBusLanes;
        public int Vddc;
        public int Vddci;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlTemperature
    {
        public int Size;
        public int Temperature;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlPmActivity
    {
        public int Size;
        public int EngineClock;
        public int MemoryClock;
        public int Vddc;
        public int ActivityPercent;
        public int CurrentPerformanceLevel;
        public int CurrentBusSpeed;
        public int CurrentBusLanes;
        public int MaximumBusLanes;
        public int Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlFanSpeedValue
    {
        public int Size;
        public int SpeedType;
        public int FanSpeed;
        public int Flags;
    }

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_Main_Control_Create(AdlMainMallocCallback callback, int enumConnectedAdapters, out IntPtr context);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_Main_Control_Destroy(IntPtr context);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr context, out int numAdapters);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_Adapter_AdapterInfo_Get(IntPtr context, IntPtr info, int inputSize);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_New_QueryPMLogData_Get(IntPtr context, int adapterIndex, ref AdlPmLogDataOutput output);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_OverdriveN_Temperature_Get(IntPtr context, int adapterIndex, int tempType, out int temperature);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_OverdriveN_PerformanceStatus_Get(IntPtr context, int adapterIndex, ref AdlOdnPerformanceStatus performanceStatus);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_Overdrive6_CurrentPower_Get(IntPtr context, int adapterIndex, int powerType, out int currentValue);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_Overdrive5_Temperature_Get(IntPtr context, int adapterIndex, int thermalControllerIndex, ref AdlTemperature temperature);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_Overdrive5_CurrentActivity_Get(IntPtr context, int adapterIndex, ref AdlPmActivity activity);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ADL2_Overdrive5_FanSpeed_Get(IntPtr context, int adapterIndex, int thermalControllerIndex, ref AdlFanSpeedValue fanSpeedValue);
}
