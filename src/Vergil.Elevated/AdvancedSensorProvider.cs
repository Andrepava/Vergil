using System.Buffers.Binary;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Vergil.Core.Privilege;
using Vergil.Core.Telemetry;

namespace Vergil.Elevated;

/// <summary>
/// Isolated read-only advanced sensor provider executing strictly inside Vergil.Elevated.
/// Uses exclusively documented Windows APIs and official signed vendor telemetry libraries in System32:
/// - NVIDIA GPUs: Official NVIDIA Management Library (C:\Windows\System32\nvml.dll), gated by PnP D0 sleep checks.
/// - AMD GPUs & verified APU telemetry: Official AMD Display Library 2 (C:\Windows\System32\atiadlxx.dll).
/// - Storage SMART & temperature: Windows Storage WMI (MSFT_StorageReliabilityCounter),
///   IOCTL_STORAGE_QUERY_PROPERTY (StorageDeviceTemperatureProperty), and NVMe SMART Health Info Log (Log Page 0x02).
/// - Zero PawnIO, zero WinRing0, zero LibreHardwareMonitorLib, and zero automatic driver installation.
/// </summary>
internal sealed class AdvancedSensorProvider : IDisposable
{
    private const uint IoCtlStorageQueryProperty = 0x002D1400;
    private const uint StorageDeviceProtocolSpecificProperty = 50;
    private const uint StorageDeviceTemperatureProperty = 52;
    private const uint PropertyStandardQuery = 0;

    private const uint ProtocolTypeNvme = 3;
    private const uint NvmeDataTypeLogPage = 2;
    private const uint NvmeLogPageHealthInfo = 0x02;
    private const int NvmeHealthLogBytes = 512;

    // DEVPKEY_Device_PowerData = {540b947e-8b40-45bc-a8a2-6a0b894cbda2}, pid 30
    private static readonly DevPropKey DevPKeyDevicePowerData = new(new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), 30);
    // DEVPKEY_Device_BusNumber = {a45c254e-df1c-4efd-8020-67d146a850e0}, pid 21
    private static readonly DevPropKey DevPKeyDeviceBusNumber = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 21);
    // DEVPKEY_Device_Address = {a45c254e-df1c-4efd-8020-67d146a850e0}, pid 28 (high 16 bits = PCI device, low 16 bits = PCI function)
    private static readonly DevPropKey DevPKeyDeviceAddress = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 28);

    internal sealed record DisplayAdapterPowerState(
        string Name,
        string Vendor,
        string PnpDeviceId,
        string? PciBusId,
        uint? PciVendorId,
        uint? PciDeviceId,
        bool IsD0);

    private readonly object _sync = new();
    private readonly NvidiaNvmlProvider _nvidia = new();
    private readonly AmdAdlProvider _amd = new();

    private IReadOnlyList<ElevatedStorageSmartReading> _cachedStorageSmart = Array.Empty<ElevatedStorageSmartReading>();
    private DateTimeOffset _lastStorageSmartUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public (bool Installed, string? Version, bool Accessible) ProbePawnIoStatus()
    {
        string? version = ReadPawnIoInstalledVersion();
        bool installed = !string.IsNullOrWhiteSpace(version);
        bool accessible = installed && CheckPawnIoDeviceAccessible();
        return (installed, version, accessible);
    }

    public AdvancedSensorSnapshotPayload Sample(bool allowActiveGpuPolling, bool includeMotherboardFans)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var notes = new List<string>();
        var (pawnInstalled, _, pawnAccessible) = ProbePawnIoStatus();

        double? cpuTemp = null;
        string? cpuTempSource = null;
        double? cpuPower = null;
        string? cpuPowerSource = null;
        bool? cpuThrottling = null;

        var gpus = new List<ElevatedGpuSensorReading>();
        var fans = new List<ElevatedFanReading>();

        lock (_sync)
        {
            // 1. Official GPU vendor APIs (NVIDIA NVML + AMD ADL2), strictly gated behind explicit user opt-in
            //    and Windows PnP D0 power-state checks so sleeping dedicated GPUs remain undisturbed.
            if (allowActiveGpuPolling)
            {
                IReadOnlyList<DisplayAdapterPowerState> displayD0States = QueryDisplayDeviceD0States();
                _nvidia.Sample(displayD0States, gpus, fans, notes);
                _amd.Sample(
                    now,
                    displayD0States,
                    gpus,
                    fans,
                    notes,
                    ref cpuTemp,
                    ref cpuTempSource,
                    ref cpuPower,
                    ref cpuPowerSource);
            }
            else
            {
                notes.Add("Active GPU vendor polling (NVIDIA NVML / AMD ADL2) is disabled by user preference; passive DXGI/PDH telemetry preserved.");
            }

            // 2. Documented Windows WMI Win32_Fan (read-only; only reported if firmware exposes valid RPM values).
            if (includeMotherboardFans)
            {
                QueryStandardWmiFans(fans);
            }

            // 3. Elevated Storage SMART & Temperature via documented Windows Storage WMI + NVMe SMART IOCTL + Temperature IOCTL.
            if (now - _lastStorageSmartUtc >= TimeSpan.FromSeconds(10) || _cachedStorageSmart.Count == 0)
            {
                _cachedStorageSmart = QueryElevatedStorageSmart();
                _lastStorageSmartUtc = now;
            }
        }

        if (!cpuTemp.HasValue)
        {
            notes.Add(pawnInstalled
                ? "CPU package thermal sensor was not returned by documented driverless Windows/vendor interfaces."
                : "No documented driverless Windows or vendor API exposed CPU package temperature without additional kernel drivers (PawnIO remains uninstalled).");
        }

        return new AdvancedSensorSnapshotPayload(
            CapturedAtUtc: now,
            IsPawnIoAvailable: pawnAccessible,
            CpuTemperatureC: cpuTemp,
            CpuTemperatureSource: cpuTempSource,
            CpuPackagePowerW: cpuPower,
            CpuPowerSource: cpuPowerSource,
            CpuThermalThrottling: cpuThrottling,
            Gpus: gpus,
            StorageSmart: _cachedStorageSmart,
            Fans: fans,
            DiagnosticsNotes: notes);
    }

    private static void QueryStandardWmiFans(List<ElevatedFanReading> fans)
    {
        try
        {
            // V-21: Win32_Fan.DesiredSpeed is a requested target speed, NOT a measured tachometer RPM.
            // Never report DesiredSpeed as measured RPM; emit it solely as an explicitly tagged non-tachometer target.
            using var searcher = new ManagementObjectSearcher("SELECT Name, DesiredSpeed FROM Win32_Fan");
            foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
            {
                using (obj)
                {
                    if (obj["DesiredSpeed"] is ulong targetSpeed && targetSpeed > 0 && targetSpeed <= 20000)
                    {
                        string name = obj["Name"]?.ToString()?.Trim() ?? "System Fan";
                        fans.Add(new ElevatedFanReading(
                            DeviceName: "System",
                            SensorName: name,
                            Rpm: 0,
                            DataSource: "Vergil.Elevated (Windows WMI Win32_Fan.DesiredSpeed Target)",
                            IsMeasuredTachometer: false,
                            DesiredSpeedRpm: targetSpeed));
                    }
                }
            }
        }
        catch
        {
            // Win32_Fan is commonly unpopulated on modern laptops where fans are EC-managed.
        }
    }

    private static IReadOnlyList<ElevatedStorageSmartReading> QueryElevatedStorageSmart()
    {
        var byIndex = new Dictionary<int, ElevatedStorageSmartReading>();
        var driveIndices = new SortedSet<int>();

        // 1. Documented Windows Storage WMI (MSFT_StorageReliabilityCounter)
        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT DeviceId FROM MSFT_PhysicalDisk"));
            foreach (ManagementObject disk in searcher.Get().OfType<ManagementObject>())
            {
                using (disk)
                {
                    if (!int.TryParse(disk["DeviceId"]?.ToString(), out int idx)) continue;
                    driveIndices.Add(idx);

                    double? tempC = null;
                    double? wear = null;
                    double? poh = null;
                    double? readErr = null;
                    double? writeErr = null;
                    string source = "Vergil.Elevated (Windows Storage WMI)";

                    try
                    {
                        foreach (ManagementObject rel in disk.GetRelated("MSFT_StorageReliabilityCounter").OfType<ManagementObject>())
                        {
                            using (rel)
                            {
                                if (rel["Temperature"] is byte t && t > 0 && t < 120) tempC = t;
                                else if (rel["Temperature"] is ushort tu && tu > 0 && tu < 120) tempC = tu;
                                else if (rel["Temperature"] is short ts && ts > 0 && ts < 120) tempC = ts;

                                if (rel["Wear"] is byte w && w <= 100) wear = w;
                                if (rel["PowerOnHours"] is uint h && h > 0) poh = h;
                                if (rel["ReadErrorsTotal"] is ulong re) readErr = re;
                                if (rel["WriteErrorsTotal"] is ulong we) writeErr = we;
                                break;
                            }
                        }
                    }
                    catch
                    {
                        // Individual drive reliability counter unavailable.
                    }

                    // 2. Documented Win32 NVMe SMART / Health Information Log (Log Page 0x02) via IOCTL_STORAGE_QUERY_PROPERTY
                    string tempSource = source;
                    string hoursSource = source;
                    NvmeSmartParsed? nvme = QueryNvmeHealthInfoLog(idx);
                    if (nvme is not null)
                    {
                        if (!tempC.HasValue) tempSource = "Windows NVMe SMART IOCTL";
                        if (!poh.HasValue) hoursSource = "Windows NVMe SMART IOCTL";
                        tempC ??= nvme.TemperatureC;
                        poh ??= nvme.PowerOnHours;
                        // V-11: Preserve typed NVMe CriticalWarning, AvailableSpare, AvailableSpareThreshold,
                        // PercentageUsed (0..255), and MediaErrors separately — NEVER map MediaErrors to ReadErrorsTotal!
                        source = "Vergil.Elevated (Windows Storage WMI + NVMe SMART IOCTL)";
                    }

                    // 3. Fallback temperature via documented Win32 IOCTL_STORAGE_QUERY_PROPERTY (StorageDeviceTemperatureProperty)
                    if (!tempC.HasValue)
                    {
                        tempSource = "Windows Storage Temperature IOCTL";
                        tempC = QueryStorageTemperatureIoctl(idx);
                        if (tempC.HasValue && nvme is null)
                        {
                            source = "Vergil.Elevated (Windows Storage IOCTL)";
                        }
                    }

                    if (tempC.HasValue || wear.HasValue || poh.HasValue || readErr.HasValue || writeErr.HasValue || nvme is not null)
                    {
                        byIndex[idx] = new ElevatedStorageSmartReading(
                            DriveIndex: idx,
                            TemperatureC: tempC,
                            WearPercent: wear,
                            PowerOnHours: poh,
                            ReadErrorsTotal: readErr,
                            WriteErrorsTotal: writeErr,
                            DataSource: source,
                            HasNvmeHealthLog: nvme is not null,
                            NvmeCriticalWarning: nvme?.CriticalWarning,
                            NvmeAvailableSparePercent: nvme?.AvailableSparePercent,
                            NvmeAvailableSpareThresholdPercent: nvme?.AvailableSpareThresholdPercent,
                            NvmePercentageUsed: nvme?.PercentageUsed,
                            NvmeMediaErrors: nvme?.MediaErrors,
                            NvmeMediaErrorsApproximate: nvme?.MediaErrorsIsApproximate ?? false,
                            TemperatureSource: tempSource, PowerOnHoursSource: hoursSource);
                    }
                }
            }
        }
        catch
        {
            // Fallback to PhysicalDrive0 IOCTL probe if Storage WMI namespace fails.
            NvmeSmartParsed? nvme0 = QueryNvmeHealthInfoLog(0);
            double? temp0 = nvme0?.TemperatureC ?? QueryStorageTemperatureIoctl(0);
            if (nvme0 is not null || temp0.HasValue)
            {
                byIndex[0] = new ElevatedStorageSmartReading(
                    DriveIndex: 0,
                    TemperatureC: temp0,
                    WearPercent: null,
                    PowerOnHours: nvme0?.PowerOnHours,
                    ReadErrorsTotal: null,
                    WriteErrorsTotal: null,
                    DataSource: nvme0 is null ? "Windows Storage Temperature IOCTL" : "Windows NVMe SMART IOCTL",
                    HasNvmeHealthLog: nvme0 is not null,
                    NvmeCriticalWarning: nvme0?.CriticalWarning,
                    NvmeAvailableSparePercent: nvme0?.AvailableSparePercent,
                    NvmeAvailableSpareThresholdPercent: nvme0?.AvailableSpareThresholdPercent,
                    NvmePercentageUsed: nvme0?.PercentageUsed,
                    NvmeMediaErrors: nvme0?.MediaErrors,
                    NvmeMediaErrorsApproximate: nvme0?.MediaErrorsIsApproximate ?? false,
                    TemperatureSource: nvme0?.TemperatureC is null ? "Windows Storage Temperature IOCTL" : "Windows NVMe SMART IOCTL");
            }
        }

        return byIndex.Values.OrderBy(d => d.DriveIndex).ToList();
    }

    internal sealed record NvmeSmartParsed(
        double? TemperatureC,
        double? PercentageUsed,
        double? AvailableSparePercent,
        double? AvailableSpareThresholdPercent,
        double? PowerOnHours,
        double? MediaErrors,
        byte CriticalWarning,
        bool MediaErrorsIsApproximate = false);

    /// <summary>
    /// Parses the 512-byte NVME_HEALTH_INFO_LOG structure (Windows SDK shared\nvme.h, Log Page 0x02).
    /// Per Microsoft / NVMe specification:
    /// - Byte 0: CriticalWarning bitmask.
    /// - Bytes 1..2: CompositeTemperature (Kelvin).
    /// - Byte 3: AvailableSpare (0..100%).
    /// - Byte 4: AvailableSpareThreshold (0..100%).
    /// - Byte 5: PercentageUsed (0..255; values > 100 are valid endurance estimates and 255 represents >= 255%).
    /// - Bytes 128..143: PowerOnHours (128-bit LE).
    /// - Bytes 160..175: MediaErrors (128-bit LE unrecovered data integrity errors).
    /// </summary>
    internal static NvmeSmartParsed? ParseNvmeHealthInfoLog(ReadOnlySpan<byte> log)
    {
        if (log.Length < 208)
        {
            return null;
        }

        byte criticalWarning = log[0];
        ushort compositeKelvin = (ushort)(log[1] | (log[2] << 8));
        double? tempC = DecodeNvmeKelvinToCelsius(compositeKelvin);
        if (!tempC.HasValue)
        {
            // Fallback to TemperatureSensor1 at byte offset 200 if composite is 0.
            ushort sensor1Kelvin = (ushort)(log[200] | (log[201] << 8));
            tempC = DecodeNvmeKelvinToCelsius(sensor1Kelvin);
        }

        double? availableSpare = log[3] <= 100 ? log[3] : null;
        double? availableSpareThreshold = log[4] <= 100 ? log[4] : null;
        // V-11: Per Microsoft NVME_HEALTH_INFO_LOG documentation, PercentageUsed is a 0..255 byte
        // where values > 100 (including 255) are valid controller endurance estimates.
        double? percentageUsed = log[5];

        ulong powerOnHoursLow = BitConverter.ToUInt64(log.Slice(128, 8));
        ulong powerOnHoursHigh = BitConverter.ToUInt64(log.Slice(136, 8));
        double? poh = (powerOnHoursHigh == 0 && powerOnHoursLow <= 1_000_000) ? (double)powerOnHoursLow : null;

        ulong mediaErrorsLow = BitConverter.ToUInt64(log.Slice(160, 8));
        ulong mediaErrorsHigh = BitConverter.ToUInt64(log.Slice(168, 8));
        // R3 (V-11): 128-bit MediaErrors converted to IEEE-754 double preserves magnitude and zero/nonzero fault
        // semantics, but loses exact integer precision above 2^53 (or whenever high 64 bits are nonzero).
        bool mediaErrorsApproximate = mediaErrorsHigh > 0 || mediaErrorsLow > NvmeHealthTelemetry.MaxExactDoubleInteger;
        double? mediaErr = mediaErrorsHigh == 0
            ? (double)mediaErrorsLow
            : (mediaErrorsHigh * 18446744073709551616.0) + mediaErrorsLow;

        // Treat an all-zero buffer (no temperature, no spare, no threshold, no wear, no POH, no errors, no critical warning)
        // as an unpopulated log so empty driver buffers are not misinterpreted as healthy NVMe telemetry.
        bool anyNonZeroByte = false;
        for (int i = 0; i < Math.Min(log.Length, 208); i++)
        {
            if (log[i] != 0)
            {
                anyNonZeroByte = true;
                break;
            }
        }

        if (!anyNonZeroByte)
        {
            return null;
        }

        return new NvmeSmartParsed(
            TemperatureC: tempC,
            PercentageUsed: percentageUsed,
            AvailableSparePercent: availableSpare,
            AvailableSpareThresholdPercent: availableSpareThreshold,
            PowerOnHours: poh,
            MediaErrors: mediaErr,
            CriticalWarning: criticalWarning,
            MediaErrorsIsApproximate: mediaErrorsApproximate);
    }

    private static double? DecodeNvmeKelvinToCelsius(ushort kelvin)
    {
        if (kelvin == 0)
        {
            return null;
        }

        double c = Math.Round(kelvin - 273.15, 1);
        return (c >= 1.0 && c <= 120.0) ? c : null;
    }

    private static NvmeSmartParsed? QueryNvmeHealthInfoLog(int driveIndex)
    {
        IntPtr handle = CreateFile(
            $@"\\.\PhysicalDrive{driveIndex}",
            0x80000000, // GENERIC_READ
            0x01 | 0x02, // FILE_SHARE_READ | FILE_SHARE_WRITE
            IntPtr.Zero,
            3, // OPEN_EXISTING
            0,
            IntPtr.Zero);

        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            return null;
        }

        try
        {
            // Layout: STORAGE_PROPERTY_QUERY header (8 bytes: PropertyId + QueryType)
            //         followed immediately by STORAGE_PROTOCOL_SPECIFIC_DATA (40 bytes)
            //         followed by 512 bytes of NVME_HEALTH_INFO_LOG output data.
            const int headerSize = 8;
            int protoSize = Marshal.SizeOf<StorageProtocolSpecificData>(); // 40 bytes
            int totalBufferSize = headerSize + protoSize + NvmeHealthLogBytes;

            IntPtr buffer = Marshal.AllocHGlobal(totalBufferSize);
            try
            {
                // Zero-initialize full buffer
                byte[] zeros = new byte[totalBufferSize];
                Marshal.Copy(zeros, 0, buffer, totalBufferSize);

                Marshal.WriteInt32(buffer, 0, (int)StorageDeviceProtocolSpecificProperty);
                Marshal.WriteInt32(buffer, 4, (int)PropertyStandardQuery);

                var proto = new StorageProtocolSpecificData
                {
                    ProtocolType = ProtocolTypeNvme,
                    DataType = NvmeDataTypeLogPage,
                    ProtocolDataRequestValue = NvmeLogPageHealthInfo,
                    ProtocolDataRequestSubValue = 0,
                    ProtocolDataOffset = (uint)protoSize,
                    ProtocolDataLength = NvmeHealthLogBytes
                };
                Marshal.StructureToPtr(proto, IntPtr.Add(buffer, headerSize), false);

                if (!DeviceIoControl(
                        handle,
                        IoCtlStorageQueryProperty,
                        buffer,
                        (uint)totalBufferSize,
                        buffer,
                        (uint)totalBufferSize,
                        out uint bytesReturned,
                        IntPtr.Zero))
                {
                    return null;
                }

                // Output begins with STORAGE_PROTOCOL_DATA_DESCRIPTOR (Version:4, Size:4, then STORAGE_PROTOCOL_SPECIFIC_DATA at offset 8).
                if (bytesReturned < headerSize + protoSize + 208 || bytesReturned > totalBufferSize
                    || Marshal.ReadInt32(buffer) != headerSize + protoSize
                    || Marshal.ReadInt32(buffer, 4) != headerSize + protoSize)
                {
                    return null;
                }

                var outProto = Marshal.PtrToStructure<StorageProtocolSpecificData>(IntPtr.Add(buffer, headerSize));
                if (outProto.ProtocolType != ProtocolTypeNvme || outProto.DataType != NvmeDataTypeLogPage
                    || outProto.ProtocolDataOffset < protoSize
                    || (ulong)headerSize + outProto.ProtocolDataOffset + outProto.ProtocolDataLength > bytesReturned)
                    return null;
                int dataStart = headerSize + (int)outProto.ProtocolDataOffset;
                int dataLen = (int)outProto.ProtocolDataLength;
                if (dataStart < headerSize + protoSize || dataLen < 208 || dataStart + dataLen > totalBufferSize)
                {
                    return null;
                }

                byte[] logBytes = new byte[dataLen];
                Marshal.Copy(IntPtr.Add(buffer, dataStart), logBytes, 0, dataLen);
                return ParseNvmeHealthInfoLog(logBytes);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // winioctl.h: TemperatureInfo starts at byte 24. Version includes one ANYSIZE_ARRAY entry.
    private const int TemperatureHeaderSize = 24;
    private const int TemperatureEntrySize = 16;
    private const int TemperatureDescriptorVersion = TemperatureHeaderSize + TemperatureEntrySize;

    internal static double? ParseStorageTemperature(uint propertyId, ReadOnlySpan<byte> data)
    {
        if (propertyId != StorageDeviceTemperatureProperty || data.Length < TemperatureDescriptorVersion
            || BinaryPrimitives.ReadUInt32LittleEndian(data) != TemperatureDescriptorVersion)
            return null;

        uint size = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(data[12..]);
        if (count == 0 || size > data.Length || size < TemperatureHeaderSize + count * TemperatureEntrySize)
            return null;

        var indices = new HashSet<ushort>();
        int selectedIndex = int.MaxValue;
        short? temperature = null;
        for (int i = 0; i < count; i++)
        {
            var entry = data[(TemperatureHeaderSize + i * TemperatureEntrySize)..];
            ushort index = BinaryPrimitives.ReadUInt16LittleEndian(entry);
            if (!indices.Add(index)) return null;
            short value = BinaryPrimitives.ReadInt16LittleEndian(entry[2..]);
            // Prefer the composite (index zero), then the lowest reporting sensor index.
            if (value is >= 1 and <= 120 && index < selectedIndex)
            {
                selectedIndex = index;
                temperature = value;
            }
        }
        return temperature;
    }

    private static double? QueryStorageTemperatureIoctl(int driveIndex)
    {
        IntPtr handle = CreateFile(
            $@"\\.\PhysicalDrive{driveIndex}",
            0x80000000, // GENERIC_READ
            0x01 | 0x02, // FILE_SHARE_READ | FILE_SHARE_WRITE
            IntPtr.Zero,
            3, // OPEN_EXISTING
            0,
            IntPtr.Zero);

        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            return null;
        }

        try
        {
            var query = new StoragePropertyQuery
            {
                PropertyId = StorageDeviceTemperatureProperty,
                QueryType = PropertyStandardQuery,
                AdditionalParameters = 0
            };

            int inSize = Marshal.SizeOf<StoragePropertyQuery>();
            const int headerSize = 8;
            IntPtr pIn = Marshal.AllocHGlobal(inSize);
            IntPtr pOut = Marshal.AllocHGlobal(headerSize);
            try
            {
                Marshal.StructureToPtr(query, pIn, false);
                if (!DeviceIoControl(handle, IoCtlStorageQueryProperty, pIn, (uint)inSize, pOut, headerSize, out uint returned, IntPtr.Zero)
                    || returned != headerSize || Marshal.ReadInt32(pOut) != TemperatureDescriptorVersion)
                    return null;
                int size = Marshal.ReadInt32(pOut, 4);
                if (size < TemperatureDescriptorVersion || size > TemperatureHeaderSize + ushort.MaxValue * TemperatureEntrySize)
                    return null;
                pOut = Marshal.ReAllocHGlobal(pOut, size);
                if (!DeviceIoControl(handle, IoCtlStorageQueryProperty, pIn, (uint)inSize, pOut, (uint)size, out returned, IntPtr.Zero)
                    || returned > size)
                    return null;
                byte[] descriptor = new byte[returned];
                Marshal.Copy(pOut, descriptor, 0, descriptor.Length);
                return ParseStorageTemperature(query.PropertyId, descriptor);
            }
            finally
            {
                Marshal.FreeHGlobal(pIn);
                Marshal.FreeHGlobal(pOut);
            }
        }
        catch
        {
            // Ignore unsupported drive IOCTL.
        }
        finally
        {
            CloseHandle(handle);
        }

        return null;
    }

    private static IReadOnlyList<DisplayAdapterPowerState> QueryDisplayDeviceD0States()
    {
        var result = new List<DisplayAdapterPowerState>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, AdapterCompatibility, PNPDeviceID FROM Win32_VideoController");
            foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
            {
                using (obj)
                {
                    string? name = obj["Name"]?.ToString()?.Trim();
                    string? pnpId = obj["PNPDeviceID"]?.ToString()?.Trim();
                    string compat = obj["AdapterCompatibility"]?.ToString()?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(pnpId)) continue;

                    string vendor = InferVendor(name, compat, pnpId);
                    bool isD0 = TryGetDeviceIsInD0(pnpId, out bool d0) ? d0 : true;
                    string? pciBusId = TryGetPassivePciBusId(pnpId);
                    var (pciVen, pciDev) = ParsePciVendorAndDeviceIds(pnpId);

                    result.Add(new DisplayAdapterPowerState(
                        Name: name,
                        Vendor: vendor,
                        PnpDeviceId: pnpId,
                        PciBusId: pciBusId,
                        PciVendorId: pciVen,
                        PciDeviceId: pciDev,
                        IsD0: isD0));
                }
            }
        }
        catch
        {
            // Best-effort power state check.
        }

        return result;
    }

    internal static (uint? VendorId, uint? DeviceId) ParsePciVendorAndDeviceIds(string? pnpDeviceId)
    {
        if (string.IsNullOrWhiteSpace(pnpDeviceId))
        {
            return (null, null);
        }

        uint? ven = TryParseHexToken(pnpDeviceId, "VEN_");
        uint? dev = TryParseHexToken(pnpDeviceId, "DEV_");
        return (ven, dev);
    }

    private static uint? TryParseHexToken(string input, string prefix)
    {
        int idx = input.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0 || idx + prefix.Length + 4 > input.Length)
        {
            return null;
        }
        ReadOnlySpan<char> slice = input.AsSpan(idx + prefix.Length, 4);
        return uint.TryParse(slice, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uint val)
            ? val
            : null;
    }

    private static string? TryGetPassivePciBusId(string pnpDeviceId)
    {
        if (CM_Locate_DevNodeW(out uint devInst, pnpDeviceId, 0) != 0)
        {
            return null;
        }

        if (!TryReadDevNodeUInt32(devInst, DevPKeyDeviceBusNumber, out uint bus)
            || !TryReadDevNodeUInt32(devInst, DevPKeyDeviceAddress, out uint address))
        {
            return null;
        }

        uint device = (address >> 16) & 0xFFFF;
        uint function = address & 0xFFFF;
        return $"0000:{bus:x2}:{device:x2}.{function:x1}";
    }

    private static bool TryReadDevNodeUInt32(uint devInst, DevPropKey key, out uint value)
    {
        value = 0;
        uint propType = 0;
        uint bufSize = 4;
        IntPtr buf = Marshal.AllocHGlobal(4);
        try
        {
            if (CM_Get_DevNode_PropertyW(devInst, ref key, out propType, buf, ref bufSize, 0) == 0 && bufSize >= 4)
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

    private static string InferVendor(string name, string compat, string pnpId)
    {
        if (pnpId.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase)
            || compat.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            || name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
        {
            return "NVIDIA";
        }
        if (pnpId.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase)
            || compat.Contains("AMD", StringComparison.OrdinalIgnoreCase)
            || compat.Contains("Advanced Micro Devices", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
        {
            return "AMD";
        }
        if (pnpId.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase)
            || compat.Contains("Intel", StringComparison.OrdinalIgnoreCase))
        {
            return "Intel";
        }
        return "Unknown";
    }

    private static bool TryGetDeviceIsInD0(string pnpDeviceId, out bool isD0)
    {
        isD0 = true;
        if (CM_Locate_DevNodeW(out uint devInst, pnpDeviceId, 0) != 0)
        {
            return false;
        }

        uint propType = 0;
        uint bufSize = 0;
        DevPropKey key = DevPKeyDevicePowerData;
        _ = CM_Get_DevNode_PropertyW(devInst, ref key, out propType, IntPtr.Zero, ref bufSize, 0);
        if (bufSize < 8)
        {
            return false;
        }

        IntPtr buf = Marshal.AllocHGlobal((int)bufSize);
        try
        {
            if (CM_Get_DevNode_PropertyW(devInst, ref key, out propType, buf, ref bufSize, 0) == 0)
            {
                // CM_POWER_DATA: offset 0 = PD_Size (uint), offset 4 = PD_MostRecentPowerState (1 = PowerDeviceD0)
                uint powerState = (uint)Marshal.ReadInt32(buf, 4);
                isD0 = powerState == 1;
                return true;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }

        return false;
    }

    public static string? ReadPawnIoInstalledVersion()
    {
        const string subKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO";
        foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = baseKey.OpenSubKey(subKey, writable: false);
                string? val = key?.GetValue("DisplayVersion")?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    return val;
                }
            }
            catch
            {
                // Ignore inaccessible registry view.
            }
        }
        return null;
    }

    private static bool CheckPawnIoDeviceAccessible()
    {
        IntPtr handle = CreateFile(
            @"\\?\GLOBALROOT\Device\PawnIO",
            0x80000000 | 0x40000000,
            0x01 | 0x02,
            IntPtr.Zero,
            3,
            0x80,
            IntPtr.Zero);

        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            return false;
        }

        CloseHandle(handle);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_sync)
        {
            _nvidia.Dispose();
            _amd.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public uint PropertyId;
        public uint QueryType;
        public uint AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StorageProtocolSpecificData
    {
        public uint ProtocolType;
        public uint DataType;
        public uint ProtocolDataRequestValue;
        public uint ProtocolDataRequestSubValue;
        public uint ProtocolDataOffset;
        public uint ProtocolDataLength;
        public uint FixedProtocolReturnData;
        public uint ProtocolDataRequestSubValue2;
        public uint ProtocolDataRequestSubValue3;
        public uint ProtocolDataRequestSubValue4;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid FmtId;
        public uint Pid;

        public DevPropKey(Guid fmtId, uint pid)
        {
            FmtId = fmtId;
            Pid = pid;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr CreateFile(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice, uint dwIoControlCode, IntPtr lpInBuffer, uint nInBufferSize,
        IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint CM_Get_DevNode_PropertyW(
        uint dnDevInst, ref DevPropKey propertyKey, out uint propertyType,
        IntPtr propertyBuffer, ref uint propertyBufferSize, uint ulFlags);
}
