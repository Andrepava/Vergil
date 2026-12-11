using System.Diagnostics;
using System.IO;
using System.Management;
using Vergil.Core.Privilege;
using Vergil.Core.Telemetry;

namespace Vergil.Infrastructure.Hardware;

/// <summary>
/// Read-only storage discovery and telemetry separating physical drives from logical volumes.
/// Uses DriveInfo, PhysicalDisk PDH counters, Win32_DiskDrive, and Windows Storage WMI
/// (MSFT_PhysicalDisk / MSFT_StorageReliabilityCounter) when accessible under standard privileges.
/// Never fabricates SMART metrics or executes disk diagnostic/repair commands.
/// </summary>
internal sealed class StorageMonitor
{
    private const string DriveInfoSource = "Windows FileSystem API (DriveInfo)";
    private const string PhysicalDiskPdhSource = "Windows Performance Counters (PhysicalDisk)";
    private const string StorageWmiSource = "Windows Storage WMI (MSFT_PhysicalDisk)";
    private const string ReliabilityWmiSource = "Windows Storage WMI (MSFT_StorageReliabilityCounter)";
    private const double BytesPerMiB = 1024.0 * 1024.0;
    private const double BytesPerGiB = 1024.0 * 1024.0 * 1024.0;
    private static readonly TimeSpan ReliabilityRefreshInterval = TimeSpan.FromSeconds(30);

    private readonly Dictionary<string, CounterSample> _prevReadSamples = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CounterSample> _prevWriteSamples = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<int, DriveReliabilityCache> _reliabilityByDriveIndex = new();
    private DateTimeOffset _lastReliabilityQueryUtc = DateTimeOffset.MinValue;
    private bool _reliabilityAccessDenied;

    private sealed record DriveReliabilityCache(
        string HealthSummary,
        double? TemperatureC,
        double? WearPercent,
        double? PowerOnHours,
        double? ReadErrorsTotal,
        double? WriteErrorsTotal,
        bool AccessDenied,
        string? Note);

    public StorageInventory DiscoverInventory()
    {
        var physicalDrives = new List<PhysicalDriveInfo>();
        var msftDisks = QueryMsftPhysicalDisks();

        try
        {
            // Exclude SerialNumber for privacy guardrails.
            using var searcher = new ManagementObjectSearcher(
                "SELECT Index, Model, InterfaceType, MediaType, Size FROM Win32_DiskDrive");
            foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
            {
                using (obj)
                {
                    int index = obj["Index"] is uint idx ? (int)idx : physicalDrives.Count;
                    string model = (obj["Model"]?.ToString() ?? $"Physical Drive {index}").Trim();
                    string interfaceType = (obj["InterfaceType"]?.ToString() ?? "Unknown").Trim();
                    long? sizeBytes = obj["Size"] is ulong s && s > 0 ? (long)s : null;

                    string mediaType = "Unknown";
                    string? busType = null;

                    if (msftDisks.TryGetValue(index, out var msft))
                    {
                        busType = msft.BusType;
                        mediaType = CombineDriveType(msft.MediaType, msft.BusType);
                        if (!sizeBytes.HasValue && msft.SizeBytes.HasValue)
                        {
                            sizeBytes = msft.SizeBytes;
                        }
                    }
                    else
                    {
                        string rawMedia = obj["MediaType"]?.ToString() ?? string.Empty;
                        if (rawMedia.Contains("Removable", StringComparison.OrdinalIgnoreCase))
                        {
                            mediaType = "Removable";
                        }
                        else if (rawMedia.Contains("Fixed", StringComparison.OrdinalIgnoreCase))
                        {
                            mediaType = "Fixed Drive";
                        }
                    }

                    physicalDrives.Add(new PhysicalDriveInfo(
                        DeviceId: $"disk:{index}",
                        DriveIndex: index,
                        Model: model,
                        MediaType: mediaType,
                        InterfaceType: interfaceType,
                        SizeBytes: sizeBytes,
                        BusType: busType));
                }
            }
        }
        catch
        {
            // Fallback to MSFT_PhysicalDisk list if Win32_DiskDrive fails.
            foreach (var (index, msft) in msftDisks.OrderBy(k => k.Key))
            {
                physicalDrives.Add(new PhysicalDriveInfo(
                    DeviceId: $"disk:{index}",
                    DriveIndex: index,
                    Model: msft.Model,
                    MediaType: CombineDriveType(msft.MediaType, msft.BusType),
                    InterfaceType: msft.BusType ?? "Unknown",
                    SizeBytes: msft.SizeBytes,
                    BusType: msft.BusType));
            }
        }

        physicalDrives.Sort((a, b) => a.DriveIndex.CompareTo(b.DriveIndex));

        var driveLetterToPhysicalIndex = MapLogicalDrivesToPhysicalIndices();
        var volumes = new List<LogicalVolumeInfo>();

        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady)
                {
                    continue;
                }

                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                {
                    continue;
                }

                string letter = drive.Name.TrimEnd('\\');
                int? physicalIdx = driveLetterToPhysicalIndex.TryGetValue(letter, out int mapped) ? mapped : null;

                volumes.Add(new LogicalVolumeInfo(
                    VolumeId: $"volume:{letter}",
                    DriveLetter: letter,
                    Label: string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "Local Disk" : drive.VolumeLabel,
                    FileSystem: drive.DriveFormat,
                    DriveType: drive.DriveType.ToString(),
                    TotalBytes: drive.TotalSize,
                    PhysicalDriveIndex: physicalIdx));
            }
            catch
            {
                // Skip inaccessible individual volumes cleanly.
            }
        }

        return new StorageInventory(physicalDrives, volumes);
    }

    public StorageTelemetry Sample(
        StorageInventory inventory,
        DateTimeOffset timestamp,
        AdvancedSensorSnapshotPayload? advanced,
        ref int sensorErrorCount)
    {
        if (timestamp - _lastReliabilityQueryUtc >= ReliabilityRefreshInterval)
        {
            _lastReliabilityQueryUtc = timestamp;
            _reliabilityByDriveIndex = QueryReliabilityData();
        }

        Dictionary<int, ElevatedStorageSmartReading>? elevatedSmartByIndex = advanced?.StorageSmart
            .ToDictionary(s => s.DriveIndex);

        var (readRatesByIndex, writeRatesByIndex) = ReadPhysicalDiskRates(ref sensorErrorCount);

        var driveTelemetry = new List<PhysicalDriveTelemetry>(inventory.PhysicalDrives.Count);
        foreach (PhysicalDriveInfo drive in inventory.PhysicalDrives)
        {
            _reliabilityByDriveIndex.TryGetValue(drive.DriveIndex, out var rel);
            ElevatedStorageSmartReading? elevSmart = null;
            elevatedSmartByIndex?.TryGetValue(drive.DriveIndex, out elevSmart);

            readRatesByIndex.TryGetValue(drive.DriveIndex, out double? readMiBs);
            writeRatesByIndex.TryGetValue(drive.DriveIndex, out double? writeMiBs);

            driveTelemetry.Add(BuildPhysicalDriveTelemetry(
                drive,
                rel?.TemperatureC,
                rel?.WearPercent,
                rel?.PowerOnHours,
                rel?.ReadErrorsTotal,
                rel?.WriteErrorsTotal,
                rel?.HealthSummary,
                rel?.AccessDenied == true || _reliabilityAccessDenied,
                elevSmart,
                readMiBs,
                writeMiBs,
                timestamp));
        }

        // Logical volumes (live capacity & free space via DriveInfo in binary GiB — never double-counted with physical disk raw size)
        var volumeTelemetry = new List<LogicalVolumeTelemetry>(inventory.LogicalVolumes.Count);
        foreach (LogicalVolumeInfo vol in inventory.LogicalVolumes)
        {
            try
            {
                var info = new DriveInfo(vol.DriveLetter);
                if (!info.IsReady || info.TotalSize <= 0)
                {
                    volumeTelemetry.Add(UnavailableVolume(vol, timestamp, "Volume is not ready."));
                    continue;
                }

                double totalGiB = info.TotalSize / BytesPerGiB;
                double availGiB = info.AvailableFreeSpace / BytesPerGiB;
                double usedGiB = Math.Max(0, (info.TotalSize - info.AvailableFreeSpace) / BytesPerGiB);
                double utilPct = Math.Clamp((usedGiB / totalGiB) * 100.0, 0.0, 100.0);

                volumeTelemetry.Add(new LogicalVolumeTelemetry(
                    VolumeId: vol.VolumeId,
                    DriveLetter: vol.DriveLetter,
                    Label: string.IsNullOrWhiteSpace(info.VolumeLabel) ? vol.Label : info.VolumeLabel,
                    FileSystem: info.DriveFormat,
                    PhysicalDriveIndex: vol.PhysicalDriveIndex,
                    TotalCapacity: TelemetryMetric.FromReading(vol.VolumeId, $"{vol.VolumeId}:total", "StorageCapacity", totalGiB, "GiB", timestamp, DriveInfoSource, minValid: 0),
                    UsedSpace: TelemetryMetric.FromReading(vol.VolumeId, $"{vol.VolumeId}:used", "StorageUsed", usedGiB, "GiB", timestamp, DriveInfoSource, minValid: 0),
                    AvailableSpace: TelemetryMetric.FromReading(vol.VolumeId, $"{vol.VolumeId}:available", "StorageAvailable", availGiB, "GiB", timestamp, DriveInfoSource, minValid: 0),
                    Utilization: TelemetryMetric.FromReading(vol.VolumeId, $"{vol.VolumeId}:utilization", "Utilization", utilPct, "%", timestamp, DriveInfoSource, minValid: 0, maxValid: 100)));
            }
            catch
            {
                sensorErrorCount++;
                volumeTelemetry.Add(UnavailableVolume(vol, timestamp, "Unable to query logical volume space."));
            }
        }

        return new StorageTelemetry(driveTelemetry, volumeTelemetry);
    }

    internal static PhysicalDriveTelemetry BuildPhysicalDriveTelemetry(
        PhysicalDriveInfo drive,
        double? wmiTempC,
        double? wmiWearPercent,
        double? wmiPowerOnHours,
        double? wmiReadErrorsTotal,
        double? wmiWriteErrorsTotal,
        string? wmiHealthSummary,
        bool smartAccessDenied,
        ElevatedStorageSmartReading? elevSmart,
        double? readMiBs,
        double? writeMiBs,
        DateTimeOffset timestamp)
    {
        bool useElevatedTemperature = elevSmart?.TemperatureC is >= 1 and <= 120;
        double? tempVal = useElevatedTemperature ? elevSmart!.TemperatureC : wmiTempC;
        double? pohVal = elevSmart?.PowerOnHours ?? wmiPowerOnHours;
        double? rErrVal = elevSmart?.ReadErrorsTotal ?? wmiReadErrorsTotal;
        double? wErrVal = elevSmart?.WriteErrorsTotal ?? wmiWriteErrorsTotal;
        string smartSource = elevSmart is not null ? elevSmart.DataSource : ReliabilityWmiSource;

        bool isNvme = drive.BusType?.Equals("NVMe", StringComparison.OrdinalIgnoreCase) == true
            || drive.InterfaceType.Equals("NVMe", StringComparison.OrdinalIgnoreCase)
            || drive.MediaType.Contains("NVMe", StringComparison.OrdinalIgnoreCase) || elevSmart?.HasNvmeHealthLog == true;
        const string nvmeSource = "Windows NVMe SMART / Health Information Log";
        string temperatureSource = useElevatedTemperature ? elevSmart!.TemperatureSource ?? smartSource : ReliabilityWmiSource;
        string hoursSource = elevSmart?.PowerOnHours is null ? ReliabilityWmiSource : elevSmart.PowerOnHoursSource ?? smartSource;
        MetricAvailabilityState smartMissingState = smartAccessDenied
            ? MetricAvailabilityState.AccessDenied
            : MetricAvailabilityState.Unsupported;

        string smartMissingReason = smartMissingState == MetricAvailabilityState.AccessDenied
            ? "SMART reliability counters require Advanced Monitoring (elevated access)."
            : "SMART reliability attributes were not returned under standard user privileges. Enable Advanced Monitoring for elevated SMART access.";

        // V-11: Preserve typed NVMe health fields with per-field availability and partial-coverage tracking.
        NvmeHealthTelemetry? nvmeHealth = null;
        if (elevSmart?.HasNvmeHealthLog == true)
        {
            MetricAvailabilityState cwAvail = elevSmart.NvmeCriticalWarning.HasValue
                ? MetricAvailabilityState.Available
                : MetricAvailabilityState.Unsupported;
            MetricAvailabilityState spareAvail = elevSmart.NvmeAvailableSparePercent is >= 0 and <= 100
                ? MetricAvailabilityState.Available
                : MetricAvailabilityState.Unsupported;
            MetricAvailabilityState spareThrAvail = elevSmart.NvmeAvailableSpareThresholdPercent is >= 0 and <= 100
                ? MetricAvailabilityState.Available
                : MetricAvailabilityState.Unsupported;
            MetricAvailabilityState usedAvail = elevSmart.NvmePercentageUsed is >= 0 and <= 255
                ? MetricAvailabilityState.Available
                : MetricAvailabilityState.Unsupported;
            MetricAvailabilityState mediaErrAvail = elevSmart.NvmeMediaErrors is >= 0 and <= double.MaxValue
                ? MetricAvailabilityState.Available
                : MetricAvailabilityState.Unsupported;

            var missingFields = new List<string>();
            if (cwAvail != MetricAvailabilityState.Available) missingFields.Add("CriticalWarning");
            if (spareAvail != MetricAvailabilityState.Available) missingFields.Add("AvailableSpare");
            if (spareThrAvail != MetricAvailabilityState.Available) missingFields.Add("AvailableSpareThreshold");
            if (usedAvail != MetricAvailabilityState.Available) missingFields.Add("PercentageUsed");
            if (mediaErrAvail != MetricAvailabilityState.Available) missingFields.Add("MediaErrors");

            bool partial = missingFields.Count > 0;
            bool mediaErrorsApprox = elevSmart.NvmeMediaErrorsApproximate
                || (elevSmart.NvmeMediaErrors.HasValue && elevSmart.NvmeMediaErrors.Value > NvmeHealthTelemetry.MaxExactDoubleInteger);
            nvmeHealth = new NvmeHealthTelemetry(
                CriticalWarning: elevSmart.NvmeCriticalWarning,
                CriticalWarningAvailability: cwAvail,
                AvailableSparePercent: elevSmart.NvmeAvailableSparePercent,
                AvailableSpareAvailability: spareAvail,
                AvailableSpareThresholdPercent: elevSmart.NvmeAvailableSpareThresholdPercent,
                AvailableSpareThresholdAvailability: spareThrAvail,
                PercentageUsed: elevSmart.NvmePercentageUsed,
                PercentageUsedAvailability: usedAvail,
                MediaErrors: elevSmart.NvmeMediaErrors,
                MediaErrorsAvailability: mediaErrAvail,
                DataSource: nvmeSource,
                IsPartialCoverage: partial,
                CoverageNote: partial ? $"Unavailable NVMe health field(s): {string.Join(", ", missingFields)}." : null,
                MediaErrorsIsApproximate: mediaErrorsApprox);
        }

        var tempMetric = TelemetryMetric.FromReading(
            drive.DeviceId,
            $"{drive.DeviceId}:temperature",
            "Temperature",
            tempVal,
            "°C",
            timestamp,
            temperatureSource,
            minValid: 1,
            maxValid: 120,
            missingState: smartMissingState,
            missingReason: smartMissingReason);

        // Endurance-based remaining life: clamp [0..100] when PercentageUsed exceeds 100 (e.g. 120, 255)
        // while keeping full PercentageUsed value preserved in NvmeHealth and SMART attributes.
        bool useNvmeWear = nvmeHealth?.PercentageUsedAvailability == MetricAvailabilityState.Available;
        double? wearVal = useNvmeWear ? nvmeHealth!.PercentageUsed : elevSmart?.WearPercent is >= 0 and <= 100
            ? elevSmart.WearPercent : wmiWearPercent;
        double? remainingLife = wearVal is double wear && wear >= 0 && wear <= 255
            ? Math.Clamp(100.0 - wear, 0.0, 100.0)
            : null;

        var healthMetric = TelemetryMetric.FromReading(
            drive.DeviceId,
            $"{drive.DeviceId}:health:remainingLife",
            "Health",
            remainingLife,
            "%",
            timestamp,
            useNvmeWear ? nvmeSource : ReliabilityWmiSource,
            minValid: 0,
            maxValid: 100,
            missingState: smartMissingState,
            missingReason: "Remaining-life percentage is unavailable without SMART wear counters.");

        string healthSummary = wmiHealthSummary ?? "Unavailable";
        if (nvmeHealth is not null)
        {
            bool nvmeCritical = nvmeHealth.CriticalWarningAvailability == MetricAvailabilityState.Available
                && nvmeHealth.CriticalWarning.HasValue
                && nvmeHealth.CriticalWarning.Value != 0;
            bool nvmeMediaErrors = nvmeHealth.MediaErrorsAvailability == MetricAvailabilityState.Available
                && nvmeHealth.MediaErrors.HasValue
                && nvmeHealth.MediaErrors.Value > 0;
            bool nvmeLowSpare = nvmeHealth.AvailableSpareAvailability == MetricAvailabilityState.Available
                && nvmeHealth.AvailableSpareThresholdAvailability == MetricAvailabilityState.Available
                && nvmeHealth.AvailableSparePercent.HasValue
                && nvmeHealth.AvailableSpareThresholdPercent.HasValue
                && nvmeHealth.AvailableSparePercent.Value < nvmeHealth.AvailableSpareThresholdPercent.Value;
            bool nvmeEnduranceReached = nvmeHealth.PercentageUsedAvailability == MetricAvailabilityState.Available
                && nvmeHealth.PercentageUsed.HasValue
                && nvmeHealth.PercentageUsed.Value >= 100.0;

            if (nvmeCritical)
            {
                healthSummary = "Unhealthy";
            }
            else if (nvmeMediaErrors || nvmeLowSpare)
            {
                healthSummary = string.Equals(healthSummary, "Unhealthy", StringComparison.OrdinalIgnoreCase)
                    ? "Unhealthy"
                    : "Warning";
            }
            else if (nvmeEnduranceReached)
            {
                // V-11: PercentageUsed >= 100 is an endurance estimate, NOT proof of confirmed device failure.
                if (string.IsNullOrWhiteSpace(wmiHealthSummary)
                    || string.Equals(wmiHealthSummary, "Healthy", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(wmiHealthSummary, "Unavailable", StringComparison.OrdinalIgnoreCase))
                {
                    healthSummary = "Endurance Reached (Estimate)";
                }
            }
            else if (nvmeHealth.IsPartialCoverage)
            {
                if (string.IsNullOrWhiteSpace(wmiHealthSummary)
                    || string.Equals(wmiHealthSummary, "Unavailable", StringComparison.OrdinalIgnoreCase))
                {
                    healthSummary = "Partial Coverage";
                }
            }
            else if (string.IsNullOrWhiteSpace(wmiHealthSummary)
                || string.Equals(wmiHealthSummary, "Unavailable", StringComparison.OrdinalIgnoreCase))
            {
                healthSummary = "Healthy";
            }
        }

        if (isNvme && (nvmeHealth is null || nvmeHealth.IsPartialCoverage) && healthSummary == "Healthy")
            healthSummary = "Partial Coverage";

        var hoursMetric = TelemetryMetric.FromReading(
            drive.DeviceId,
            $"{drive.DeviceId}:operatingHours",
            "OperatingHours",
            pohVal,
            "h",
            timestamp,
            hoursSource,
            minValid: 0,
            maxValid: 1_000_000,
            missingState: smartMissingState,
            missingReason: smartMissingReason);

        var readRateMetric = TelemetryMetric.FromReading(
            drive.DeviceId,
            $"{drive.DeviceId}:io:readRate",
            "TransferRate",
            readMiBs,
            "MiB/s",
            timestamp,
            PhysicalDiskPdhSource,
            minValid: 0,
            missingState: MetricAvailabilityState.TemporarilyUnavailable,
            missingReason: "Awaiting PhysicalDisk counter baseline.");

        var writeRateMetric = TelemetryMetric.FromReading(
            drive.DeviceId,
            $"{drive.DeviceId}:io:writeRate",
            "TransferRate",
            writeMiBs,
            "MiB/s",
            timestamp,
            PhysicalDiskPdhSource,
            minValid: 0,
            missingState: MetricAvailabilityState.TemporarilyUnavailable,
            missingReason: "Awaiting PhysicalDisk counter baseline.");

        var totalReadMetric = TelemetryMetric.Unavailable(
            drive.DeviceId,
            $"{drive.DeviceId}:io:totalRead",
            "DataTransferred",
            "GiB",
            timestamp,
            "SMART / NVMe Health Log",
            smartMissingState,
            "Lifetime host reads require raw NVMe/SMART controller access.");

        var totalWrittenMetric = TelemetryMetric.Unavailable(
            drive.DeviceId,
            $"{drive.DeviceId}:io:totalWritten",
            "DataTransferred",
            "GiB",
            timestamp,
            "SMART / NVMe Health Log",
            smartMissingState,
            "Lifetime host writes require raw NVMe/SMART controller access.");

        var smartAttrs = new List<SmartAttributeTelemetry>();
        if (tempMetric.Availability == MetricAvailabilityState.Available && tempVal.HasValue)
        {
            smartAttrs.Add(new SmartAttributeTelemetry("TEMP", "Drive Temperature", Math.Round(tempVal.Value, 1), "°C", temperatureSource, MetricAvailabilityState.Available));
        }

        if (nvmeHealth is not null)
        {
            if (nvmeHealth.CriticalWarningAvailability == MetricAvailabilityState.Available && nvmeHealth.CriticalWarning.HasValue)
            {
                smartAttrs.Add(new SmartAttributeTelemetry(
                    "NVME_CW",
                    "NVMe Critical Warning",
                    nvmeHealth.CriticalWarning.Value,
                    "",
                    nvmeSource,
                    MetricAvailabilityState.Available,
                    nvmeHealth.CriticalWarning.Value != 0 ? $"Bitmask 0x{nvmeHealth.CriticalWarning.Value:X2}" : null));
            }
            if (nvmeHealth.AvailableSpareAvailability == MetricAvailabilityState.Available && nvmeHealth.AvailableSparePercent.HasValue)
            {
                smartAttrs.Add(new SmartAttributeTelemetry(
                    "NVME_SPARE",
                    "NVMe Available Spare",
                    Math.Round(nvmeHealth.AvailableSparePercent.Value, 1),
                    "%",
                    nvmeSource,
                    MetricAvailabilityState.Available,
                    nvmeHealth.AvailableSpareThresholdPercent.HasValue
                        ? $"Controller threshold: {nvmeHealth.AvailableSpareThresholdPercent.Value:0}%"
                        : null));
            }
            if (nvmeHealth.AvailableSpareThresholdAvailability == MetricAvailabilityState.Available && nvmeHealth.AvailableSpareThresholdPercent.HasValue)
            {
                smartAttrs.Add(new SmartAttributeTelemetry(
                    "NVME_SPARE_THR",
                    "NVMe Available Spare Threshold",
                    Math.Round(nvmeHealth.AvailableSpareThresholdPercent.Value, 1),
                    "%",
                    nvmeSource,
                    MetricAvailabilityState.Available));
            }
            if (nvmeHealth.PercentageUsedAvailability == MetricAvailabilityState.Available && nvmeHealth.PercentageUsed.HasValue)
            {
                smartAttrs.Add(new SmartAttributeTelemetry(
                    "NVME_USED",
                    "NVMe Percentage Used",
                    Math.Round(nvmeHealth.PercentageUsed.Value, 0),
                    "%",
                    nvmeSource,
                    MetricAvailabilityState.Available,
                    nvmeHealth.PercentageUsed.Value >= 100
                        ? "Endurance consumption estimate reached/exceeded (does not alone confirm device failure)"
                        : null));
            }
            if (nvmeHealth.MediaErrorsAvailability == MetricAvailabilityState.Available && nvmeHealth.MediaErrors.HasValue)
            {
                string? mediaReason = nvmeHealth.MediaErrorsIsApproximate
                    ? "Approximate value: 128-bit NVMe MediaErrors counter exceeds exact IEEE-754 double integer precision (2^53); nonzero media-error status preserved."
                    : null;
                smartAttrs.Add(new SmartAttributeTelemetry(
                    "NVME_MEDIA_ERR",
                    "NVMe Media Errors",
                    nvmeHealth.MediaErrors.Value,
                    "",
                    nvmeSource,
                    MetricAvailabilityState.Available,
                    mediaReason));
            }
        }
        else if (wearVal.HasValue)
        {
            smartAttrs.Add(new SmartAttributeTelemetry("WEAR", "Media Wear Level", Math.Round(wearVal.Value, 1), "%", ReliabilityWmiSource, MetricAvailabilityState.Available));
        }

        if (pohVal.HasValue)
        {
            smartAttrs.Add(new SmartAttributeTelemetry("POH", "Power-On Hours", Math.Round(pohVal.Value, 0), "h", hoursSource, MetricAvailabilityState.Available));
        }
        if (rErrVal.HasValue)
        {
            smartAttrs.Add(new SmartAttributeTelemetry("RERR", "Read Errors Total", rErrVal.Value, "", ReliabilityWmiSource, MetricAvailabilityState.Available));
        }
        if (wErrVal.HasValue)
        {
            smartAttrs.Add(new SmartAttributeTelemetry("WERR", "Write Errors Total", wErrVal.Value, "", ReliabilityWmiSource, MetricAvailabilityState.Available));
        }

        MetricAvailabilityState smartAvailability = smartAttrs.Count > 0
            ? MetricAvailabilityState.Available
            : smartMissingState;
        string? smartAvailabilityReason = smartAttrs.Count > 0 ? null : smartMissingReason;

        if (smartAttrs.Count == 0)
        {
            smartAttrs.Add(new SmartAttributeTelemetry(
                "SMART",
                "S.M.A.R.T. Reliability Counters",
                null,
                string.Empty,
                ReliabilityWmiSource,
                smartMissingState,
                smartMissingReason));
        }

        return new PhysicalDriveTelemetry(
            DeviceId: drive.DeviceId,
            DriveIndex: drive.DriveIndex,
            Model: drive.Model,
            MediaType: drive.MediaType,
            Temperature: tempMetric,
            Health: healthMetric,
            HealthSummary: healthSummary,
            SmartAvailability: smartAvailability,
            SmartAvailabilityReason: smartAvailabilityReason,
            OperatingHours: hoursMetric,
            ReadRate: readRateMetric,
            WriteRate: writeRateMetric,
            TotalDataRead: totalReadMetric,
            TotalDataWritten: totalWrittenMetric,
            SmartAttributes: smartAttrs,
            NvmeHealth: nvmeHealth,
            WindowsHealthStatus: wmiHealthSummary, IsNvme: isNvme);
    }

    private static LogicalVolumeTelemetry UnavailableVolume(LogicalVolumeInfo vol, DateTimeOffset timestamp, string reason) =>
        new(
            vol.VolumeId,
            vol.DriveLetter,
            vol.Label,
            vol.FileSystem,
            vol.PhysicalDriveIndex,
            TelemetryMetric.Unavailable(vol.VolumeId, $"{vol.VolumeId}:total", "StorageCapacity", "GiB", timestamp, DriveInfoSource, MetricAvailabilityState.TemporarilyUnavailable, reason),
            TelemetryMetric.Unavailable(vol.VolumeId, $"{vol.VolumeId}:used", "StorageUsed", "GiB", timestamp, DriveInfoSource, MetricAvailabilityState.TemporarilyUnavailable, reason),
            TelemetryMetric.Unavailable(vol.VolumeId, $"{vol.VolumeId}:available", "StorageAvailable", "GiB", timestamp, DriveInfoSource, MetricAvailabilityState.TemporarilyUnavailable, reason),
            TelemetryMetric.Unavailable(vol.VolumeId, $"{vol.VolumeId}:utilization", "Utilization", "%", timestamp, DriveInfoSource, MetricAvailabilityState.TemporarilyUnavailable, reason));

    private (Dictionary<int, double?> ReadRates, Dictionary<int, double?> WriteRates) ReadPhysicalDiskRates(ref int sensorErrorCount)
    {
        var reads = new Dictionary<int, double?>();
        var writes = new Dictionary<int, double?>();

        try
        {
            if (!PerformanceCounterCategory.Exists("PhysicalDisk"))
            {
                return (reads, writes);
            }

            var cat = new PerformanceCounterCategory("PhysicalDisk");
            InstanceDataCollectionCollection data = cat.ReadCategory();

            ExtractDiskRate(data["Disk Read Bytes/sec"], _prevReadSamples, reads);
            ExtractDiskRate(data["Disk Write Bytes/sec"], _prevWriteSamples, writes);
        }
        catch
        {
            sensorErrorCount++;
        }

        return (reads, writes);
    }

    private static void ExtractDiskRate(
        InstanceDataCollection? collection,
        Dictionary<string, CounterSample> prevMap,
        Dictionary<int, double?> output)
    {
        if (collection is null) return;

        foreach (InstanceData item in collection.Values)
        {
            string name = item.InstanceName;
            if (name.Equals("_Total", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int? diskIndex = ParsePhysicalDiskInstanceIndex(name);
            if (!diskIndex.HasValue) continue;

            if (prevMap.TryGetValue(name, out CounterSample prev))
            {
                float bytesPerSec = CounterSample.Calculate(prev, item.Sample);
                if (float.IsFinite(bytesPerSec) && bytesPerSec >= 0f)
                {
                    output[diskIndex.Value] = bytesPerSec / BytesPerMiB;
                }
            }

            prevMap[name] = item.Sample;
        }
    }

    private static int? ParsePhysicalDiskInstanceIndex(string instanceName)
    {
        int spaceIdx = instanceName.IndexOf(' ');
        string prefix = spaceIdx > 0 ? instanceName[..spaceIdx] : instanceName;
        return int.TryParse(prefix, out int idx) ? idx : null;
    }

    private sealed record MsftDiskInfo(string Model, string MediaType, string? BusType, long? SizeBytes, string HealthSummary);

    private static Dictionary<int, MsftDiskInfo> QueryMsftPhysicalDisks()
    {
        var map = new Dictionary<int, MsftDiskInfo>();
        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(
                "SELECT DeviceId, FriendlyName, MediaType, BusType, Size, HealthStatus FROM MSFT_PhysicalDisk"));

            foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
            {
                using (obj)
                {
                    string? devId = obj["DeviceId"]?.ToString();
                    if (!int.TryParse(devId, out int idx)) continue;

                    string model = (obj["FriendlyName"]?.ToString() ?? $"Physical Drive {idx}").Trim();
                    ushort mediaCode = obj["MediaType"] is ushort mc ? mc : (ushort)0;
                    ushort busCode = obj["BusType"] is ushort bc ? bc : (ushort)0;
                    ushort? healthCode = obj["HealthStatus"] as ushort?;
                    long? size = obj["Size"] is ulong sz && sz > 0 ? (long)sz : null;

                    map[idx] = new MsftDiskInfo(
                        model,
                        DecodeMsftMediaType(mediaCode),
                        DecodeMsftBusType(busCode),
                        size,
                        DecodeHealthStatus(healthCode));
                }
            }
        }
        catch
        {
            // Fallback gracefully if Storage WMI namespace is unavailable.
        }
        return map;
    }

    private Dictionary<int, DriveReliabilityCache> QueryReliabilityData()
    {
        var result = new Dictionary<int, DriveReliabilityCache>();
        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            scope.Connect();

            using var diskSearcher = new ManagementObjectSearcher(scope, new ObjectQuery(
                "SELECT DeviceId, HealthStatus FROM MSFT_PhysicalDisk"));
            foreach (ManagementObject disk in diskSearcher.Get().OfType<ManagementObject>())
            {
                using (disk)
                {
                    if (!int.TryParse(disk["DeviceId"]?.ToString(), out int idx)) continue;
                    ushort? healthCode = disk["HealthStatus"] as ushort?;
                    string healthSummary = DecodeHealthStatus(healthCode);

                    double? tempC = null;
                    double? wear = null;
                    double? poh = null;
                    double? rErr = null;
                    double? wErr = null;
                    bool denied = false;

                    try
                    {
                        foreach (ManagementObject rel in disk.GetRelated("MSFT_StorageReliabilityCounter").OfType<ManagementObject>())
                        {
                            using (rel)
                            {
                                if (rel["Temperature"] is byte t && t > 0 && t < 120) tempC = t;
                                else if (rel["Temperature"] is ushort tu && tu > 0 && tu < 120) tempC = tu;

                                if (rel["Wear"] is byte w && w <= 100) wear = w;
                                if (rel["PowerOnHours"] is uint h && h > 0) poh = h;
                                if (rel["ReadErrorsTotal"] is ulong re) rErr = re;
                                if (rel["WriteErrorsTotal"] is ulong we) wErr = we;
                                break;
                            }
                        }
                    }
                    catch (ManagementException mex) when (mex.ErrorCode == ManagementStatus.AccessDenied)
                    {
                        denied = true;
                        _reliabilityAccessDenied = true;
                    }
                    catch
                    {
                        // Leave individual reliability counter fields null.
                    }

                    result[idx] = new DriveReliabilityCache(
                        healthSummary,
                        tempC,
                        wear,
                        poh,
                        rErr,
                        wErr,
                        denied,
                        denied ? "Reliability counters require elevated access." : null);
                }
            }
        }
        catch (ManagementException mex) when (mex.ErrorCode == ManagementStatus.AccessDenied)
        {
            _reliabilityAccessDenied = true;
        }
        catch
        {
            // Storage WMI unavailable.
        }

        return result;
    }

    private static Dictionary<string, int> MapLogicalDrivesToPhysicalIndices()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var diskSearcher = new ManagementObjectSearcher("SELECT DeviceID, Index FROM Win32_DiskDrive");
            foreach (ManagementObject disk in diskSearcher.Get().OfType<ManagementObject>())
            {
                using (disk)
                {
                    if (disk["Index"] is not uint diskIdx) continue;
                    foreach (ManagementObject partition in disk.GetRelated("Win32_DiskPartition").OfType<ManagementObject>())
                    {
                        using (partition)
                        {
                            foreach (ManagementObject logical in partition.GetRelated("Win32_LogicalDisk").OfType<ManagementObject>())
                            {
                                using (logical)
                                {
                                    string? letter = logical["DeviceID"]?.ToString();
                                    if (!string.IsNullOrWhiteSpace(letter))
                                    {
                                        map[letter] = (int)diskIdx;
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Mapping is best-effort; volumes still function independently.
        }
        return map;
    }

    private static string CombineDriveType(string mediaType, string? busType)
    {
        if (string.Equals(busType, "NVMe", StringComparison.OrdinalIgnoreCase))
        {
            return "NVMe SSD";
        }

        if (mediaType is "SSD" or "HDD" && !string.IsNullOrWhiteSpace(busType) && busType != "Unknown")
        {
            return $"{busType} {mediaType}";
        }

        return mediaType;
    }

    private static string DecodeMsftMediaType(ushort code) => code switch
    {
        3 => "HDD",
        4 => "SSD",
        5 => "SCM",
        _ => "Unknown"
    };

    private static string DecodeMsftBusType(ushort code) => code switch
    {
        1 => "SCSI",
        3 => "ATA",
        7 => "USB",
        8 => "RAID",
        10 => "SAS",
        11 => "SATA",
        12 => "SD",
        14 => "Virtual",
        17 => "NVMe",
        _ => "Unknown"
    };

    internal static string DecodeHealthStatus(ushort? code) => code switch
    {
        null => "Unavailable",
        0 => "Healthy",
        1 => "Warning",
        2 => "Unhealthy",
        _ => "Unknown"
    };
}
