using Vergil.Core.Contracts;
using Vergil.Core.Diagnostics;
using Vergil.Core.Maintenance;
using Vergil.Core.Notifications;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Settings;
using Vergil.Core.Telemetry;
using Vergil.Elevated;
using Vergil.Infrastructure.Diagnostics;
using Vergil.Infrastructure.Hardware;
using Vergil.Infrastructure.Notifications;
using Vergil.Infrastructure.Persistence;
using Xunit;

namespace Vergil.Tests;

/// <summary>
/// Comprehensive Task 011D regression suite covering V-11, V-19, V-20, V-21, V-22, V-23, V-25, and V-28.
/// Exercises end-to-end propagation across parsers, IPC contracts, monitors, diagnostics, notifications,
/// session history, and SQLite persistence using deterministic synthetic fixtures.
/// </summary>
public sealed class TelemetryAndDiagnostics011DTests : IDisposable
{
    private readonly string _tempDir;

    public TelemetryAndDiagnostics011DTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"vergil-011d-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore transient cleanup lock on Windows.
        }
    }

    private string CreateDbPath(string name) => Path.Combine(_tempDir, name);

    private static byte[] BuildNvmeHealthLog(
        byte criticalWarning = 0,
        ushort compositeKelvin = 313, // ~39.9 °C
        byte availableSpare = 100,
        byte availableSpareThreshold = 10,
        byte percentageUsed = 5,
        ulong powerOnHours = 500,
        ulong mediaErrorsLow = 0,
        ulong mediaErrorsHigh = 0)
    {
        byte[] log = new byte[512];
        log[0] = criticalWarning;
        log[1] = (byte)(compositeKelvin & 0xFF);
        log[2] = (byte)((compositeKelvin >> 8) & 0xFF);
        log[3] = availableSpare;
        log[4] = availableSpareThreshold;
        log[5] = percentageUsed;
        BitConverter.TryWriteBytes(log.AsSpan(128, 8), powerOnHours);
        BitConverter.TryWriteBytes(log.AsSpan(160, 8), mediaErrorsLow);
        BitConverter.TryWriteBytes(log.AsSpan(168, 8), mediaErrorsHigh);
        return log;
    }

    private static ElevatedStorageSmartReading ToElevatedReading(int driveIndex, AdvancedSensorProvider.NvmeSmartParsed parsed) =>
        new(
            DriveIndex: driveIndex,
            TemperatureC: parsed.TemperatureC,
            WearPercent: null,
            PowerOnHours: parsed.PowerOnHours,
            ReadErrorsTotal: null,
            WriteErrorsTotal: null,
            DataSource: "Vergil.Elevated (Windows Storage WMI + NVMe SMART IOCTL)",
            HasNvmeHealthLog: true,
            NvmeCriticalWarning: parsed.CriticalWarning,
            NvmeAvailableSparePercent: parsed.AvailableSparePercent,
            NvmeAvailableSpareThresholdPercent: parsed.AvailableSpareThresholdPercent,
            NvmePercentageUsed: parsed.PercentageUsed,
            NvmeMediaErrors: parsed.MediaErrors,
            NvmeMediaErrorsApproximate: parsed.MediaErrorsIsApproximate);

    // =========================================================================
    // V-11 — NVMe Health Evidence Lost in Transit (End-to-End)
    // =========================================================================

    [Fact]
    public void V11_NonzeroCriticalWarning_PropagatesEndToEnd_ToMonitorDiagnosticsNotificationsAndPersistence()
    {
        DateTimeOffset now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        byte[] log = BuildNvmeHealthLog(criticalWarning: 0x05, availableSpare: 85, availableSpareThreshold: 10, percentageUsed: 20, mediaErrorsLow: 0);
        var parsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(log);
        Assert.NotNull(parsed);
        Assert.Equal((byte)0x05, parsed!.CriticalWarning);

        var elev = ToElevatedReading(0, parsed);
        Assert.True(elev.HasNvmeHealthLog);
        Assert.Equal((byte)0x05, elev.NvmeCriticalWarning);
        Assert.Null(elev.ReadErrorsTotal);

        var driveInfo = new PhysicalDriveInfo("disk:0", 0, "Samsung SSD 990 PRO 2TB", "NVMe SSD", "NVMe", 2_000_000_000_000, "NVMe");
        PhysicalDriveTelemetry drive = BuildDrive(driveInfo, now, elev, readMiB: 10, writeMiB: 5);

        Assert.NotNull(drive.NvmeHealth);
        Assert.Equal((byte)0x05, drive.NvmeHealth!.CriticalWarning);
        Assert.Equal(MetricAvailabilityState.Available, drive.NvmeHealth.CriticalWarningAvailability);
        Assert.Equal("Unhealthy", drive.HealthSummary);
        Assert.Contains(drive.SmartAttributes, a => a.Id == "NVME_CW" && a.Value == 5);

        // Downstream diagnostics classification
        var diagSvc = CreateDiagnosticsServiceWithSnapshot(BuildBaseSnapshot(now, drives: [drive]));
        var diagRes = RunSingleSyncDiagnostic(diagSvc, DiagnosticCheckIds.StorageHealthSmart);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, diagRes.Status);
        Assert.Contains(diagRes.Findings, f => f.Detail.Contains("NVMe Critical Warning = 0x05", StringComparison.OrdinalIgnoreCase));

        // Downstream notification evaluation -> Critical
        var notif = new NotificationService(NotificationSettings.Default, clock: () => now);
        notif.EvaluateTelemetry(BuildBaseSnapshot(now, drives: [drive]));
        var alert = Assert.Single(notif.GetSnapshot().Items, n => n.Category == NotificationCategory.Storage);
        Assert.Equal(NotificationSeverity.Critical, alert.Severity);

        // Persisted evidence extraction
        var persisted = TelemetryPersistenceExtractor.ExtractValidatedSamples(BuildBaseSnapshot(now, drives: [drive]));
        Assert.Contains(persisted, s => s.SensorId == "disk:0:nvme:criticalWarning" && s.Value == 5);
    }

    [Fact]
    public void V11_NonzeroMediaErrors_NeverMappedToReadErrorsTotal_AndTriggersFindingsAndPersistence()
    {
        DateTimeOffset now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        byte[] log = BuildNvmeHealthLog(criticalWarning: 0, availableSpare: 98, availableSpareThreshold: 10, percentageUsed: 12, mediaErrorsLow: 7);
        var parsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(log);
        Assert.NotNull(parsed);
        Assert.Equal(7.0, parsed!.MediaErrors);

        var elev = ToElevatedReading(0, parsed);
        Assert.Null(elev.ReadErrorsTotal);
        Assert.Equal(7.0, elev.NvmeMediaErrors);

        var driveInfo = new PhysicalDriveInfo("disk:0", 0, "WD Black SN850X", "NVMe SSD", "NVMe", 1_000_000_000_000, "NVMe");
        PhysicalDriveTelemetry drive = BuildDrive(driveInfo, now, elev, readMiB: 0, writeMiB: 0);

        Assert.NotNull(drive.NvmeHealth);
        Assert.Equal(7.0, drive.NvmeHealth!.MediaErrors);
        Assert.DoesNotContain(drive.SmartAttributes, a => a.Id == "RERR");
        Assert.Contains(drive.SmartAttributes, a => a.Id == "NVME_MEDIA_ERR" && a.Value == 7.0);
        Assert.Equal("Warning", drive.HealthSummary);

        var diagSvc = CreateDiagnosticsServiceWithSnapshot(BuildBaseSnapshot(now, drives: [drive]));
        var diagRes = RunSingleSyncDiagnostic(diagSvc, DiagnosticCheckIds.StorageHealthSmart);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, diagRes.Status);
        Assert.Contains(diagRes.Findings, f => f.Detail.Contains("NVMe Media Errors = 7", StringComparison.OrdinalIgnoreCase));

        var persisted = TelemetryPersistenceExtractor.ExtractValidatedSamples(BuildBaseSnapshot(now, drives: [drive]));
        Assert.Contains(persisted, s => s.SensorId == "disk:0:nvme:mediaErrors" && s.Value == 7.0);
    }

    [Fact]
    public void V11_AvailableSpareEvaluatedAgainstControllerReportedThreshold_NotGenericConstant()
    {
        DateTimeOffset now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var driveInfo = new PhysicalDriveInfo("disk:0", 0, "Enterprise NVMe", "NVMe SSD", "NVMe", 1_000_000_000_000, "NVMe");

        // Case A: AvailableSpare = 14%, Controller Threshold = 15% -> BELOW controller threshold => Warning / FindingsDetected
        var belowParsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(BuildNvmeHealthLog(availableSpare: 14, availableSpareThreshold: 15, percentageUsed: 30));
        PhysicalDriveTelemetry driveBelow = BuildDrive(driveInfo, now, ToElevatedReading(0, belowParsed!));
        Assert.Equal("Warning", driveBelow.HealthSummary);
        Assert.Equal(14.0, driveBelow.NvmeHealth!.AvailableSparePercent);
        Assert.Equal(15.0, driveBelow.NvmeHealth.AvailableSpareThresholdPercent);

        var diagBelow = RunSingleSyncDiagnostic(CreateDiagnosticsServiceWithSnapshot(BuildBaseSnapshot(now, drives: [driveBelow])), DiagnosticCheckIds.StorageHealthSmart);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, diagBelow.Status);

        // Case B: AvailableSpare = 14%, Controller Threshold = 10% -> ABOVE controller threshold => Healthy / Passed
        var aboveParsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(BuildNvmeHealthLog(availableSpare: 14, availableSpareThreshold: 10, percentageUsed: 30));
        PhysicalDriveTelemetry driveAbove = BuildDrive(driveInfo, now, ToElevatedReading(0, aboveParsed!));
        Assert.Equal("Healthy", driveAbove.HealthSummary);

        var diagAbove = RunSingleSyncDiagnostic(CreateDiagnosticsServiceWithSnapshot(BuildBaseSnapshot(now, drives: [driveAbove])), DiagnosticCheckIds.StorageHealthSmart);
        Assert.Equal(DiagnosticCheckStatus.Passed, diagAbove.Status);
    }

    [Theory]
    [InlineData((byte)100)]
    [InlineData((byte)120)]
    [InlineData((byte)255)]
    public void V11_PercentageUsed_100_120_255_PreservedAsEnduranceEstimateNotDeviceFailure(byte rawPctUsed)
    {
        DateTimeOffset now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var parsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(
            BuildNvmeHealthLog(criticalWarning: 0, availableSpare: 80, availableSpareThreshold: 10, percentageUsed: rawPctUsed, mediaErrorsLow: 0));
        Assert.NotNull(parsed);
        Assert.Equal((double)rawPctUsed, parsed!.PercentageUsed);

        var driveInfo = new PhysicalDriveInfo("disk:0", 0, "High-Endurance NVMe", "NVMe SSD", "NVMe", 1_000_000_000_000, "NVMe");
        PhysicalDriveTelemetry drive = BuildDrive(driveInfo, now, ToElevatedReading(0, parsed));

        Assert.Equal((double)rawPctUsed, drive.NvmeHealth!.PercentageUsed);
        Assert.Equal(0.0, drive.Health.Value); // Remaining life clamped at 0%
        Assert.NotEqual("Unhealthy", drive.HealthSummary); // Endurance estimate != confirmed failure!
        Assert.Equal("Endurance Reached (Estimate)", drive.HealthSummary);
        Assert.Contains(drive.SmartAttributes, a => a.Id == "NVME_USED" && a.Value == rawPctUsed);

        var persisted = TelemetryPersistenceExtractor.ExtractValidatedSamples(BuildBaseSnapshot(now, drives: [drive]));
        Assert.Contains(persisted, s => s.SensorId == "disk:0:nvme:percentageUsed" && s.Value == rawPctUsed);

        // Diagnostic detects endurance finding without falsely declaring confirmed device failure; notification is Warning, not Critical.
        var notif = new NotificationService(NotificationSettings.Default, clock: () => now);
        notif.EvaluateTelemetry(BuildBaseSnapshot(now, drives: [drive]));
        Assert.DoesNotContain(notif.GetSnapshot().Items, n => n.Severity == NotificationSeverity.Critical);
    }

    [Fact]
    public void V11_PartialAndUnavailableHealthEvidence_NeverUnqualifiedPassed_WhilePreservingConfirmedWarnings()
    {
        DateTimeOffset now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var driveInfo = new PhysicalDriveInfo("disk:0", 0, "Partial NVMe", "NVMe SSD", "NVMe", 1_000_000_000_000, "NVMe");

        // All-zero unpopulated 512-byte buffer -> parser returns null
        Assert.Null(AdvancedSensorProvider.ParseNvmeHealthInfoLog(new byte[512]));

        // Partial coverage (AvailableSpare missing/invalid >100) with no warnings -> Inconclusive, NEVER Passed
        var partialHealthyElev = new ElevatedStorageSmartReading(
            DriveIndex: 0, TemperatureC: 40, WearPercent: null, PowerOnHours: 100,
            ReadErrorsTotal: null, WriteErrorsTotal: null,
            DataSource: "Vergil.Elevated (NVMe SMART IOCTL)",
            HasNvmeHealthLog: true, NvmeCriticalWarning: 0,
            NvmeAvailableSparePercent: null, NvmeAvailableSpareThresholdPercent: 10,
            NvmePercentageUsed: 5, NvmeMediaErrors: 0);
        PhysicalDriveTelemetry partialDrive = BuildDrive(driveInfo, now, partialHealthyElev);
        Assert.True(partialDrive.NvmeHealth!.IsPartialCoverage);
        Assert.Equal(MetricAvailabilityState.Unsupported, partialDrive.NvmeHealth.AvailableSpareAvailability);

        var partialDiag = RunSingleSyncDiagnostic(CreateDiagnosticsServiceWithSnapshot(BuildBaseSnapshot(now, drives: [partialDrive])), DiagnosticCheckIds.StorageHealthSmart);
        Assert.Equal(DiagnosticCheckStatus.Inconclusive, partialDiag.Status);

        // Partial coverage WITH confirmed CriticalWarning -> FindingsDetected MUST be preserved!
        var partialWarnElev = partialHealthyElev with { NvmeCriticalWarning = 0x04 };
        PhysicalDriveTelemetry partialWarnDrive = BuildDrive(driveInfo, now, partialWarnElev);
        var partialWarnDiag = RunSingleSyncDiagnostic(CreateDiagnosticsServiceWithSnapshot(BuildBaseSnapshot(now, drives: [partialWarnDrive])), DiagnosticCheckIds.StorageHealthSmart);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, partialWarnDiag.Status);
    }

    [Fact]
    public async Task V11_HealthySupportedNvme_AndEndToEndSqlitePersistence_PreservesTypedFields()
    {
        DateTimeOffset now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var parsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(
            BuildNvmeHealthLog(criticalWarning: 0, compositeKelvin: 311, availableSpare: 100, availableSpareThreshold: 10, percentageUsed: 3, powerOnHours: 250, mediaErrorsLow: 0));
        Assert.NotNull(parsed);

        var driveInfo = new PhysicalDriveInfo("disk:0", 0, "SK hynix P41 Platinum", "NVMe SSD", "NVMe", 1_000_000_000_000, "NVMe");
        PhysicalDriveTelemetry drive = BuildDrive(driveInfo, now, ToElevatedReading(0, parsed!), readMiB: 12, writeMiB: 4);

        Assert.Equal("Healthy", drive.HealthSummary);
        Assert.False(drive.NvmeHealth!.IsPartialCoverage);

        var diag = RunSingleSyncDiagnostic(CreateDiagnosticsServiceWithSnapshot(BuildBaseSnapshot(now, drives: [drive])), DiagnosticCheckIds.StorageHealthSmart);
        Assert.Equal(DiagnosticCheckStatus.Passed, diag.Status);

        // End-to-end SQLite persistence round-trip
        var samples = TelemetryPersistenceExtractor.ExtractValidatedSamples(BuildBaseSnapshot(now, drives: [drive]));
        string dbPath = CreateDbPath("v11-nvme.db");
        using var store = new SqlitePersistenceStore(dbPath);
        store.EnqueueTelemetryBatch(now, samples);
        await store.FlushAsync();

        var stats = store.GetStorageStatistics();
        Assert.True(stats.TelemetrySampleCount >= 5);
        Assert.Contains(samples, s => s.SensorId == "disk:0:nvme:criticalWarning" && s.Value == 0);
        Assert.Contains(samples, s => s.SensorId == "disk:0:nvme:availableSpare" && s.Value == 100);
        Assert.Contains(samples, s => s.SensorId == "disk:0:nvme:availableSpareThreshold" && s.Value == 10);
        Assert.Contains(samples, s => s.SensorId == "disk:0:nvme:percentageUsed" && s.Value == 3);
        Assert.Contains(samples, s => s.SensorId == "disk:0:nvme:mediaErrors" && s.Value == 0);
    }

    // =========================================================================
    // V-19 — Incorrect GPU Identity Attribution
    // =========================================================================

    [Fact]
    public void V19_HybridAndMultiGpuAndIdenticallyNamedAndReordered_MatchStrictlyByVerifiedHardwareIdentity()
    {
        var igpu = new GpuDeviceInfo(
            DeviceId: "gpu:pnp:pci_ven_1002_dev_1638_inst0",
            Name: "AMD Radeon(TM) Graphics", Vendor: "AMD", AdapterKind: GpuAdapterKind.Integrated,
            Luid: "luid_0x00000000_0x00010001", DedicatedVramBytes: null, SharedSystemMemoryBytes: 8L << 30,
            DriverVersion: "31.0", DriverDate: "2026-01-01", PassiveMonitoringOnly: true,
            PnpDeviceId: @"PCI\VEN_1002&DEV_1638\INST0", PciBusId: "0000:05:00.0", PciVendorId: 0x1002, PciDeviceId: 0x1638, HasVerifiedIdentity: true);

        var dgpuA = new GpuDeviceInfo(
            DeviceId: "gpu:pnp:pci_ven_10de_dev_2684_slot1",
            Name: "NVIDIA GeForce RTX 4090", Vendor: "NVIDIA", AdapterKind: GpuAdapterKind.Dedicated,
            Luid: "luid_0x00000000_0x00010002", DedicatedVramBytes: 24L << 30, SharedSystemMemoryBytes: 8L << 30,
            DriverVersion: "560.94", DriverDate: "2026-02-01", PassiveMonitoringOnly: true,
            PnpDeviceId: @"PCI\VEN_10DE&DEV_2684\SLOT1", PciBusId: "0000:01:00.0", PciVendorId: 0x10DE, PciDeviceId: 0x2684, HasVerifiedIdentity: true);

        // Identically named second NVIDIA GPU on a different PCI slot!
        var dgpuB = new GpuDeviceInfo(
            DeviceId: "gpu:pnp:pci_ven_10de_dev_2684_slot2",
            Name: "NVIDIA GeForce RTX 4090", Vendor: "NVIDIA", AdapterKind: GpuAdapterKind.Dedicated,
            Luid: "luid_0x00000000_0x00010003", DedicatedVramBytes: 24L << 30, SharedSystemMemoryBytes: 8L << 30,
            DriverVersion: "560.94", DriverDate: "2026-02-01", PassiveMonitoringOnly: true,
            PnpDeviceId: @"PCI\VEN_10DE&DEV_2684\SLOT2", PciBusId: "0000:02:00.0", PciVendorId: 0x10DE, PciDeviceId: 0x2684, HasVerifiedIdentity: true);

        var readings = new List<ElevatedGpuSensorReading>
        {
            new("AMD Radeon(TM) Graphics", "AMD", IsDedicated: false, WasSkippedAsAsleep: false, TemperatureC: 44, null, 12, 1200, 1600, 15, null, "ADL2", PnpDeviceId: igpu.PnpDeviceId, PciBusId: igpu.PciBusId, PciVendorId: 0x1002, PciDeviceId: 0x1638),
            new("NVIDIA GeForce RTX 4090", "NVIDIA", IsDedicated: true, WasSkippedAsAsleep: false, TemperatureC: 72, null, 88, 2500, 10500, 380, 1900, "NVML", PnpDeviceId: dgpuA.PnpDeviceId, PciBusId: dgpuA.PciBusId, AdapterUuid: "GPU-AAA", PciVendorId: 0x10DE, PciDeviceId: 0x2684),
            new("NVIDIA GeForce RTX 4090", "NVIDIA", IsDedicated: true, WasSkippedAsAsleep: false, TemperatureC: 49, null, 5, 420, 810, 28, 0, "NVML", PnpDeviceId: dgpuB.PnpDeviceId, PciBusId: dgpuB.PciBusId, AdapterUuid: "GPU-BBB", PciVendorId: 0x10DE, PciDeviceId: 0x2684)
        };

        // 1. Original enumeration order [igpu, dgpuA, dgpuB]
        IReadOnlyList<GpuDeviceInfo> order1 = [igpu, dgpuA, dgpuB];
        var (mIgpu1, noteIgpu1) = GpuMonitor.MatchElevatedGpu(readings, igpu, order1);
        var (mA1, noteA1) = GpuMonitor.MatchElevatedGpu(readings, dgpuA, order1);
        var (mB1, noteB1) = GpuMonitor.MatchElevatedGpu(readings, dgpuB, order1);
        Assert.Null(noteIgpu1); Assert.Equal(44, mIgpu1!.TemperatureC);
        Assert.Null(noteA1); Assert.Equal(72, mA1!.TemperatureC); Assert.Equal("GPU-AAA", mA1.AdapterUuid);
        Assert.Null(noteB1); Assert.Equal(49, mB1!.TemperatureC); Assert.Equal("GPU-BBB", mB1.AdapterUuid);

        // 2. Reversed enumeration order [dgpuB, dgpuA, igpu] -> exact same associations!
        IReadOnlyList<GpuDeviceInfo> order2 = [dgpuB, dgpuA, igpu];
        var (mA2, _) = GpuMonitor.MatchElevatedGpu(readings, dgpuA, order2);
        var (mB2, _) = GpuMonitor.MatchElevatedGpu(readings, dgpuB, order2);
        Assert.Equal(72, mA2!.TemperatureC);
        Assert.Equal(49, mB2!.TemperatureC);

        // 3. Ambiguous provider associations: identically named adapters WITHOUT verified PnP/PCI Bus ID -> withheld!
        var ambigA = dgpuA with { DeviceId = "gpu:luid:1", PnpDeviceId = null, PciBusId = null, HasVerifiedIdentity = false };
        var ambigB = dgpuB with { DeviceId = "gpu:luid:2", PnpDeviceId = null, PciBusId = null, HasVerifiedIdentity = false };
        IReadOnlyList<GpuDeviceInfo> ambigInventory = [ambigA, ambigB];
        var (ambigMatchA, ambigNoteA) = GpuMonitor.MatchElevatedGpu(readings, ambigA, ambigInventory);
        var (ambigMatchB, ambigNoteB) = GpuMonitor.MatchElevatedGpu(readings, ambigB, ambigInventory);
        Assert.Null(ambigMatchA);
        Assert.Null(ambigMatchB);
        Assert.False(string.IsNullOrWhiteSpace(ambigNoteA));
        Assert.False(string.IsNullOrWhiteSpace(ambigNoteB));
    }

    [Fact]
    public async Task DashboardGpuHistory_ReopenedMixedBucketsKeepSeparateRawSamplePopulations()
    {
        const string id = "gpu:pnp:fixture_a";
        const string roleKey = "gpu:dedicated:temperature";
        string adapterKey = TelemetryHistoryTracker.GetGpuAdapterSensorKey(id, "temperature");
        long bucket = DateTimeOffset.UtcNow.AddMinutes(-25).ToUnixTimeSeconds() / 300 * 300;
        DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(bucket);
        string path = CreateDbPath("mixed-history.db");
        using (var store = new SqlitePersistenceStore(path))
        {
            foreach (var (minute, legacy, verified) in new (int, double?, double?)[]
                     { (0, 40, null), (5, 50, 70), (6, 60, 80), (10, null, 90) })
            {
                var ts = start.AddMinutes(minute);
                var rows = new List<PersistedTelemetrySample>();
                if (legacy.HasValue) rows.Add(new(ts, "old-role", "Legacy", "DedicatedGpu", roleKey, "Temperature", legacy.Value, "°C", "fixture"));
                if (verified.HasValue) rows.Add(new(ts, id, "Adapter A", "DedicatedGpu", adapterKey, "Temperature", verified.Value, "°C", "fixture"));
                store.EnqueueTelemetryBatch(ts, rows);
            }
            await store.FlushAsync();
        }

        using var reopened = new SqlitePersistenceStore(path);
        var hist = reopened.QueryPersistedHistory("24h");
        Assert.True(hist.IsAvailable);
        Assert.Equal(new double?[] { 40, 55, null }, hist.Points.Select(p => p.DedicatedGpuTemperature));
        Assert.Equal(new double?[] { null, 75, 90 }, hist.Points.Select(p => p.GpuTemperaturesByDeviceId?.GetValueOrDefault(id)));
        Assert.Equal(hist.Points.Select(p => p.DedicatedGpuTemperature), hist.Points.Select(p => p.PrimaryGpuTemperature));
        Assert.Equal(50d, hist.Stats["gpu:primary:temperature"].Avg);
        var legacyStats = hist.Stats[roleKey];
        Assert.True(legacyStats.IsLegacyRoleAggregate);
        Assert.Equal((3, 40d, 50d, 60d), (legacyStats.ValidSampleCount, legacyStats.Min, legacyStats.Avg, legacyStats.Max));
        var adapterStats = hist.Stats[adapterKey];
        Assert.Equal((3, 70d, 80d, 90d), (adapterStats.ValidSampleCount, adapterStats.Min, adapterStats.Avg, adapterStats.Max));
        var tracker = new TelemetryHistoryTracker();
        var metadata = reopened.QueryPersistedHistory("1h");
        tracker.HydrateFromPersistedPoints(reopened.LoadRecentHistoryPoints(TimeSpan.FromHours(1)),
            metadata.IntegratedGpuName, metadata.DedicatedGpuName, metadata.PrimaryGpuName, metadata.GpuNamesByDeviceId);
        var session = tracker.QueryRange("1h");
        Assert.Equal(50d, session.Stats[TelemetryHistoryTracker.GetGpuAdapterSensorKey("unverified-history:role:dedicated", "temperature")].Avg);
        Assert.Equal(80d, session.Stats[adapterKey].Avg);

        const string replacementId = "gpu:pnp:fixture_b";
        const string legacyId = "unverified-history:role:dedicated";
        var replacement = BuildGpuTelemetry(replacementId, "Adapter B", GpuAdapterKind.Dedicated, 45, 50,
            start.AddMinutes(11), @"PCI\FIXTURE_B", "0000:01:00.0");
        foreach (var (minute, value) in new (int, double?)[] { (11, 45), (12, 47), (13, null), (14, 55) })
        {
            var ts = start.AddMinutes(minute);
            replacement = replacement with
            {
                Temperature = replacement.Temperature with
                {
                    Timestamp = ts, Value = value,
                    Availability = value.HasValue ? MetricAvailabilityState.Available : MetricAvailabilityState.TemporarilyUnavailable
                }
            };
            tracker.RecordSample(ts, null, null, replacement.Temperature, null, null,
                dedicatedGpuTemperature: replacement.Temperature, dedicatedGpuName: replacement.Name,
                primaryGpuName: replacement.Name, gpus: [replacement]);
        }

        var liveRange = tracker.QueryRange("1h");
        Assert.True(liveRange.IsAvailable);
        Assert.False(liveRange.IsPersisted);
        Assert.False(liveRange.Stats[roleKey].IsLegacyRoleAggregate);
        Assert.Equal("Adapter A", liveRange.Stats[adapterKey].HardwareName);
        string replacementKey = TelemetryHistoryTracker.GetGpuAdapterSensorKey(replacementId, "temperature");
        Assert.Equal("Adapter B", liveRange.Stats[replacementKey].HardwareName);

        void CheckSeries(string seriesId, double?[] expected)
        {
            Assert.Equal(expected, liveRange.Points.Select(p => p.GpuTemperaturesByDeviceId?.GetValueOrDefault(seriesId)));
            var values = expected.OfType<double>().ToArray();
            var stats = liveRange.Stats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(seriesId, "temperature")];
            Assert.Equal((values.Length, values.Min(), Math.Round(values.Average(), 2), values.Max(), expected[^1]),
                (stats.ValidSampleCount, stats.Min, stats.Avg, stats.Max, stats.Current));
        }
        CheckSeries(legacyId,      [40, null, 50, 60, null, null, null, null, null, null]);
        CheckSeries(id,            [null, null, 70, 80, null, 90, null, null, null, null]);
        CheckSeries(replacementId, [null, null, null, null, null, null, 45, 47, null, 55]);

        // The rendered integration test supplies a fresh temporary file for this actual session response.
        if (Environment.GetEnvironmentVariable("VERGIL_TEST_DASHBOARD_HISTORY") is { Length: > 0 } output)
        {
            var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
            options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
            using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
            System.Text.Json.JsonSerializer.Serialize(file, new
            {
                history = liveRange, snapshot = BuildBaseSnapshot(start.AddMinutes(14), gpus: [replacement])
            }, options);
        }
    }

    [Fact]
    public async Task V19_IndependentSessionAndPersistedHistories_DeviceReplacement_AndLegacyPreservation()
    {
        DateTimeOffset t1 = DateTimeOffset.UtcNow.AddMinutes(-45);
        DateTimeOffset t2 = t1.AddMinutes(5);
        DateTimeOffset t3 = t1.AddMinutes(10);

        // Two same-vendor dedicated GPUs with distinct verified DeviceIds
        string idCard1 = "gpu:pnp:pci_ven_10de_dev_2684_slot1";
        string idCard2 = "gpu:pnp:pci_ven_10de_dev_2684_slot2";
        string idReplacement = "gpu:pnp:pci_ven_10de_dev_2782_slot1"; // Replaced card 1 with a different GPU

        var tracker = new TelemetryHistoryTracker();
        tracker.RecordSample(t1, null, null, null, null, null, gpus:
        [
            BuildGpuTelemetry(idCard1, "NVIDIA GeForce RTX 4090", GpuAdapterKind.Dedicated, 71.0, 80.0, t1, @"PCI\VEN_10DE&DEV_2684\SLOT1", "0000:01:00.0"),
            BuildGpuTelemetry(idCard2, "NVIDIA GeForce RTX 4090", GpuAdapterKind.Dedicated, 45.0, 10.0, t1, @"PCI\VEN_10DE&DEV_2684\SLOT2", "0000:02:00.0")
        ]);
        tracker.RecordSample(t2, null, null, null, null, null, gpus:
        [
            BuildGpuTelemetry(idCard1, "NVIDIA GeForce RTX 4090", GpuAdapterKind.Dedicated, 75.0, 90.0, t2, @"PCI\VEN_10DE&DEV_2684\SLOT1", "0000:01:00.0"),
            BuildGpuTelemetry(idCard2, "NVIDIA GeForce RTX 4090", GpuAdapterKind.Dedicated, 47.0, 12.0, t2, @"PCI\VEN_10DE&DEV_2684\SLOT2", "0000:02:00.0")
        ]);

        var sessionStats = tracker.GetSessionStatsSnapshot();
        var card1Session = sessionStats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(idCard1, "temperature")];
        var card2Session = sessionStats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(idCard2, "temperature")];
        Assert.Equal(71.0, card1Session.Min);
        Assert.Equal(75.0, card1Session.Max);
        Assert.Equal(45.0, card2Session.Min);
        Assert.Equal(47.0, card2Session.Max);

        // Persisted SQLite test: legacy role-level history + two physical adapters + device replacement!
        string dbPath = CreateDbPath("v19-gpu-history.db");
        using var store = new SqlitePersistenceStore(dbPath);

        // Seed pre-011D legacy role-level GPU sample
        DateTimeOffset tLegacy = t1.AddMinutes(-30);
        store.EnqueueTelemetryBatch(tLegacy,
        [
            new PersistedTelemetrySample(tLegacy, "gpu:dedicated:nvidia:legacy_rtx", "Legacy RTX 3080", "DedicatedGpu", "gpu:dedicated:temperature", "Temperature", 68.0, "°C", "Legacy NVML")
        ]);

        // Persist two distinct GPUs via TelemetryPersistenceExtractor
        var snap1 = BuildBaseSnapshot(t1, gpus:
        [
            BuildGpuTelemetry(idCard1, "NVIDIA GeForce RTX 4090", GpuAdapterKind.Dedicated, 71.0, 80.0, t1, @"PCI\VEN_10DE&DEV_2684\SLOT1", "0000:01:00.0"),
            BuildGpuTelemetry(idCard2, "NVIDIA GeForce RTX 4090", GpuAdapterKind.Dedicated, 45.0, 10.0, t1, @"PCI\VEN_10DE&DEV_2684\SLOT2", "0000:02:00.0")
        ]);
        store.EnqueueTelemetryBatch(t1, TelemetryPersistenceExtractor.ExtractValidatedSamples(snap1));

        // Hardware replacement at t3: idReplacement replaces idCard1 -> must NOT inherit idCard1's 71°C history!
        var snap3 = BuildBaseSnapshot(t3, gpus:
        [
            BuildGpuTelemetry(idReplacement, "NVIDIA GeForce RTX 4070 Ti", GpuAdapterKind.Dedicated, 55.0, 30.0, t3, @"PCI\VEN_10DE&DEV_2782\SLOT1", "0000:01:00.0")
        ]);
        store.EnqueueTelemetryBatch(t3, TelemetryPersistenceExtractor.ExtractValidatedSamples(snap3));
        await store.FlushAsync();

        TelemetryHistoryResponse hist = store.QueryPersistedHistory("24h", t3.AddMinutes(1));
        Assert.True(hist.IsAvailable);
        Assert.True(hist.HasLegacyRoleGpuHistory);

        // Legacy role-level history preserved separately as legacy aggregate, never assigned to individual physical devices
        var legacyStats = hist.Stats["gpu:dedicated:temperature"];
        Assert.True(legacyStats.IsLegacyRoleAggregate);
        Assert.Equal(1, legacyStats.ValidSampleCount);
        Assert.Equal(68.0, legacyStats.Max);

        // Card 1, Card 2, and Replacement card each retain strictly independent persisted histories!
        var pCard1 = hist.Stats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(idCard1, "temperature")];
        var pCard2 = hist.Stats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(idCard2, "temperature")];
        var pRepl = hist.Stats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(idReplacement, "temperature")];
        Assert.False(pCard1.IsLegacyRoleAggregate);
        Assert.Equal(1, pCard1.ValidSampleCount); Assert.Equal(71.0, pCard1.Max);
        Assert.Equal(1, pCard2.ValidSampleCount); Assert.Equal(45.0, pCard2.Max);
        Assert.Equal(1, pRepl.ValidSampleCount); Assert.Equal(55.0, pRepl.Max);
        Assert.Equal(55.0, pRepl.Current);
        Assert.Null(pCard1.Current); // Card 1 was absent at latest tick t3!
    }

    // =========================================================================
    // V-20 — Unsupported Battery Measurement Units
    // =========================================================================

    [Fact]
    public void V20_AbsoluteRelativeMissingUnknownRateMultiBatteryNoBatteryAndRatioCompatibility()
    {
        DateTimeOffset now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var acDischarging = new NativeMethods.SystemPowerStatus
        {
            ACLineStatus = 0, BatteryFlag = 1, BatteryLifePercent = 76, BatteryLifeTime = 14400
        };

        // 1. Absolute-capacity battery (BATTERY_CAPACITY_RELATIVE NOT set) -> mWh and W
        var absBi = new NativeMethods.BatteryInformation
        {
            Capabilities = 0x80000000u, // BATTERY_SYSTEM_BATTERY only
            Chemistry = System.Text.Encoding.ASCII.GetBytes("LION"),
            DesignedCapacity = 90000, FullChargedCapacity = 81000, CycleCount = 42
        };
        var absBs = new NativeMethods.BatteryStatus
        {
            PowerState = NativeMethods.BatteryDischarging, Capacity = 61560, Rate = -18500
        };
        var absReading = BatteryMonitor.ParseIoctlStructures("battery:0", "Battery #1", true, absBi, true, absBs)!;
        var absTel = BatteryMonitor.BuildTelemetry(new BatteryInventory(true, "battery:0", "Primary", "Lithium-ion", 90000), true, acDischarging, [absReading], now);
        Assert.False(absTel.IsRelativeCapacity);
        Assert.Equal("mWh", absTel.DesignCapacity.Unit);
        Assert.Equal(90000, absTel.DesignCapacity.Value);
        Assert.Equal("mWh", absTel.FullChargeCapacity.Unit);
        Assert.Equal(10.0, absTel.BatteryWear.Value);
        Assert.Equal("W", absTel.PowerRate.Unit);
        Assert.Equal(-18.5, absTel.PowerRate.Value);

        // 2. Relative-capacity battery (BATTERY_CAPACITY_RELATIVE set) -> NEVER mWh, NEVER W!
        var relBi = new NativeMethods.BatteryInformation
        {
            Capabilities = 0x80000000u | NativeMethods.BatteryCapacityRelative,
            Chemistry = System.Text.Encoding.ASCII.GetBytes("LION"),
            DesignedCapacity = 1000, FullChargedCapacity = 850, CycleCount = 12
        };
        var relBs = new NativeMethods.BatteryStatus
        {
            PowerState = NativeMethods.BatteryDischarging, Capacity = 680, Rate = -120
        };
        var relReading = BatteryMonitor.ParseIoctlStructures("battery:0", "Battery #1", true, relBi, true, relBs)!;
        var relTel = BatteryMonitor.BuildTelemetry(new BatteryInventory(true, "battery:0", "RelBat", "Lithium-ion", null, IsRelativeCapacity: true), true, acDischarging, [relReading], now);
        Assert.True(relTel.IsRelativeCapacity);
        Assert.Equal("relative", relTel.DesignCapacity.Unit);
        Assert.Equal("relative", relTel.FullChargeCapacity.Unit);
        Assert.Equal(15.0, relTel.BatteryWear.Value); // Compatible relative ratio
        Assert.Equal(MetricAvailabilityState.Unsupported, relTel.PowerRate.Availability); // Relative rate NEVER labeled W!
        Assert.Null(relTel.PowerRate.Value);

        // 3. Missing capacity information (BATTERY_UNKNOWN_CAPACITY) + 4. Unknown rate (BATTERY_UNKNOWN_RATE)
        var unkBi = new NativeMethods.BatteryInformation
        {
            Capabilities = 0x80000000u,
            DesignedCapacity = NativeMethods.BatteryUnknownCapacity,
            FullChargedCapacity = NativeMethods.BatteryUnknownCapacity
        };
        var unkBs = new NativeMethods.BatteryStatus
        {
            PowerState = NativeMethods.BatteryDischarging,
            Capacity = NativeMethods.BatteryUnknownCapacity,
            Rate = NativeMethods.BatteryUnknownRate
        };
        var unkReading = BatteryMonitor.ParseIoctlStructures("battery:0", "Battery #1", true, unkBi, true, unkBs)!;
        var unkTel = BatteryMonitor.BuildTelemetry(new BatteryInventory(true, "battery:0", "UnkBat", null, null), true, acDischarging, [unkReading], now);
        Assert.Equal(MetricAvailabilityState.Unsupported, unkTel.DesignCapacity.Availability);
        Assert.Equal(MetricAvailabilityState.Unsupported, unkTel.FullChargeCapacity.Availability);
        Assert.Equal(MetricAvailabilityState.Unsupported, unkTel.BatteryWear.Availability);
        Assert.Equal(MetricAvailabilityState.Unsupported, unkTel.PowerRate.Availability);
        Assert.Equal(76.0, unkTel.ChargePercent.Value); // System-wide charge % preserved!

        // 5. Multiple batteries with distinct measurements (heterogeneous absolute + relative -> never combines incompatible operands!)
        var pack1 = BatteryMonitor.ParseIoctlStructures("battery:0", "Internal Pack", true, absBi, true, absBs)!;
        var pack2 = BatteryMonitor.ParseIoctlStructures("battery:1", "Slice Pack", true, relBi, true, relBs)!;
        var multiTel = BatteryMonitor.BuildTelemetry(new BatteryInventory(true, "battery:0", "Dual Battery", "Lithium-ion", null, IsRelativeCapacity: true, BatteryCount: 2), true, acDischarging, [pack1, pack2], now);
        Assert.Equal(2, multiTel.Devices!.Count);
        Assert.Equal("mWh", multiTel.Devices[0].CapacityUnit);
        Assert.Equal("relative", multiTel.Devices[1].CapacityUnit);
        Assert.Equal(10.0, multiTel.Devices[0].BatteryWear.Value);
        Assert.Equal(15.0, multiTel.Devices[1].BatteryWear.Value);
        Assert.Equal(MetricAvailabilityState.Unsupported, multiTel.BatteryWear.Availability); // Does NOT combine mWh + relative!
        Assert.Equal(76.0, multiTel.ChargePercent.Value); // System-wide status preserved!
        Assert.False(string.IsNullOrWhiteSpace(multiTel.MeasurementLimitationNote));

        // 6. No battery present
        var desktopTel = BatteryMonitor.BuildTelemetry(new BatteryInventory(false, null, null, null, null), true, new NativeMethods.SystemPowerStatus { ACLineStatus = 1, BatteryFlag = 128 }, [], now);
        Assert.False(desktopTel.HasBattery);
        Assert.Equal("NotPresent", desktopTel.ChargeState);
        Assert.Equal(MetricAvailabilityState.Unsupported, desktopTel.ChargePercent.Availability);

        // 7. Compatible vs incompatible ratio operands
        Assert.Equal(20.0, BatteryMonitor.ComputeCompatibleRatioPercent(40000, "mWh", "battery:0", 50000, "mWh", "battery:0", isWearRatio: true));
        Assert.Null(BatteryMonitor.ComputeCompatibleRatioPercent(400, "relative", "battery:0", 50000, "mWh", "battery:0", isWearRatio: true));
        Assert.Null(BatteryMonitor.ComputeCompatibleRatioPercent(40000, "mWh", "battery:0", 50000, "mWh", "battery:1", isWearRatio: true));
    }

    // =========================================================================
    // V-21 — Desired Fan Speed Represented as Measured RPM
    // =========================================================================

    [Fact]
    public void V21_DesiredSpeedNeverReportedAsMeasuredRpm_WhileGenuineTachometerPreserved()
    {
        DateTimeOffset now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var monitor = new CoolingMonitor();

        // 1. DesiredSpeed available WITHOUT measured tachometer RPM -> Metric is Unsupported (null, NEVER 0), TargetSpeed is separate
        var desiredOnlyPayload = new AdvancedSensorSnapshotPayload(
            now, false, null, null, null, null, null, [], [],
            Fans: [new ElevatedFanReading("System", "Chassis Fan", Rpm: 0, "Vergil.Elevated (Windows WMI Win32_Fan.DesiredSpeed Target)", IsMeasuredTachometer: false, DesiredSpeedRpm: 2400)],
            DiagnosticsNotes: []);
        CoolingTelemetry desiredOnly = monitor.Sample(now, [], desiredOnlyPayload);
        var desiredFan = Assert.Single(desiredOnly.Fans);
        Assert.Equal(MetricAvailabilityState.Unsupported, desiredFan.Metric.Availability);
        Assert.Null(desiredFan.Metric.Value);
        Assert.NotNull(desiredFan.TargetSpeed);
        Assert.Equal("FanTargetSpeed", desiredFan.TargetSpeed!.MetricType);
        Assert.Equal(2400, desiredFan.TargetSpeed.Value);
        Assert.Contains("DesiredSpeed", desiredOnly.LimitationNote!, StringComparison.OrdinalIgnoreCase);

        // 2. Genuine tachometer reading (e.g., NVML GPU Fan RPM) -> Available measured RPM preserved!
        var tachPayload = new AdvancedSensorSnapshotPayload(
            now, false, null, null, null, null, null, [], [],
            Fans: [new ElevatedFanReading("NVIDIA GeForce RTX 4090", "GPU Fan 0", Rpm: 1550, "Vergil.Elevated (Official NVIDIA NVML / nvml.dll)", IsMeasuredTachometer: true)],
            DiagnosticsNotes: []);
        CoolingTelemetry tachResult = monitor.Sample(now, [], tachPayload);
        var tachFan = Assert.Single(tachResult.Fans);
        Assert.Equal(MetricAvailabilityState.Available, tachFan.Metric.Availability);
        Assert.Equal(1550, tachFan.Metric.Value);
        Assert.Null(tachFan.TargetSpeed);

        // 3. Unsupported cooling hardware (no fans) -> empty fans, honest limitation note
        CoolingTelemetry emptyResult = monitor.Sample(now, [], null);
        Assert.Empty(emptyResult.Fans);
        Assert.Contains("not exposed", emptyResult.LimitationNote!, StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // V-22 — Missing Evidence Classified as Passing Diagnostic
    // =========================================================================

    [Fact]
    public void V22_PendingRestartAndBatteryHealth_TrackObservationCoverageSeparatelyFromFindings()
    {
        var absent = (string name) => new DiagnosticsService.RegistryIndicatorObservation(name, DiagnosticsService.RegistryIndicatorState.ObservedAbsent);
        var present = (string name) => new DiagnosticsService.RegistryIndicatorObservation(name, DiagnosticsService.RegistryIndicatorState.ObservedPresent, $"{name} present");
        var failed = (string name) => new DiagnosticsService.RegistryIndicatorObservation(name, DiagnosticsService.RegistryIndicatorState.ObservationFailed, Error: "Access denied");

        // 1. Inaccessible registry indicators -> Inconclusive (NEVER Passed)
        var (allFailStatus, _, _) = DiagnosticsService.EvaluatePendingRestartObservation(new DiagnosticsService.PendingRestartObservation(
            failed("CBS Pending"), failed("CBS InProgress"), failed("WU Required"), failed("Rename"), failed("PFRO")));
        Assert.Equal(DiagnosticCheckStatus.Inconclusive, allFailStatus);

        // 2. Partially available restart info (no findings + 1 failed) -> Inconclusive
        var (partialClearStatus, _, _) = DiagnosticsService.EvaluatePendingRestartObservation(new DiagnosticsService.PendingRestartObservation(
            absent("CBS Pending"), absent("CBS InProgress"), failed("WU Required"), absent("Rename"), absent("PFRO")));
        Assert.Equal(DiagnosticCheckStatus.Inconclusive, partialClearStatus);

        // 3. Confirmed abnormal finding alongside incomplete evidence -> FindingsDetected preserved!
        var (partialWarnStatus, partialWarnSummary, _) = DiagnosticsService.EvaluatePendingRestartObservation(new DiagnosticsService.PendingRestartObservation(
            present("CBS Pending"), absent("CBS InProgress"), failed("WU Required"), absent("Rename"), absent("PFRO")));
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, partialWarnStatus);
        Assert.Contains("partial coverage", partialWarnSummary, StringComparison.OrdinalIgnoreCase);

        // 4. Complete healthy registry observation -> Passed
        var (allClearStatus, _, _) = DiagnosticsService.EvaluatePendingRestartObservation(new DiagnosticsService.PendingRestartObservation(
            absent("CBS Pending"), absent("CBS InProgress"), absent("WU Required"), absent("Rename"), absent("PFRO")));
        Assert.Equal(DiagnosticCheckStatus.Passed, allClearStatus);

        // 5. Present battery with unavailable health/wear data -> Inconclusive (NEVER Passed)
        DateTimeOffset now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var batNoWear = new BatteryTelemetry(
            HasBattery: true, AcAdapterStatus: "Connected", ChargeState: "Charging",
            ChargePercent: new TelemetryMetric("battery:0", "battery:charge", "BatteryCharge", 80, "%", now, "Win32", MetricAvailabilityState.Available),
            DesignCapacity: TelemetryMetric.Unavailable("battery:0", "battery:design", "BatteryCapacity", "mWh", now, "IOCTL", MetricAvailabilityState.Unsupported),
            FullChargeCapacity: TelemetryMetric.Unavailable("battery:0", "battery:full", "BatteryCapacity", "mWh", now, "IOCTL", MetricAvailabilityState.Unsupported),
            BatteryWear: TelemetryMetric.Unavailable("battery:0", "battery:wear", "BatteryWear", "%", now, "IOCTL", MetricAvailabilityState.Unsupported),
            ChargeCycles: TelemetryMetric.Unavailable("battery:0", "battery:cycles", "BatteryCycles", "cycles", now, "IOCTL", MetricAvailabilityState.Unsupported),
            EstimatedRemainingTime: TelemetryMetric.Unavailable("battery:0", "battery:rem", "BatteryRemainingTime", "s", now, "Win32", MetricAvailabilityState.TemporarilyUnavailable),
            PowerRate: TelemetryMetric.Unavailable("battery:0", "battery:power", "Power", "W", now, "IOCTL", MetricAvailabilityState.Unsupported));
        var batInv = new BatteryInventory(true, "battery:0", "Laptop Battery", "Lithium-ion", null);

        var (batInconclusive, _, _) = DiagnosticsService.EvaluateBatteryHealth(batNoWear, batInv);
        Assert.Equal(DiagnosticCheckStatus.Inconclusive, batInconclusive);

        // 6. Complete healthy battery observation -> Passed
        var batHealthy = batNoWear with
        {
            DesignCapacity = new TelemetryMetric("battery:0", "battery:design", "BatteryCapacity", 80000, "mWh", now, "IOCTL", MetricAvailabilityState.Available),
            FullChargeCapacity = new TelemetryMetric("battery:0", "battery:full", "BatteryCapacity", 74000, "mWh", now, "IOCTL", MetricAvailabilityState.Available),
            BatteryWear = new TelemetryMetric("battery:0", "battery:wear", "BatteryWear", 7.5, "%", now, "IOCTL", MetricAvailabilityState.Available)
        };
        var (batPassed, _, _) = DiagnosticsService.EvaluateBatteryHealth(batHealthy, batInv);
        Assert.Equal(DiagnosticCheckStatus.Passed, batPassed);

        // 7. Confirmed high battery wear alongside missing pack in multi-battery -> FindingsDetected!
        var highWearDev = new BatteryDeviceTelemetry("battery:0", "Pack 1", "Lithium-ion", false, "mWh", "Discharging",
            batHealthy.ChargePercent, batHealthy.DesignCapacity, batHealthy.FullChargeCapacity,
            new TelemetryMetric("battery:0", "battery:0:wear", "BatteryWear", 48.0, "%", now, "IOCTL", MetricAvailabilityState.Available),
            batHealthy.ChargeCycles, batHealthy.PowerRate);
        var unknownWearDev = new BatteryDeviceTelemetry("battery:1", "Pack 2", "Lithium-ion", false, "mWh", "Discharging",
            batNoWear.ChargePercent, batNoWear.DesignCapacity, batNoWear.FullChargeCapacity, batNoWear.BatteryWear, batNoWear.ChargeCycles, batNoWear.PowerRate);
        var multiWarnBat = batNoWear with { Devices = [highWearDev, unknownWearDev] };
        var (batMultiWarn, batMultiSummary, _) = DiagnosticsService.EvaluateBatteryHealth(multiWarnBat, batInv);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, batMultiWarn);
        Assert.Contains("partial coverage", batMultiSummary, StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // V-23 — Incorrect Localized SFC Classification
    // =========================================================================

    [Fact]
    public void V23_LocalizedSfcClassifier_GermanCleanViolationSupportedLanguagesConflictsUnknownAndNonzeroExit()
    {
        // 1. German clean phrase (previously misclassified as FindingsDetected due to substring overlap!)
        var deClean = DiagnosticOutputClassifier.ClassifySfcVerifyOnly(
            0, "Der Windows-Ressourcenschutz hat keine Integritätsverletzungen gefunden.", null);
        Assert.Equal(DiagnosticCheckStatus.Passed, deClean.Status);

        var deScanClean = MaintenanceOutputClassifier.ClassifySfcScanNow(
            0, "Der Windows-Ressourcenschutz hat keine Integritätsverletzungen gefunden.", null);
        Assert.Equal(MaintenanceOperationStatus.Completed, deScanClean.Status);
        Assert.False(deScanClean.RestartRecommended);

        // 2. German violation result
        var deViolation = DiagnosticOutputClassifier.ClassifySfcVerifyOnly(
            0, "Der Windows-Ressourcenschutz hat Integritätsverletzungen gefunden. Weitere Informationen finden Sie in der Datei \"CBS.Log\".", null);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, deViolation.Status);

        // 3. Supported language fixtures (EN, IT, FR, ES, PT)
        Assert.Equal(DiagnosticCheckStatus.Passed, DiagnosticOutputClassifier.ClassifySfcVerifyOnly(0, "Windows Resource Protection did not find any integrity violations.", null).Status);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, DiagnosticOutputClassifier.ClassifySfcVerifyOnly(0, "Windows Resource Protection found integrity violations.", null).Status);
        Assert.Equal(DiagnosticCheckStatus.Passed, DiagnosticOutputClassifier.ClassifySfcVerifyOnly(0, "Protezione risorse di Windows: nessuna violazione di integrità trovata.", null).Status);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, DiagnosticOutputClassifier.ClassifySfcVerifyOnly(0, "Protezione risorse di Windows: sono state trovate violazioni di integrità.", null).Status);
        Assert.Equal(DiagnosticCheckStatus.Passed, DiagnosticOutputClassifier.ClassifySfcVerifyOnly(0, "La protection des ressources Windows n'a trouvé aucune violation d'intégrité.", null).Status);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, DiagnosticOutputClassifier.ClassifySfcVerifyOnly(0, "La protection des ressources Windows a trouvé des violations d'intégrité.", null).Status);
        Assert.Equal(DiagnosticCheckStatus.Passed, DiagnosticOutputClassifier.ClassifySfcVerifyOnly(0, "Protección de recursos de Windows no encontró ninguna infracción de integridad.", null).Status);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, DiagnosticOutputClassifier.ClassifySfcVerifyOnly(0, "Protección de recursos de Windows encontró infracciones de integridad.", null).Status);
        Assert.Equal(DiagnosticCheckStatus.Passed, DiagnosticOutputClassifier.ClassifySfcVerifyOnly(0, "A Proteção de Recursos do Windows não encontrou nenhuma violação de integridade.", null).Status);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, DiagnosticOutputClassifier.ClassifySfcVerifyOnly(0, "A Proteção de Recursos do Windows encontrou violações de integridade.", null).Status);

        // 4. Conflicting output (both clean and violation statements) -> conservative Inconclusive
        var conflicting = DiagnosticOutputClassifier.ClassifySfcVerifyOnly(
            0, "Windows Resource Protection did not find any integrity violations.\nWindows Resource Protection found integrity violations.", null);
        Assert.Equal(DiagnosticCheckStatus.Inconclusive, conflicting.Status);

        // 5. Unknown localized output with exit code 0 -> Inconclusive (NEVER Passed)
        var unknown = DiagnosticOutputClassifier.ClassifySfcVerifyOnly(0, "Неизвестный локализованный вывод проверки.", null);
        Assert.Equal(DiagnosticCheckStatus.Inconclusive, unknown.Status);

        // 6. Nonzero exit codes -> Failed (explicit failure precedence even if clean phrase appears)
        Assert.Equal(DiagnosticCheckStatus.Failed, DiagnosticOutputClassifier.ClassifySfcVerifyOnly(1, "Access denied.", null).Status);
        Assert.Equal(DiagnosticCheckStatus.Failed, DiagnosticOutputClassifier.ClassifySfcVerifyOnly(2, "Windows Resource Protection did not find any integrity violations.", null).Status);
        Assert.Equal(DiagnosticCheckStatus.Failed, DiagnosticOutputClassifier.ClassifySfcVerifyOnly(0, "Der Windows-Ressourcenschutz konnte den angeforderten Vorgang nicht ausführen.", null).Status);
    }

    // =========================================================================
    // V-25 — Stale / Mismatched Historical Data & Consistent Current Semantics
    // =========================================================================

    [Fact]
    public async Task V25_SessionAndPersistedCurrentSemantics_MatchWhenLatestSampleIsMissing_PreservingEarlierValidStats()
    {
        DateTimeOffset t1 = new(2026, 12, 3, 11, 0, 0, TimeSpan.Zero);
        DateTimeOffset t2 = t1.AddSeconds(30);
        DateTimeOffset t3 = t1.AddSeconds(60); // Latest tick: CPU temperature sensor is MISSING/UNAVAILABLE!

        // 1. Session TelemetryHistoryTracker
        var tracker = new TelemetryHistoryTracker();
        tracker.RecordSample(t1,
            new TelemetryMetric("cpu:0", "cpu:temperature:primary", "Temperature", 52.0, "°C", t1, "AMD ADL2", MetricAvailabilityState.Available),
            new TelemetryMetric("cpu:0", "cpu:utilization:total", "Utilization", 20.0, "%", t1, "Win32", MetricAvailabilityState.Available),
            null, null, null);
        tracker.RecordSample(t2,
            new TelemetryMetric("cpu:0", "cpu:temperature:primary", "Temperature", 58.0, "°C", t2, "AMD ADL2", MetricAvailabilityState.Available),
            new TelemetryMetric("cpu:0", "cpu:utilization:total", "Utilization", 25.0, "%", t2, "Win32", MetricAvailabilityState.Available),
            null, null, null);
        tracker.RecordSample(t3,
            TelemetryMetric.Unavailable("cpu:0", "cpu:temperature:primary", "Temperature", "°C", t3, "AMD ADL2", MetricAvailabilityState.TemporarilyUnavailable),
            new TelemetryMetric("cpu:0", "cpu:utilization:total", "Utilization", 30.0, "%", t3, "Win32", MetricAvailabilityState.Available),
            null, null, null);

        var sessionResp = tracker.QueryRange("15m", t3);
        var sessionCpuTemp = sessionResp.Stats["cpu:temperature"];
        var sessionCpuUtil = sessionResp.Stats["cpu:utilization"];

        // 2. Persisted SqlitePersistenceStore with identical timeline (t1 valid, t2 valid, t3 CPU temp missing while tick exists)
        string dbPath = CreateDbPath("v25-current.db");
        using var store = new SqlitePersistenceStore(dbPath);
        store.EnqueueTelemetryBatch(t1,
        [
            new PersistedTelemetrySample(t1, "cpu:0", "CPU", "Cpu", "cpu:temperature:primary", "Temperature", 52.0, "°C", "AMD ADL2"),
            new PersistedTelemetrySample(t1, "cpu:0", "CPU", "Cpu", "cpu:utilization:total", "Utilization", 20.0, "%", "Win32")
        ]);
        store.EnqueueTelemetryBatch(t2,
        [
            new PersistedTelemetrySample(t2, "cpu:0", "CPU", "Cpu", "cpu:temperature:primary", "Temperature", 58.0, "°C", "AMD ADL2"),
            new PersistedTelemetrySample(t2, "cpu:0", "CPU", "Cpu", "cpu:utilization:total", "Utilization", 25.0, "%", "Win32")
        ]);
        store.EnqueueTelemetryBatch(t3,
        [
            // Latest tick t3 has utilization, NO CPU temperature reading!
            new PersistedTelemetrySample(t3, "cpu:0", "CPU", "Cpu", "cpu:utilization:total", "Utilization", 30.0, "%", "Win32")
        ]);
        await store.FlushAsync();

        var persistedResp = store.QueryPersistedHistory("15m", t3);
        var persistedCpuTemp = persistedResp.Stats["cpu:temperature"];
        var persistedCpuUtil = persistedResp.Stats["cpu:utilization"];

        // Both session and persisted MUST report Current == null for CPU temperature at t3,
        // while preserving Min/Avg/Max/ValidSampleCount and explicit LastKnownValue + LastKnownTimestampUtc!
        Assert.Null(sessionCpuTemp.Current);
        Assert.Null(persistedCpuTemp.Current);
        Assert.Equal(52.0, sessionCpuTemp.Min); Assert.Equal(52.0, persistedCpuTemp.Min);
        Assert.Equal(55.0, sessionCpuTemp.Avg); Assert.Equal(55.0, persistedCpuTemp.Avg);
        Assert.Equal(58.0, sessionCpuTemp.Max); Assert.Equal(58.0, persistedCpuTemp.Max);
        Assert.Equal(2, sessionCpuTemp.ValidSampleCount); Assert.Equal(2, persistedCpuTemp.ValidSampleCount);
        Assert.Equal(58.0, sessionCpuTemp.LastKnownValue); Assert.Equal(58.0, persistedCpuTemp.LastKnownValue);
        Assert.Equal(t2, sessionCpuTemp.LastKnownTimestampUtc); Assert.Equal(t2, persistedCpuTemp.LastKnownTimestampUtc);

        // Sensor that WAS present at latest tick t3 reports exact Current in both session and persisted
        Assert.Equal(30.0, sessionCpuUtil.Current);
        Assert.Equal(30.0, persistedCpuUtil.Current);
    }

    // =========================================================================
    // V-28 — Hardware-Independent Thermal Severity
    // =========================================================================

    [Fact]
    public void V28_ThermalNotifications_DistinguishUserThresholdsFromVerifiedDeviceLimits_PreservingCooldownAndHysteresis()
    {
        DateTimeOffset clock = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var settings = NotificationSettings.Default with
        {
            CpuTempThresholdC = 80,
            GpuTempThresholdC = 80,
            SsdTempThresholdC = 60,
            CooldownSeconds = 300
        };
        var service = new NotificationService(settings, clock: () => clock);

        // 1 & 3. Unknown hardware-specific limits: even at 96 °C (threshold + 16 °C), NEVER Critical! Always Warning.
        var cpuHotUnknownLimit = BuildBaseSnapshot(clock, cpuTempC: 96.0, cpuThrottling: false);
        service.EvaluateTelemetry(cpuHotUnknownLimit);
        var cpuAlert = Assert.Single(service.GetSnapshot().Items, n => n.Category == NotificationCategory.Thermal);
        Assert.Equal(NotificationSeverity.Warning, cpuAlert.Severity);
        Assert.Equal("notif.cpuTemp.title", cpuAlert.TitleKey);

        // 2. Identical temperature (85 °C) on two GPUs with DIFFERENT verified operating limits (83 °C vs 95 °C):
        //    - GPU A (verified limit 83 °C) at 85 °C -> Critical!
        //    - GPU B (verified limit 95 °C) at 85 °C -> Warning (only exceeds user threshold 80 °C)!
        var gpuA = BuildGpuTelemetry("gpu:pci:01", "RTX 4070 Mobile", GpuAdapterKind.Dedicated, 85.0, 90.0, clock, criticalTempC: 83.0, criticalSource: "NVIDIA NVML Hardware Slowdown");
        var gpuB = BuildGpuTelemetry("gpu:pci:02", "RTX 4090 Desktop", GpuAdapterKind.Dedicated, 85.0, 90.0, clock, criticalTempC: 95.0, criticalSource: "NVIDIA NVML Hardware Slowdown");
        service.EvaluateTelemetry(BuildBaseSnapshot(clock, gpus: [gpuA, gpuB]));

        var items = service.GetSnapshot().Items;
        var alertA = Assert.Single(items, n => n.Parameters.TryGetValue("device", out var d) && d == "RTX 4070 Mobile");
        var alertB = Assert.Single(items, n => n.Parameters.TryGetValue("device", out var d) && d == "RTX 4090 Desktop");
        Assert.Equal(NotificationSeverity.Critical, alertA.Severity);
        Assert.Equal("notif.thermalHardwareCritical.title", alertA.TitleKey);
        Assert.Equal(NotificationSeverity.Warning, alertB.Severity);
        Assert.Equal("notif.gpuTemp.title", alertB.TitleKey);

        // 4. Verified device-reported critical thermal conditions:
        //    - CPU IsThermalThrottling == true -> Critical
        //    - NVMe CriticalWarning bit 1 (0x02) -> Critical
        var nvmeOverTempDrive = BuildDrive(
            new PhysicalDriveInfo("disk:0", 0, "Hot NVMe", "NVMe SSD", "NVMe", 1_000_000_000_000, "NVMe"),
            clock,
            ToElevatedReading(0, AdvancedSensorProvider.ParseNvmeHealthInfoLog(BuildNvmeHealthLog(criticalWarning: 0x02, compositeKelvin: 353))!));
        service.EvaluateTelemetry(BuildBaseSnapshot(clock, cpuTempC: 98.0, cpuThrottling: true, drives: [nvmeOverTempDrive]));

        Assert.Contains(service.GetSnapshot().Items, n => n.Severity == NotificationSeverity.Critical && n.TitleKey == "notif.thermalHardwareCritical.title" && n.Parameters["device"] == "Test CPU");
        Assert.Contains(service.GetSnapshot().Items, n => n.Severity == NotificationSeverity.Critical && n.TitleKey == "notif.thermalHardwareCritical.title" && n.Parameters["device"] == "Hot NVMe");

        // 5 & 6. Verify cooldown & hysteresis remain intact on a clean NotificationService instance
        var hSvc = new NotificationService(settings, clock: () => clock);
        hSvc.EvaluateTelemetry(BuildBaseSnapshot(clock, cpuTempC: 84.0));
        Assert.Single(hSvc.GetSnapshot().Items);
        Assert.Equal(NotificationSeverity.Warning, hSvc.GetSnapshot().Items[0].Severity);

        // Drop to 77 °C (> 80 - 5 = 75 °C) does NOT clear hysteresis even after cooldown elapses
        clock = clock.AddSeconds(400);
        hSvc.EvaluateTelemetry(BuildBaseSnapshot(clock, cpuTempC: 77.0));
        hSvc.EvaluateTelemetry(BuildBaseSnapshot(clock, cpuTempC: 84.0));
        Assert.Single(hSvc.GetSnapshot().Items);

        // Drop to 74 °C (<= 75 °C) after cooldown re-arms and triggers again
        hSvc.EvaluateTelemetry(BuildBaseSnapshot(clock, cpuTempC: 74.0));
        hSvc.EvaluateTelemetry(BuildBaseSnapshot(clock, cpuTempC: 84.0));
        Assert.Equal(2, hSvc.GetSnapshot().Items.Count);

        // Drop to 70 °C immediately, but within 300s cooldown -> suppressed
        clock = clock.AddSeconds(30);
        hSvc.EvaluateTelemetry(BuildBaseSnapshot(clock, cpuTempC: 70.0));
        hSvc.EvaluateTelemetry(BuildBaseSnapshot(clock, cpuTempC: 84.0));
        Assert.Equal(2, hSvc.GetSnapshot().Items.Count);
    }

    // =========================================================================
    // Task 011D-R1 — Targeted Telemetry Correctness (R1, R2, R3, R4)
    // =========================================================================

    [Fact]
    public async Task R1_GpuPersistentVsSessionLocalIdentity_PreventsCrossSessionAttributionForUnverifiedIds()
    {
        // The reopen below applies the production seven-day retention window.
        DateTimeOffset t1 = DateTimeOffset.UtcNow.AddMinutes(-10);
        DateTimeOffset t2 = t1.AddMinutes(5);

        // 1. Verified persistent GPU identity retains history across sessions (SQLite reopen).
        string verifiedId = GpuMonitor.BuildStableDeviceId(@"PCI\VEN_10DE&DEV_2684\SLOT1", "0000:01:00.0", 0x10DE, 0x2684, "luid_0x0_0x1", 0);
        Assert.StartsWith("gpu:pnp:", verifiedId, StringComparison.Ordinal);

        // 2. Unverified LUID / enumeration index produces session-local identity and MUST NOT persist cross-session history.
        string luidOnlyId = GpuMonitor.BuildStableDeviceId(null, null, null, null, "luid_0x00000000_0x00010001", 0);
        string idxOnlyId = GpuMonitor.BuildStableDeviceId(null, null, null, null, null, 1);
        Assert.StartsWith("gpu:session:luid:", luidOnlyId, StringComparison.Ordinal);
        Assert.StartsWith("gpu:session:idx:", idxOnlyId, StringComparison.Ordinal);

        var verifiedGpu = BuildGpuTelemetry(verifiedId, "NVIDIA GeForce RTX 4090", GpuAdapterKind.Dedicated, 72.0, 85.0, t1, @"PCI\VEN_10DE&DEV_2684\SLOT1", "0000:01:00.0");
        var unverifiedLuidGpu = BuildGpuTelemetry(luidOnlyId, "NVIDIA GeForce RTX 4090", GpuAdapterKind.Dedicated, 64.0, 40.0, t1, pnpId: null, pciBusId: null);
        var unverifiedIdxGpu = BuildGpuTelemetry(idxOnlyId, "NVIDIA GeForce RTX 4090", GpuAdapterKind.Dedicated, 51.0, 15.0, t1, pnpId: null, pciBusId: null);

        // Independent live & session history for two identical unverified adapters remains fully operational!
        var tracker = new TelemetryHistoryTracker();
        tracker.RecordSample(t1, null, null, null, null, null, gpus: [unverifiedLuidGpu, unverifiedIdxGpu]);
        var sessionStats = tracker.GetSessionStatsSnapshot();
        Assert.Equal(64.0, sessionStats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(luidOnlyId, "temperature")].Current);
        Assert.Equal(51.0, sessionStats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(idxOnlyId, "temperature")].Current);

        // TelemetryPersistenceExtractor persists ONLY verified persistent identities — NEVER session-local LUID or index keys!
        var extracted = TelemetryPersistenceExtractor.ExtractValidatedSamples(BuildBaseSnapshot(t1, gpus: [verifiedGpu, unverifiedLuidGpu, unverifiedIdxGpu]));
        Assert.Contains(extracted, s => s.HardwareId == verifiedId && s.SensorId == TelemetryHistoryTracker.GetGpuAdapterSensorKey(verifiedId, "temperature"));
        Assert.DoesNotContain(extracted, s => s.HardwareId.Contains("session", StringComparison.OrdinalIgnoreCase) || s.HardwareId.Contains("luid", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(extracted, s => s.SensorId.Contains(luidOnlyId, StringComparison.OrdinalIgnoreCase) || s.SensorId.Contains(idxOnlyId, StringComparison.OrdinalIgnoreCase));

        // Cross-session SQLite reopen: verified identity retains history, legacy role history stays preserved,
        // and even a pre-existing unverified LUID row in SQLite is NOT projected into verified adapter history!
        string dbPath = CreateDbPath("r1-gpu-sessions.db");
        using (var store1 = new SqlitePersistenceStore(dbPath))
        {
            store1.EnqueueTelemetryBatch(t1, extracted);
            store1.EnqueueTelemetryBatch(t2,
            [
                // Pre-existing legacy role-level row
                new PersistedTelemetrySample(t2, "gpu:dedicated:nvidia:legacy", "Legacy GPU", "DedicatedGpu", "gpu:dedicated:temperature", "Temperature", 66.0, "°C", "Legacy"),
                // Synthetic pre-R1 unverified LUID/index row (defense-in-depth check)
                new PersistedTelemetrySample(t2, "gpu:luid:0x1", "Old Unverified Card", "DedicatedGpu", "gpu:adapter:gpu:luid:0x1:temperature", "Temperature", 79.0, "°C", "Old")
            ]);
            await store1.FlushAsync();
        }

        using (var store2 = new SqlitePersistenceStore(dbPath))
        {
            var hist = store2.QueryPersistedHistory("24h", t2.AddMinutes(1));
            Assert.True(hist.IsAvailable);
            Assert.True(hist.HasLegacyRoleGpuHistory);
            Assert.True(hist.Stats["gpu:dedicated:temperature"].IsLegacyRoleAggregate);
            Assert.Equal(72.0, hist.Stats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(verifiedId, "temperature")].Max);
            Assert.DoesNotContain(hist.Stats.Keys, k => k.Contains("gpu:luid:", StringComparison.OrdinalIgnoreCase));
            Assert.False(hist.GpuNamesByDeviceId!.ContainsKey("gpu:luid:0x1"));
        }
    }

    [Fact]
    public void R2_PartialMultiBatteryCoverage_AtAcquisitionBoundary_NeverProducesPassedOrSubsetAggregates()
    {
        DateTimeOffset now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var sysPower = new NativeMethods.SystemPowerStatus
        {
            ACLineStatus = 0, BatteryFlag = 1, BatteryLifePercent = 68, BatteryLifeTime = 9000
        };
        var invMulti = new BatteryInventory(true, "battery:0", "Dual Battery System", "Lithium-ion", null, IsRelativeCapacity: false, BatteryCount: 2);

        var healthyBi = new NativeMethods.BatteryInformation
        {
            Capabilities = 0x80000000u,
            Chemistry = System.Text.Encoding.ASCII.GetBytes("LION"),
            DesignedCapacity = 50000, FullChargedCapacity = 46000, CycleCount = 30
        };
        var degradedBi = new NativeMethods.BatteryInformation
        {
            Capabilities = 0x80000000u,
            Chemistry = System.Text.Encoding.ASCII.GetBytes("LION"),
            DesignedCapacity = 50000, FullChargedCapacity = 24000, CycleCount = 520 // 52% wear (>= 40%)
        };
        var activeBs = new NativeMethods.BatteryStatus
        {
            PowerState = NativeMethods.BatteryDischarging, Capacity = 30000, Rate = -12000
        };

        var healthyPack0 = BatteryMonitor.ParseIoctlStructures("battery:0", "Battery #1", true, healthyBi, true, activeBs)!;
        var healthyPack1 = BatteryMonitor.ParseIoctlStructures("battery:1", "Battery #2", true, healthyBi, true, activeBs)!;
        var degradedPack0 = BatteryMonitor.ParseIoctlStructures("battery:0", "Battery #1", true, degradedBi, true, activeBs)!;

        // 1, 5, 6. Acquisition boundary: 2 detected interfaces, pack 0 healthy, pack 1 fails CreateFile/tag query!
        var partialHealthyEnum = BatteryMonitor.CollectBatteryEnumeration(idx => idx switch
        {
            0 => new BatteryMonitor.BatteryInterfaceProbeOutcome(true, false, null, healthyPack0, null),
            1 => new BatteryMonitor.BatteryInterfaceProbeOutcome(true, false, null, null, "Unable to open battery device handle (Win32 error 5)."),
            _ => new BatteryMonitor.BatteryInterfaceProbeOutcome(false, false, null, null, null)
        });
        Assert.Equal(2, partialHealthyEnum.DetectedInterfaceCount);
        Assert.Single(partialHealthyEnum.ObservedDevices);
        Assert.Single(partialHealthyEnum.FailedDevices);
        Assert.True(partialHealthyEnum.HasIncompleteCoverage);

        BatteryTelemetry partialHealthyTel = BatteryMonitor.BuildTelemetry(invMulti, true, sysPower, partialHealthyEnum, now);
        Assert.True(partialHealthyTel.HasIncompleteBatteryCoverage);
        Assert.Equal(2, partialHealthyTel.DetectedBatteryCount);
        Assert.Equal(1, partialHealthyTel.ObservedBatteryCount);
        Assert.Equal(2, partialHealthyTel.Devices!.Count);
        Assert.False(partialHealthyTel.Devices[0].ObservationFailed);
        Assert.Equal(8.0, partialHealthyTel.Devices[0].BatteryWear.Value);
        Assert.True(partialHealthyTel.Devices[1].ObservationFailed);
        // Aggregate capacity, wear, and power MUST be withheld (never misrepresenting 1 of 2 packs as complete!)
        Assert.NotEqual(MetricAvailabilityState.Available, partialHealthyTel.DesignCapacity.Availability);
        Assert.NotEqual(MetricAvailabilityState.Available, partialHealthyTel.FullChargeCapacity.Availability);
        Assert.NotEqual(MetricAvailabilityState.Available, partialHealthyTel.BatteryWear.Availability);
        Assert.NotEqual(MetricAvailabilityState.Available, partialHealthyTel.PowerRate.Availability);
        // Valid system-wide GetSystemPowerStatus remains available!
        Assert.Equal(MetricAvailabilityState.Available, partialHealthyTel.ChargePercent.Availability);
        Assert.Equal(68.0, partialHealthyTel.ChargePercent.Value);
        Assert.Equal("Disconnected", partialHealthyTel.AcAdapterStatus);

        var (partialHealthyVerdict, _, _) = DiagnosticsService.EvaluateBatteryHealth(partialHealthyTel, invMulti);
        Assert.Equal(DiagnosticCheckStatus.Inconclusive, partialHealthyVerdict);

        // 2. Two detected batteries, one abnormal (52% wear) and one unreadable -> FindingsDetected!
        var partialAbnormalEnum = BatteryMonitor.CollectBatteryEnumeration(idx => idx switch
        {
            0 => new BatteryMonitor.BatteryInterfaceProbeOutcome(true, false, null, degradedPack0, null),
            1 => new BatteryMonitor.BatteryInterfaceProbeOutcome(true, false, null, null, "IOCTL_BATTERY_QUERY_TAG failed (Win32 error 21)."),
            _ => new BatteryMonitor.BatteryInterfaceProbeOutcome(false, false, null, null, null)
        });
        BatteryTelemetry partialAbnormalTel = BatteryMonitor.BuildTelemetry(invMulti, true, sysPower, partialAbnormalEnum, now);
        var (partialAbnormalVerdict, partialAbnormalSummary, _) = DiagnosticsService.EvaluateBatteryHealth(partialAbnormalTel, invMulti);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, partialAbnormalVerdict);
        Assert.Contains("partial coverage", partialAbnormalSummary, StringComparison.OrdinalIgnoreCase);

        // 3. Two detected batteries with complete healthy observations -> Passed!
        var completeDualEnum = BatteryMonitor.CollectBatteryEnumeration(idx => idx switch
        {
            0 => new BatteryMonitor.BatteryInterfaceProbeOutcome(true, false, null, healthyPack0, null),
            1 => new BatteryMonitor.BatteryInterfaceProbeOutcome(true, false, null, healthyPack1, null),
            _ => new BatteryMonitor.BatteryInterfaceProbeOutcome(false, false, null, null, null)
        });
        BatteryTelemetry completeDualTel = BatteryMonitor.BuildTelemetry(invMulti, true, sysPower, completeDualEnum, now);
        Assert.False(completeDualTel.HasIncompleteBatteryCoverage);
        Assert.Equal(100000.0, completeDualTel.DesignCapacity.Value);
        Assert.Equal(-24.0, completeDualTel.PowerRate.Value);
        var (dualPassedVerdict, _, _) = DiagnosticsService.EvaluateBatteryHealth(completeDualTel, invMulti);
        Assert.Equal(DiagnosticCheckStatus.Passed, dualPassedVerdict);

        // 4. One confirmed battery with complete healthy observations -> Passed!
        var singleInv = new BatteryInventory(true, "battery:0", "Single Pack", "Lithium-ion", 50000, IsRelativeCapacity: false, BatteryCount: 1);
        var completeSingleEnum = BatteryMonitor.CollectBatteryEnumeration(idx => idx switch
        {
            0 => new BatteryMonitor.BatteryInterfaceProbeOutcome(true, false, null, healthyPack0, null),
            _ => new BatteryMonitor.BatteryInterfaceProbeOutcome(false, false, null, null, null)
        });
        BatteryTelemetry completeSingleTel = BatteryMonitor.BuildTelemetry(singleInv, true, sysPower, completeSingleEnum, now);
        Assert.False(completeSingleTel.HasIncompleteBatteryCoverage);
        var (singlePassedVerdict, _, _) = DiagnosticsService.EvaluateBatteryHealth(completeSingleTel, singleInv);
        Assert.Equal(DiagnosticCheckStatus.Passed, singlePassedVerdict);
    }

    [Fact]
    public async Task NvmePrecision_SqliteReopenPreservesRawBoundaryAndLegacyUnqualifiedRows()
    {
        var ts = DateTimeOffset.UtcNow.AddMinutes(-10);
        var info = new PhysicalDriveInfo("disk:0", 0, "Test drive", "SSD", "NVMe", 1000000, "NVMe");
        string path = CreateDbPath("precision.db");
        const ulong boundary = 1UL << 53;
        using (var store = new SqlitePersistenceStore(path))
        {
            foreach (ulong count in new[] { 7UL, boundary, boundary + 1 })
            {
                var parsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(BuildNvmeHealthLog(mediaErrorsLow: count))!;
                Assert.Equal(count > boundary, parsed.MediaErrorsIsApproximate);
                var drive = BuildDrive(info, ts, ToElevatedReading(0, parsed));
                var rows = TelemetryPersistenceExtractor.ExtractValidatedSamples(BuildBaseSnapshot(ts, drives: [drive]));
                var row = Assert.Single(rows, r => r.MetricType == "NvmeMediaErrors");
                Assert.Equal(count > boundary ? "errors (approximate)" : "errors (exact)", row.Unit);
                store.EnqueueTelemetryBatch(ts, rows);
                ts = ts.AddMinutes(1);
            }
            store.EnqueueTelemetryBatch(ts, [new(ts, "fixture", "Legacy", "Storage", "disk:0:nvme:mediaErrors",
                "NvmeMediaErrors", boundary, "errors", "Legacy NVMe")]);
            await store.FlushAsync();
        }

        using var reopened = new SqlitePersistenceStore(path);
        Assert.True(reopened.IsHealthy, reopened.LastError);
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Mode=ReadOnly");
        conn.Open();
        using var query = conn.CreateCommand();
        query.CommandText = "SELECT value, unit FROM telemetry_samples WHERE metric_type='NvmeMediaErrors' ORDER BY timestamp_ms";
        using var reader = query.ExecuteReader();
        var rowsRead = new List<(double, string)>();
        while (reader.Read()) rowsRead.Add((reader.GetDouble(0), reader.GetString(1)));
        Assert.Equal(new (double, string)[] { (7, "errors (exact)"), (boundary, "errors (exact)"),
            (boundary, "errors (approximate)"), (boundary, "errors") }, rowsRead);
    }

    [Fact]
    public void NvmeThermalPolicy_BitOnlyRecoveryCooldownAndIndependentSettings()
    {
        var now = DateTimeOffset.UtcNow;
        var info = new PhysicalDriveInfo("disk:0", 0, "Test drive", "SSD", "NVMe", 1000000, "NVMe");
        PhysicalDriveTelemetry Drive(byte flags, ushort kelvin) => BuildDrive(info, now, ToElevatedReading(0,
            AdvancedSensorProvider.ParseNvmeHealthInfoLog(BuildNvmeHealthLog(criticalWarning: flags, compositeKelvin: kelvin))!));
        var settings = NotificationSettings.Default with { SsdTempEnabled = true, SmartWarningsEnabled = false,
            SsdTempThresholdC = 60, CooldownSeconds = 300 };
        var service = new NotificationService(settings, clock: () => now);
        var clear = Drive(0, 0);
        var bit = Drive(2, 0);
        void Observe(PhysicalDriveTelemetry drive) => service.EvaluateTelemetry(BuildBaseSnapshot(now, drives: [drive]));
        Observe(clear);
        Observe(clear with { Temperature = clear.Temperature with { Availability = MetricAvailabilityState.Available, Value = double.NaN } });
        Assert.Empty(service.GetSnapshot().Items);
        Observe(bit);
        var alert = Assert.Single(service.GetSnapshot().Items);
        Assert.Equal(NotificationCategory.Thermal, alert.Category);
        Assert.Equal("notif.nvmeTemperature.controller", alert.MessageKey);
        Assert.False(alert.Parameters.ContainsKey("value"));
        Assert.DoesNotContain("°C", alert.Message);
        var diagnosis = RunSingleSyncDiagnostic(CreateDiagnosticsServiceWithSnapshot(BuildBaseSnapshot(now, drives: [bit])), DiagnosticCheckIds.StorageHealthSmart);
        Assert.Contains(diagnosis.Findings, f => f.Detail.Contains("over or under temperature"));
        now = now.AddSeconds(400);
        Observe(bit with { NvmeHealth = null });
        Observe(bit);
        Assert.Single(service.GetSnapshot().Items);
        Observe(clear);
        Observe(Drive(2, 340));
        Assert.Equal("notif.nvmeTemperature.measured", service.GetSnapshot().Items[0].MessageKey);
        Assert.True(service.GetSnapshot().Items[0].Parameters.ContainsKey("value"));
        Observe(clear);
        Observe(bit);
        Assert.Equal(2, service.GetSnapshot().Items.Count);

        var thermal = new NotificationService(settings, clock: () => now);
        void Numeric(ushort kelvin) => thermal.EvaluateTelemetry(BuildBaseSnapshot(now, drives: [Drive(0, kelvin)]));
        Numeric(340);
        now = now.AddSeconds(400);
        Numeric(331); // 58 C: within the hysteresis band.
        Numeric(340);
        Assert.Single(thermal.GetSnapshot().Items);
        Numeric(325);
        Numeric(340);
        Assert.Equal(2, thermal.GetSnapshot().Items.Count);

        var smartOnly = new NotificationService(settings with { SsdTempEnabled = false, SmartWarningsEnabled = true }, clock: () => now);
        smartOnly.EvaluateTelemetry(BuildBaseSnapshot(now, drives: [Drive(4, 340)]));
        Assert.Equal(NotificationCategory.Storage, Assert.Single(smartOnly.GetSnapshot().Items).Category);
    }

    [Fact]
    public void R3_NvmeMediaErrorsPrecisionDisclosure_ZeroOrdinaryExceedsDoublePrecisionAndNonzeroHigh64()
    {
        DateTimeOffset now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var driveInfo = new PhysicalDriveInfo("disk:0", 0, "NVMe Precision Test", "NVMe SSD", "NVMe", 1_000_000_000_000, "NVMe");

        // 1. Zero MediaErrors remains exact zero
        var zeroParsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(BuildNvmeHealthLog(mediaErrorsLow: 0, mediaErrorsHigh: 0))!;
        Assert.Equal(0.0, zeroParsed.MediaErrors);
        Assert.False(zeroParsed.MediaErrorsIsApproximate);

        // 2. Ordinary nonzero counter remains exact integer
        var smallParsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(BuildNvmeHealthLog(mediaErrorsLow: 7, mediaErrorsHigh: 0))!;
        Assert.Equal(7.0, smallParsed.MediaErrors);
        Assert.False(smallParsed.MediaErrorsIsApproximate);
        var smallDrive = BuildDrive(driveInfo, now, ToElevatedReading(0, smallParsed));
        Assert.False(smallDrive.NvmeHealth!.MediaErrorsIsApproximate);
        var smallAttr = Assert.Single(smallDrive.SmartAttributes, a => a.Id == "NVME_MEDIA_ERR");
        Assert.Null(smallAttr.Reason);

        // 3. Counter beyond IEEE-754 double exact integer bound (2^53 + 1 = 9_007_199_254_740_993)
        ulong beyondExact = NvmeHealthTelemetry.MaxExactDoubleInteger + 1UL;
        var approxParsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(BuildNvmeHealthLog(mediaErrorsLow: beyondExact, mediaErrorsHigh: 0))!;
        Assert.True(approxParsed.MediaErrors > 0);
        Assert.True(approxParsed.MediaErrorsIsApproximate);

        var approxDrive = BuildDrive(driveInfo, now, ToElevatedReading(0, approxParsed));
        Assert.True(approxDrive.NvmeHealth!.MediaErrorsIsApproximate);
        var approxAttr = Assert.Single(approxDrive.SmartAttributes, a => a.Id == "NVME_MEDIA_ERR");
        Assert.Contains("Approximate", approxAttr.Reason!, StringComparison.OrdinalIgnoreCase);

        var approxDiag = RunSingleSyncDiagnostic(CreateDiagnosticsServiceWithSnapshot(BuildBaseSnapshot(now, drives: [approxDrive])), DiagnosticCheckIds.StorageHealthSmart);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, approxDiag.Status);
        Assert.Contains(approxDiag.Findings, f => f.Detail.Contains("approximate", StringComparison.OrdinalIgnoreCase) && f.Detail.Contains("≈", StringComparison.Ordinal));

        var approxNotif = new NotificationService(NotificationSettings.Default, clock: () => now);
        approxNotif.EvaluateTelemetry(BuildBaseSnapshot(now, drives: [approxDrive]));
        var approxAlert = Assert.Single(approxNotif.GetSnapshot().Items, n => n.Category == NotificationCategory.Storage);
        Assert.Equal(NotificationSeverity.Critical, approxAlert.Severity);
        Assert.Contains("approximate", approxAlert.Parameters["status"], StringComparison.OrdinalIgnoreCase);

        // 4. Nonzero high 64-bit portion retains warning/critical semantics and approximate flag
        var high64Parsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(BuildNvmeHealthLog(mediaErrorsLow: 5, mediaErrorsHigh: 2))!;
        Assert.True(high64Parsed.MediaErrors > 1e19);
        Assert.True(high64Parsed.MediaErrorsIsApproximate);
        var high64Drive = BuildDrive(driveInfo, now, ToElevatedReading(0, high64Parsed));
        Assert.Equal("Warning", high64Drive.HealthSummary);
        Assert.True(high64Drive.NvmeHealth!.MediaErrorsIsApproximate);
        var high64Diag = RunSingleSyncDiagnostic(CreateDiagnosticsServiceWithSnapshot(BuildBaseSnapshot(now, drives: [high64Drive])), DiagnosticCheckIds.StorageHealthSmart);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, high64Diag.Status);
    }

    [Fact]
    public void R4_StorageTemperatureAdvisory_PreservesIndicativeWarningWithoutFalseFailure_AndKeepsNvmeCriticalDistinct()
    {
        DateTimeOffset now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var driveInfo = new PhysicalDriveInfo("disk:0", 0, "Samsung 990 PRO", "NVMe SSD", "NVMe", 1_000_000_000_000, "NVMe");

        // 1 & 2. Elevated temperature (68 °C >= 60 °C configured advisory threshold) with healthy NVMe SMART (no CriticalWarning):
        //        -> FindingsDetected with Warning severity (NOT Error/Critical) and explicit indicative advisory language!
        var hotHealthyParsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(
            BuildNvmeHealthLog(criticalWarning: 0, compositeKelvin: 341 /* ~67.9 °C */, availableSpare: 100, availableSpareThreshold: 10, percentageUsed: 5, mediaErrorsLow: 0))!;
        var hotHealthyDrive = BuildDrive(driveInfo, now, ToElevatedReading(0, hotHealthyParsed));
        Assert.Equal("Healthy", hotHealthyDrive.HealthSummary);

        var diagSvc = new DiagnosticsService(
            new StaticSnapshotMonitoringService(BuildBaseSnapshot(now, drives: [hotHealthyDrive])),
            new NoOpElevatedDiagnosticsClient(),
            reportsDirectory: _tempDir,
            storageTempAdvisoryThresholdProvider: () => 60);
        var advisoryRes = RunSingleSyncDiagnostic(diagSvc, DiagnosticCheckIds.StorageHealthSmart);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, advisoryRes.Status);
        var advisoryFinding = Assert.Single(advisoryRes.Findings);
        Assert.Equal("Warning", advisoryFinding.Severity);
        Assert.Contains("indicative", advisoryFinding.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not a verified device-specific failure limit", advisoryFinding.Detail, StringComparison.OrdinalIgnoreCase);

        // 3. Verified NVMe thermal critical warning (CriticalWarning bit 1 = 0x02) -> Error/Critical severity preserved!
        var nvmeTempCritParsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(
            BuildNvmeHealthLog(criticalWarning: 0x02, compositeKelvin: 353 /* ~79.9 °C */, availableSpare: 100, availableSpareThreshold: 10, percentageUsed: 5, mediaErrorsLow: 0))!;
        var nvmeTempCritDrive = BuildDrive(driveInfo, now, ToElevatedReading(0, nvmeTempCritParsed));
        var critDiagSvc = new DiagnosticsService(
            new StaticSnapshotMonitoringService(BuildBaseSnapshot(now, drives: [nvmeTempCritDrive])),
            new NoOpElevatedDiagnosticsClient(),
            reportsDirectory: _tempDir,
            storageTempAdvisoryThresholdProvider: () => 60);
        var critRes = RunSingleSyncDiagnostic(critDiagSvc, DiagnosticCheckIds.StorageHealthSmart);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, critRes.Status);
        var critFinding = Assert.Single(critRes.Findings);
        Assert.Equal("Error", critFinding.Severity);
        Assert.Contains("NVMe Critical Warning = 0x02", critFinding.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("indicative threshold", critFinding.Detail, StringComparison.OrdinalIgnoreCase);

        // 4. Missing temperature data remains unavailable with no temperature advisory
        var noTempParsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(
            BuildNvmeHealthLog(criticalWarning: 0, compositeKelvin: 0, availableSpare: 100, availableSpareThreshold: 10, percentageUsed: 5, mediaErrorsLow: 0))!;
        var noTempDrive = BuildDrive(driveInfo, now, ToElevatedReading(0, noTempParsed));
        Assert.NotEqual(MetricAvailabilityState.Available, noTempDrive.Temperature.Availability);
        var noTempDiag = RunSingleSyncDiagnostic(
            new DiagnosticsService(new StaticSnapshotMonitoringService(BuildBaseSnapshot(now, drives: [noTempDrive])), new NoOpElevatedDiagnosticsClient(), reportsDirectory: _tempDir, storageTempAdvisoryThresholdProvider: () => 60),
            DiagnosticCheckIds.StorageHealthSmart);
        Assert.Equal(DiagnosticCheckStatus.Passed, noTempDiag.Status);
        Assert.DoesNotContain(noTempDiag.Findings, f => f.Detail.Contains("Temperature advisory", StringComparison.OrdinalIgnoreCase));

        // 5. Existing thermal notification behavior remains functional (Warning for generic threshold, Critical for NVMe 0x02)
        var notif = new NotificationService(NotificationSettings.Default with { SsdTempThresholdC = 60 }, clock: () => now);
        notif.EvaluateTelemetry(BuildBaseSnapshot(now, drives: [hotHealthyDrive]));
        var ssdWarn = Assert.Single(notif.GetSnapshot().Items, n => n.Category == NotificationCategory.Thermal);
        Assert.Equal(NotificationSeverity.Warning, ssdWarn.Severity);
    }

    // =========================================================================
    // Task 011D-R2 — GPU Identity Continuity & Canonical History Keys (R1)
    // =========================================================================

    [Fact]
    public async Task R1_011DR2_MidSessionIdentityEnrichmentAndModeToggle_PreservesContinuousSessionHistoryAndCanonicalKeys()
    {
        // Reopening the store enforces retention against the actual UTC clock.
        DateTimeOffset t1 = DateTimeOffset.UtcNow.AddMinutes(-10);
        DateTimeOffset t2 = t1.AddSeconds(30);
        DateTimeOffset t3 = t1.AddSeconds(60);
        DateTimeOffset t4 = t1.AddSeconds(90);

        const string luid = "luid_0x00000000_0x0001a2b3";
        string sessionId = GpuIdentityKey.BuildSessionHardwareId(luid, 0);
        Assert.StartsWith("gpu:session:luid:", sessionId, StringComparison.Ordinal);

        // Synthetic inventory fixture: GPU starts in Standard Mode with ONLY a session-local LUID identity
        // (no WMI PnP or PCI bus match at startup), but has unique PCI vendor/device ID.
        var sessionOnlyInv = new GpuDeviceInfo(
            DeviceId: sessionId,
            Name: "NVIDIA GeForce RTX 4090",
            Vendor: "NVIDIA",
            AdapterKind: GpuAdapterKind.Dedicated,
            Luid: luid,
            DedicatedVramBytes: 24L << 30,
            SharedSystemMemoryBytes: 16L << 30,
            DriverVersion: "560.94",
            DriverDate: "2026-01-01",
            PassiveMonitoringOnly: true,
            PnpDeviceId: null,
            PciBusId: null,
            PciVendorId: 0x10DE,
            PciDeviceId: 0x2684,
            PciSubsystemId: null,
            HasVerifiedIdentity: false,
            PersistentHardwareId: null);

        var monitor = new GpuMonitor();
        var tracker = new TelemetryHistoryTracker();
        var emptyMem = new Dictionary<string, (double? DedicatedMB, double? SharedMB)>(StringComparer.OrdinalIgnoreCase);

        // Tick 1 (Standard Mode): passive PDH utilization 22%, no elevated provider -> session-local only
        var gpusT1 = monitor.SampleCore([sessionOnlyInv], t1, advanced: null, emptyMem, new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { [luid] = 22.0 });
        var gpuT1 = Assert.Single(gpusT1);
        Assert.Equal(sessionId, gpuT1.DeviceId);
        Assert.False(gpuT1.HasVerifiedPersistentIdentity);
        Assert.Null(gpuT1.PersistentHardwareId);
        tracker.RecordSample(t1, null, null, null, null, null, gpus: gpusT1);

        // Unverified session-local tick MUST NOT produce cross-session persisted GPU rows
        var extractedT1 = TelemetryPersistenceExtractor.ExtractValidatedSamples(BuildSnapshotWithInventory(t1, [sessionOnlyInv], gpusT1));
        Assert.DoesNotContain(extractedT1, s => s.SensorId.StartsWith("gpu:adapter:", StringComparison.OrdinalIgnoreCase));

        // Tick 2 (Advanced Monitoring enabled): elevated NVML supplies verified PCI Bus ID + Adapter UUID!
        var advT2 = new AdvancedSensorSnapshotPayload(
            CapturedAtUtc: t2,
            IsPawnIoAvailable: false,
            CpuTemperatureC: null, CpuTemperatureSource: null, CpuPackagePowerW: null, CpuPowerSource: null, CpuThermalThrottling: null,
            Gpus:
            [
                new ElevatedGpuSensorReading(
                    Name: "NVIDIA GeForce RTX 4090",
                    Vendor: "NVIDIA",
                    IsDedicated: true,
                    WasSkippedAsAsleep: false,
                    TemperatureC: 68.0,
                    HotspotTemperatureC: 76.0,
                    UtilizationPercent: 65.0,
                    CoreClockMHz: 2520,
                    MemoryClockMHz: 10500,
                    PowerW: 310.0,
                    FanSpeedRpm: 1500,
                    DataSource: "Official NVIDIA NVML",
                    PnpDeviceId: null,
                    PciBusId: "0000:01:00.0",
                    AdapterUuid: "GPU-11112222-3333-4444-5555-666677778888",
                    PciVendorId: 0x10DE,
                    PciDeviceId: 0x2684)
            ],
            StorageSmart: [],
            Fans: [],
            DiagnosticsNotes: []);

        var gpusT2 = monitor.SampleCore([sessionOnlyInv], t2, advT2, emptyMem, new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { [luid] = 65.0 });
        var gpuT2 = Assert.Single(gpusT2);

        // R1 critical check: DeviceId MUST remain the stable sessionId (NO mid-session promotion/fragmentation!),
        // while PersistentHardwareId carries the single canonical persistent key!
        string expectedCanonicalPersistentId = GpuMonitor.BuildStableDeviceId(null, "0000:01:00.0", 0x10DE, 0x2684, luid, 0, "GPU-11112222-3333-4444-5555-666677778888");
        Assert.Equal("gpu:pci:0000_01_00_0:10de_2684", expectedCanonicalPersistentId);
        Assert.Equal(sessionId, gpuT2.DeviceId);
        Assert.Equal(sessionId, gpuT2.Temperature.DeviceId);
        Assert.True(gpuT2.HasVerifiedPersistentIdentity);
        Assert.Equal(expectedCanonicalPersistentId, gpuT2.PersistentHardwareId);
        tracker.RecordSample(t2, null, null, null, null, null, gpus: gpusT2);

        // Tick 3 (Advanced Monitoring DISABLED): returns to passive PDH 35%, NO elevated provider
        var gpusT3 = monitor.SampleCore([sessionOnlyInv], t3, advanced: null, emptyMem, new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { [luid] = 35.0 });
        var gpuT3 = Assert.Single(gpusT3);
        Assert.Equal(sessionId, gpuT3.DeviceId);
        Assert.True(gpuT3.HasVerifiedPersistentIdentity);
        Assert.Equal(expectedCanonicalPersistentId, gpuT3.PersistentHardwareId);
        tracker.RecordSample(t3, null, null, null, null, null, gpus: gpusT3);

        // Tick 4 (Advanced Monitoring RE-ENABLED): elevated NVML returns 74 °C / 80% utilization
        var advT4 = advT2 with
        {
            CapturedAtUtc = t4,
            Gpus = [advT2.Gpus[0] with { TemperatureC = 74.0, UtilizationPercent = 80.0 }]
        };
        var gpusT4 = monitor.SampleCore([sessionOnlyInv], t4, advT4, emptyMem, new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { [luid] = 80.0 });
        var gpuT4 = Assert.Single(gpusT4);
        Assert.Equal(sessionId, gpuT4.DeviceId);
        Assert.Equal(expectedCanonicalPersistentId, gpuT4.PersistentHardwareId);
        tracker.RecordSample(t4, null, null, null, null, null, gpus: gpusT4);

        // Verify continuous unfragmented in-session history across ALL 4 ticks (Standard -> Advanced -> Standard -> Advanced)!
        var sessionResp = tracker.QueryRange("15m", t4);
        Assert.Single(sessionResp.GpuNamesByDeviceId!);
        Assert.True(sessionResp.GpuNamesByDeviceId!.ContainsKey(sessionId));
        Assert.False(sessionResp.GpuNamesByDeviceId.ContainsKey(expectedCanonicalPersistentId));

        var sessionUtilStats = sessionResp.Stats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(sessionId, "utilization")];
        Assert.Equal(4, sessionUtilStats.ValidSampleCount);
        Assert.Equal(22.0, sessionUtilStats.Min);
        Assert.Equal(80.0, sessionUtilStats.Max);
        Assert.Equal(80.0, sessionUtilStats.Current);

        var sessionTempStats = sessionResp.Stats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(sessionId, "temperature")];
        Assert.Equal(2, sessionTempStats.ValidSampleCount);
        Assert.Equal(68.0, sessionTempStats.Min);
        Assert.Equal(74.0, sessionTempStats.Max);
        Assert.Equal(74.0, sessionTempStats.Current);

        // Verify canonical key consistency across GpuMonitor, TelemetryPersistenceExtractor, and SqlitePersistenceStore!
        Assert.True(TelemetryPersistenceExtractor.TryBuildVerifiedPersistentGpuHardwareId(gpuT2, sessionOnlyInv, out string extractedPersistentId));
        Assert.Equal(expectedCanonicalPersistentId, extractedPersistentId);

        // Even when inventory lacks PciVendorId/PciDeviceId (e.g., only elevated provider supplied them),
        // TelemetryPersistenceExtractor honors gpu.PersistentHardwareId rather than producing a mismatched key!
        var sparseInv = sessionOnlyInv with { PciVendorId = null, PciDeviceId = null };
        Assert.True(TelemetryPersistenceExtractor.TryBuildVerifiedPersistentGpuHardwareId(gpuT2, sparseInv, out string extractedFromSparseInv));
        Assert.Equal(expectedCanonicalPersistentId, extractedFromSparseInv);

        var extractedT2 = TelemetryPersistenceExtractor.ExtractValidatedSamples(BuildSnapshotWithInventory(t2, [sessionOnlyInv], gpusT2));
        var extractedT4 = TelemetryPersistenceExtractor.ExtractValidatedSamples(BuildSnapshotWithInventory(t4, [sessionOnlyInv], gpusT4));

        Assert.Contains(extractedT2, s => s.HardwareId == expectedCanonicalPersistentId && s.SensorId == TelemetryHistoryTracker.GetGpuAdapterSensorKey(expectedCanonicalPersistentId, "temperature") && s.Value == 68.0);
        Assert.Contains(extractedT4, s => s.HardwareId == expectedCanonicalPersistentId && s.SensorId == TelemetryHistoryTracker.GetGpuAdapterSensorKey(expectedCanonicalPersistentId, "temperature") && s.Value == 74.0);
        Assert.DoesNotContain(extractedT2, s => s.HardwareId.Contains("session", StringComparison.OrdinalIgnoreCase));

        // Cross-session SQLite restart: verified persistent history is retained under the exact canonical key!
        string dbPath = CreateDbPath("r1-011dr2-continuity.db");
        using (var store1 = new SqlitePersistenceStore(dbPath))
        {
            store1.EnqueueTelemetryBatch(t2, extractedT2);
            store1.EnqueueTelemetryBatch(t4, extractedT4);
            await store1.FlushAsync();
        }

        // A pre-013D series with the identical hardware key remains readable under unverified provenance.
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var seed = conn.CreateCommand();
            seed.CommandText = """
                INSERT INTO telemetry_samples(timestamp_utc,timestamp_ms,hardware_id,hardware_name,hardware_role,
                    sensor_id,metric_type,value,unit,data_source)
                SELECT timestamp_utc,timestamp_ms,hardware_id,hardware_name,hardware_role,
                    replace(sensor_id,'gpu:verified-adapter:', 'gpu:adapter:'),metric_type,99,unit,data_source
                FROM telemetry_samples WHERE sensor_id LIKE 'gpu:verified-adapter:%:temperature' LIMIT 1;
                """;
            Assert.Equal(1, seed.ExecuteNonQuery());
        }

        using (var store2 = new SqlitePersistenceStore(dbPath))
        {
            var persistedResp = store2.QueryPersistedHistory("24h", t4.AddMinutes(1));
            Assert.True(persistedResp.IsAvailable);
            Assert.True(persistedResp.GpuNamesByDeviceId!.ContainsKey(expectedCanonicalPersistentId));
            var persistedTemp = persistedResp.Stats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(expectedCanonicalPersistentId, "temperature")];
            Assert.Equal(2, persistedTemp.ValidSampleCount);
            Assert.Equal(68.0, persistedTemp.Min);
            Assert.Equal(74.0, persistedTemp.Max);
            var prior = TelemetryHistoryTracker.GetGpuAdapterSensorKey("unverified-history:" + expectedCanonicalPersistentId, "temperature");
            Assert.Equal(99, persistedResp.Stats[prior].Max);
        }
    }

    [Fact]
    public async Task R1_011DR2_IdenticalAdaptersRetainIndependentHistories_AndUnverifiedCannotInheritPersistedHistory()
    {
        // Reopening the store enforces retention against the actual UTC clock.
        DateTimeOffset t1 = DateTimeOffset.UtcNow.AddMinutes(-10);
        DateTimeOffset t2 = t1.AddSeconds(30);

        // Two physically identical GPUs with distinct verified persistent identities
        string slot1Id = GpuMonitor.BuildStableDeviceId(@"PCI\VEN_10DE&DEV_2684\SLOT_01", "0000:01:00.0", 0x10DE, 0x2684, "luid_1", 0);
        string slot2Id = GpuMonitor.BuildStableDeviceId(@"PCI\VEN_10DE&DEV_2684\SLOT_02", "0000:02:00.0", 0x10DE, 0x2684, "luid_2", 1);

        var inv1 = new GpuDeviceInfo(slot1Id, "NVIDIA GeForce RTX 4090", "NVIDIA", GpuAdapterKind.Dedicated, "luid_1", 24L << 30, 8L << 30, "560.94", "2026-01-01", true,
            PnpDeviceId: @"PCI\VEN_10DE&DEV_2684\SLOT_01", PciBusId: "0000:01:00.0", PciVendorId: 0x10DE, PciDeviceId: 0x2684, HasVerifiedIdentity: true, PersistentHardwareId: slot1Id);
        var inv2 = new GpuDeviceInfo(slot2Id, "NVIDIA GeForce RTX 4090", "NVIDIA", GpuAdapterKind.Dedicated, "luid_2", 24L << 30, 8L << 30, "560.94", "2026-01-01", true,
            PnpDeviceId: @"PCI\VEN_10DE&DEV_2684\SLOT_02", PciBusId: "0000:02:00.0", PciVendorId: 0x10DE, PciDeviceId: 0x2684, HasVerifiedIdentity: true, PersistentHardwareId: slot2Id);

        // Also two identical unverified adapters (no PnP / PCI bus ID) sharing the exact same PCI Vendor/Device ID
        string unverified1Id = GpuIdentityKey.BuildSessionHardwareId("luid_u1", 0);
        string unverified2Id = GpuIdentityKey.BuildSessionHardwareId("luid_u2", 1);
        var uInv1 = new GpuDeviceInfo(unverified1Id, "NVIDIA GeForce RTX 4090", "NVIDIA", GpuAdapterKind.Dedicated, "luid_u1", 24L << 30, 8L << 30, "560.94", "2026-01-01", true,
            PciVendorId: 0x10DE, PciDeviceId: 0x2684, HasVerifiedIdentity: false, PersistentHardwareId: null);
        var uInv2 = new GpuDeviceInfo(unverified2Id, "NVIDIA GeForce RTX 4090", "NVIDIA", GpuAdapterKind.Dedicated, "luid_u2", 24L << 30, 8L << 30, "560.94", "2026-01-01", true,
            PciVendorId: 0x10DE, PciDeviceId: 0x2684, HasVerifiedIdentity: false, PersistentHardwareId: null);

        var monitor = new GpuMonitor();
        var tracker = new TelemetryHistoryTracker();
        var emptyMem = new Dictionary<string, (double? DedicatedMB, double? SharedMB)>(StringComparer.OrdinalIgnoreCase);

        var advDualVerified = new AdvancedSensorSnapshotPayload(
            t1, false, null, null, null, null, null,
            Gpus:
            [
                new ElevatedGpuSensorReading("NVIDIA GeForce RTX 4090", "NVIDIA", true, false, 78.0, null, 92.0, null, null, null, null, "NVML",
                    PnpDeviceId: @"PCI\VEN_10DE&DEV_2684\SLOT_01", PciBusId: "0000:01:00.0", PciVendorId: 0x10DE, PciDeviceId: 0x2684),
                new ElevatedGpuSensorReading("NVIDIA GeForce RTX 4090", "NVIDIA", true, false, 44.0, null, 12.0, null, null, null, null, "NVML",
                    PnpDeviceId: @"PCI\VEN_10DE&DEV_2684\SLOT_02", PciBusId: "0000:02:00.0", PciVendorId: 0x10DE, PciDeviceId: 0x2684)
            ],
            [], [], []);

        var verifiedGpus = monitor.SampleCore([inv1, inv2], t1, advDualVerified, emptyMem, new Dictionary<string, double>());
        Assert.Equal(2, verifiedGpus.Count);
        Assert.Equal(slot1Id, verifiedGpus[0].DeviceId);
        Assert.Equal(slot1Id, verifiedGpus[0].PersistentHardwareId);
        Assert.Equal(78.0, verifiedGpus[0].Temperature.Value);
        Assert.Equal(slot2Id, verifiedGpus[1].DeviceId);
        Assert.Equal(slot2Id, verifiedGpus[1].PersistentHardwareId);
        Assert.Equal(44.0, verifiedGpus[1].Temperature.Value);

        tracker.RecordSample(t1, null, null, null, null, null, gpus: verifiedGpus);
        var statsVerified = tracker.GetSessionStatsSnapshot();
        Assert.Equal(78.0, statsVerified[TelemetryHistoryTracker.GetGpuAdapterSensorKey(slot1Id, "temperature")].Current);
        Assert.Equal(44.0, statsVerified[TelemetryHistoryTracker.GetGpuAdapterSensorKey(slot2Id, "temperature")].Current);

        // Unverified identical pair: elevated matching MUST withhold ambiguous attribution, keeping independent
        // passive session histories and NEVER assigning persistent IDs or inheriting SQLite history!
        var unverifiedMonitor = new GpuMonitor();
        var unverifiedGpus = unverifiedMonitor.SampleCore(
            [uInv1, uInv2],
            t2,
            advDualVerified with { CapturedAtUtc = t2 },
            emptyMem,
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["luid_u1"] = 61.0, ["luid_u2"] = 19.0 });

        Assert.All(unverifiedGpus, g =>
        {
            Assert.False(g.HasVerifiedPersistentIdentity);
            Assert.Null(g.PersistentHardwareId);
            Assert.NotEqual(MetricAvailabilityState.Available, g.Temperature.Availability);
        });
        Assert.Equal(61.0, unverifiedGpus[0].Utilization.Value);
        Assert.Equal(19.0, unverifiedGpus[1].Utilization.Value);

        var uTracker = new TelemetryHistoryTracker();
        uTracker.RecordSample(t2, null, null, null, null, null, gpus: unverifiedGpus);
        var uStats = uTracker.GetSessionStatsSnapshot();
        Assert.Equal(61.0, uStats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(unverified1Id, "utilization")].Current);
        Assert.Equal(19.0, uStats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(unverified2Id, "utilization")].Current);

        // Persist verified pair into SQLite; reopen and verify unverified session IDs cannot match previous-session rows!
        string dbPath = CreateDbPath("r1-011dr2-dual.db");
        var verifiedSamples = TelemetryPersistenceExtractor.ExtractValidatedSamples(BuildSnapshotWithInventory(t1, [inv1, inv2], verifiedGpus));
        using (var store = new SqlitePersistenceStore(dbPath))
        {
            store.EnqueueTelemetryBatch(t1, verifiedSamples);
            await store.FlushAsync();
        }

        using (var reopened = new SqlitePersistenceStore(dbPath))
        {
            var hist = reopened.QueryPersistedHistory("24h", t2.AddMinutes(1));
            Assert.Equal(78.0, hist.Stats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(slot1Id, "temperature")].Max);
            Assert.Equal(44.0, hist.Stats[TelemetryHistoryTracker.GetGpuAdapterSensorKey(slot2Id, "temperature")].Max);
            Assert.False(hist.Stats.ContainsKey(TelemetryHistoryTracker.GetGpuAdapterSensorKey(unverified1Id, "temperature")));
            Assert.False(hist.Stats.ContainsKey(TelemetryHistoryTracker.GetGpuAdapterSensorKey(unverified2Id, "temperature")));
        }
    }

    private static readonly BatteryMonitor.BatteryEnumerationSnapshot NoInterfaces = new(0, false, null, [], []);
    private static readonly NativeMethods.SystemPowerStatus Present = new() { BatteryFlag = 1, BatteryLifePercent = 65 };

    private static IEnumerable<BatteryMonitor.WmiBatteryRow> FixtureRows(string name, int count)
    {
        for (int i = 1; i <= count; i++)
        {
            string instance = $"fixture-pack-{i}";
            switch (name)
            {
                case "BatteryStaticData": yield return new(name, instance, (uint)i, 0, 50000); break;
                case "BatteryFullChargedCapacity": yield return new(name, instance, (uint)i, Capacity: 40000); break;
                case "BatteryStatus": yield return new(name, instance, (uint)i, Capacity: 20000); break;
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void BatteryReview_InterruptedWmiEnumerationRetainsPacksAndWithholdsSubset(int independentCount)
    {
        IEnumerable<BatteryMonitor.WmiBatteryRow> Read(string name, string properties)
        {
            foreach (var row in FixtureRows(name, 1)) yield return row;
            if (name == "BatteryStaticData") throw new UnauthorizedAccessException("Fixture interruption");
        }

        var monitor = new BatteryMonitor(() => (true, Present), () => NoInterfaces,
            () => BatteryMonitor.ReadWmiBatteries(Read), () => new(independentCount, null, null, null));
        var inventory = monitor.DiscoverInventory();
        Assert.Null(inventory.DesignCapacityMWh);
        var telemetry = monitor.Sample(inventory, DateTimeOffset.UtcNow, out inventory);
        Assert.True(telemetry.HasIncompleteBatteryCoverage);
        Assert.Equal(Math.Max(1, independentCount), telemetry.DetectedBatteryCount);
        Assert.Equal(20, Assert.Single(telemetry.Devices!).BatteryWear.Value);
        Assert.Null(telemetry.BatteryWear.Value);
        Assert.Null(telemetry.DesignCapacity.Value);
        Assert.Equal(65, telemetry.ChargePercent.Value);
    }

    private sealed class BatteryCycleProvider(BatteryMonitor monitor) : IHardwareTelemetryProvider
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        public BatteryInventory? InputInventory { get; private set; }

        public HardwareInventory DiscoverInventory(CancellationToken token) =>
            BuildBaseSnapshot(_start).Inventory with { Battery = monitor.DiscoverInventory() };

        public FullMonitoringCycleResult CollectSample(HardwareInventory inventory, long sampleSequence,
            int samplingIntervalMs, TelemetryHistoryTracker tracker, CancellationToken token)
        {
            InputInventory = inventory.Battery;
            var now = _start.AddSeconds(sampleSequence * 2);
            var battery = monitor.Sample(inventory.Battery, now, out var current);
            var snapshot = BuildBaseSnapshot(now) with { Inventory = inventory with { Battery = current }, Battery = battery };
            return new(snapshot, new(now, 0, 0, []));
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task BatteryReview_PresentPopulationAndDesignRecoverDuringSampling()
    {
        int count = 0, metadataReads = 0;
        var monitor = new BatteryMonitor(() => (true, Present), () => NoInterfaces,
            () => BatteryMonitor.ReadWmiBatteries((name, _) => FixtureRows(name, count)),
            () => { metadataReads++; return new(0, null, null, null); });
        var provider = new BatteryCycleProvider(monitor);
        await using var service = new Vergil.Core.Services.HardwareMonitoringService(provider);
        var snapshot = (await service.ExecuteSingleCycleAsync(default))!;
        Assert.True(snapshot.Inventory.Battery.HasBattery);
        Assert.Null(snapshot.Inventory.Battery.DesignCapacityMWh);
        foreach (int packs in new[] { 1, 2, 2, 1 })
        {
            count = packs;
            var previous = snapshot.Inventory.Battery;
            snapshot = (await service.ExecuteSingleCycleAsync(default))!;
            Assert.Same(previous, provider.InputInventory);
            Assert.Same(snapshot, service.GetLatestSnapshot());
            var inventory = snapshot.Inventory.Battery;
            var telemetry = snapshot.Battery;
            Assert.Equal(packs, inventory.BatteryCount);
            Assert.Equal(packs, telemetry.ObservedBatteryCount);
            Assert.Equal(50000d * packs, inventory.DesignCapacityMWh);
            Assert.Equal(inventory.DesignCapacityMWh, telemetry.DesignCapacity.Value);
            Assert.Equal(20, telemetry.BatteryWear.Value);
            Assert.False(telemetry.HasIncompleteBatteryCoverage);
        }
        Assert.Equal(1, metadataReads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BatteryReview_OptionalCyclesDoNotInvalidateCorroboratedCapacity(bool providerDenied)
    {
        IEnumerable<BatteryMonitor.WmiBatteryRow> Read(string name, string properties)
        {
            if (name == "BatteryCycleCount" && providerDenied) throw new UnauthorizedAccessException("Fixture denial");
            return FixtureRows(name, 2);
        }
        var result = BatteryMonitor.ReadWmiBatteries(Read);
        Assert.Equal(providerDenied, result.WmiPopulationUnverified);
        var monitor = new BatteryMonitor(() => (true, Present), () => NoInterfaces,
            () => result, () => new(2, null, null, null));
        var inventory = monitor.DiscoverInventory();
        var telemetry = monitor.Sample(inventory, DateTimeOffset.UtcNow, out inventory);
        Assert.False(telemetry.HasIncompleteBatteryCoverage);
        Assert.Equal(100000, inventory.DesignCapacityMWh);
        Assert.Equal(80000, telemetry.FullChargeCapacity.Value);
        Assert.Equal(20, telemetry.BatteryWear.Value);
        Assert.All(telemetry.Devices!, p => Assert.Null(p.ChargeCycles.Value));
    }

    [Fact]
    public void BatteryReview_MissingOptionalPropertyPreservesPackPopulation()
    {
        var enumeration = BatteryMonitor.ReadWmiBatteries((name, _) => name == "BatteryCycleCount"
            ? [new(name, "fixture-pack-1", 1, Cycles: null)] : FixtureRows(name, 2));
        Assert.False(enumeration.HasIncompleteCoverage);
        var telemetry = BatteryMonitor.BuildTelemetry(new BatteryInventory(true, "battery:0", null, null, null),
            true, Present, enumeration, DateTimeOffset.UtcNow);
        Assert.Equal(2, telemetry.ObservedBatteryCount);
        Assert.Equal(20, telemetry.BatteryWear.Value);
        Assert.All(telemetry.Devices!, pack => Assert.Null(pack.ChargeCycles.Value));
    }

    [Fact]
    public void BatteryReview_Win32OnlyDesignAndPresenceSurviveAdditionalQueryFailure()
    {
        int metadataReads = 0, packReads = 0;
        var monitor = new BatteryMonitor(() => (true, new() { BatteryFlag = 255, BatteryLifePercent = 65 }),
            () => { packReads++; return NoInterfaces; },
            () => BatteryMonitor.ReadWmiBatteries((_, _) => throw new UnauthorizedAccessException("Fixture denial")),
            () => { metadataReads++; return new(1, "Fixture battery", null, 50000); });
        var inventory = monitor.DiscoverInventory();
        var now = DateTimeOffset.UtcNow;
        foreach (int seconds in new[] { 2, 4, 31, 33 })
        {
            var telemetry = monitor.Sample(inventory, now.AddSeconds(seconds), out inventory);
            Assert.True(inventory.HasBattery);
            Assert.Equal(50000, telemetry.DesignCapacity.Value);
            Assert.Null(telemetry.BatteryWear.Value);
            Assert.Equal(65, telemetry.ChargePercent.Value);
        }
        Assert.Equal(2, packReads);
        Assert.Equal(2, metadataReads);
    }

    [Fact]
    public void BatteryReview_PreviousTwoPackCountSurvivesUncorroboratedProviderLoss()
    {
        bool fail = false;
        IEnumerable<BatteryMonitor.WmiBatteryRow> Read(string name, string properties)
        {
            if (fail && name == "BatteryStatus") throw new UnauthorizedAccessException("Fixture denial");
            return FixtureRows(name, fail ? 1 : 2);
        }
        var monitor = new BatteryMonitor(() => (true, Present), () => NoInterfaces,
            () => BatteryMonitor.ReadWmiBatteries(Read), () => new(0, null, null, null));
        var inventory = monitor.DiscoverInventory();
        Assert.Equal(2, inventory.BatteryCount);
        fail = true;
        var telemetry = monitor.Sample(inventory, DateTimeOffset.UtcNow.AddSeconds(35), out inventory);
        Assert.Equal(2, inventory.BatteryCount);
        Assert.Null(inventory.DesignCapacityMWh);
        Assert.True(telemetry.HasIncompleteBatteryCoverage);
        Assert.Equal(1, telemetry.ObservedBatteryCount);
        Assert.Null(telemetry.BatteryWear.Value);
        Assert.Equal(20, Assert.Single(telemetry.Devices!).BatteryWear.Value);
    }

    [Fact]
    public void BatteryReview_FailedWin32CensusCannotShrinkKnownPopulation()
    {
        BatteryMonitor.BatteryMetadata metadata = new(2, null, null, null);
        var monitor = new BatteryMonitor(() => (true, Present), () => NoInterfaces,
            () => BatteryMonitor.ReadWmiBatteries((name, _) => FixtureRows(name, 1)), () => metadata);
        var inventory = monitor.DiscoverInventory();
        var now = DateTimeOffset.UtcNow;
        metadata = new(0, null, null, null, EnumerationComplete: false);
        var incomplete = monitor.Sample(inventory, now.AddSeconds(31), out inventory);
        Assert.True(incomplete.HasIncompleteBatteryCoverage);
        Assert.Equal(2, inventory.BatteryCount);
        Assert.Null(inventory.DesignCapacityMWh);
        Assert.Null(incomplete.BatteryWear.Value);
        metadata = new(1, "Fixture battery", null, 50000);
        var complete = monitor.Sample(inventory, now.AddSeconds(62), out inventory);
        Assert.Equal(1, inventory.BatteryCount);
        Assert.Equal("Fixture battery", inventory.Name);
        Assert.Equal(20, complete.BatteryWear.Value);
    }

    [Theory]
    [InlineData(false, false, 12000, null)]
    [InlineData(false, false, -12000, null)]
    [InlineData(true, false, 12000, 12d)]
    [InlineData(true, false, -12000, -12d)]
    [InlineData(true, true, -12000, null)]
    [InlineData(true, false, int.MinValue, null)]
    public void BatteryReview_NativeRateNeedsAbsoluteUnitEvidence(bool infoOk, bool relative, int rate, double? watts)
    {
        var info = new NativeMethods.BatteryInformation { Capabilities = relative ? NativeMethods.BatteryCapacityRelative : 0,
            DesignedCapacity = 100, FullChargedCapacity = 80 };
        var status = new NativeMethods.BatteryStatus { Capacity = 40, Rate = rate,
            PowerState = rate < 0 ? NativeMethods.BatteryDischarging : NativeMethods.BatteryCharging };
        var reading = BatteryMonitor.ParseIoctlStructures("fixture", "Fixture pack", infoOk, info, true, status)!;
        Assert.Equal(watts, reading.PowerRateW);
        var inventory = new BatteryInventory(true, "battery:0", null, null, null);
        var telemetry = BatteryMonitor.BuildTelemetry(inventory, true, Present, [reading], DateTimeOffset.UtcNow);
        var pack = Assert.Single(telemetry.Devices!);
        Assert.Equal(watts, pack.PowerRate.Value);
        Assert.Equal(watts, telemetry.PowerRate.Value);
        Assert.Equal(rate < 0 ? "Discharging" : "Charging", pack.ChargeState);
        Assert.Equal(65, telemetry.ChargePercent.Value);
        if (relative) Assert.Equal(50, pack.ChargePercent.Value);
    }

    [Fact]
    public void D4_WmiStatusRetainsIndependentChargeEvidence()
    {
        Assert.Equal(NativeMethods.BatteryCharging, BatteryMonitor.WmiPackPowerState(true, null));
        Assert.Equal(NativeMethods.BatteryDischarging, BatteryMonitor.WmiPackPowerState(null, true));
        Assert.Equal(0u, BatteryMonitor.WmiPackPowerState(false, false));
        Assert.Null(BatteryMonitor.WmiPackPowerState(false, null));
    }

    [Theory]
    [InlineData(0, "Idle")]
    [InlineData(1, "Idle")]
    [InlineData(2, "Discharging")]
    [InlineData(4, "Charging")]
    [InlineData(6, "Unknown")]
    [InlineData(null, "Unknown")]
    public void D4_SystemChargingAndIndividualPackStates(int? flags, string expected)
    {
        var info = new NativeMethods.BatteryInformation { DesignedCapacity = 50000, FullChargedCapacity = 42000 };
        var first = BatteryMonitor.ParseIoctlStructures("pack-a", "Fixture A", true, info, true,
            new() { PowerState = NativeMethods.BatteryCharging })!;
        var second = BatteryMonitor.ParseIoctlStructures("pack-b", "Fixture B", true, info, flags.HasValue,
            new() { PowerState = (uint)(flags ?? 0) })!;
        var inventory = new BatteryInventory(true, "battery:0", null, null, null);
        var status = new NativeMethods.SystemPowerStatus { BatteryFlag = 8, ACLineStatus = 1 };
        var multi = BatteryMonitor.BuildTelemetry(inventory, true, status, [first, second], DateTimeOffset.UtcNow);
        Assert.Equal("Charging", multi.ChargeState);
        Assert.Equal("Charging", multi.Devices![0].ChargeState);
        Assert.Equal(expected, multi.Devices[1].ChargeState);
        var single = BatteryMonitor.BuildTelemetry(inventory, true, status, [second], DateTimeOffset.UtcNow);
        Assert.Equal(expected, Assert.Single(single.Devices!).ChargeState);
        Assert.Equal("Charging", single.ChargeState);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void D3_WmiBatteriesJoinOnlyMatchingPacks(bool reverse)
    {
        BatteryMonitor.WmiBatteryRow[] rows = [
            new("BatteryStaticData", "pack-a", 1, 0, 50000),
            new("BatteryStaticData", "pack-b", 2, NativeMethods.BatteryCapacityRelative, 100),
            new("BatteryFullChargedCapacity", "pack-b", 2, Capacity: 70),
            new("BatteryFullChargedCapacity", "pack-a", 1, Capacity: 45000),
            new("BatteryStatus", "pack-a", 1, Capacity: 22500, ChargeRate: 12000, DischargeRate: 0),
            new("BatteryStatus", "pack-b", 2, Capacity: 35, DischargeRate: 10)
        ];
        var inventory = new BatteryInventory(true, "battery:0", null, null, null);
        BatteryTelemetry Sample(IEnumerable<BatteryMonitor.WmiBatteryRow> fixture) =>
            BatteryMonitor.BuildTelemetry(inventory, true, new() { BatteryLifePercent = 62 },
                BatteryMonitor.JoinWmiBatteries(fixture.ToArray()), DateTimeOffset.UtcNow);
        var both = Sample(reverse ? rows.Reverse() : rows);
        var abs = both.Devices!.Single(d => d.CapacityUnit == "mWh");
        var rel = both.Devices!.Single(d => d.CapacityUnit == "relative");
        Assert.Equal(10, abs.BatteryWear.Value);
        Assert.Equal(12, abs.PowerRate.Value);
        Assert.Equal(30, rel.BatteryWear.Value);
        Assert.Equal(50, rel.ChargePercent.Value);
        Assert.Null(rel.PowerRate.Value);
        Assert.Null(both.BatteryWear.Value);
        Assert.Equal(62, both.ChargePercent.Value);
        Assert.Null(Sample([rows[0], rows[2]]).BatteryWear.Value);
        Assert.Null(Sample([rows[0], rows[3] with { Tag = 9 }]).BatteryWear.Value);
        Assert.Null(Sample([rows[0], rows[0], rows[3]]).BatteryWear.Value);
        Assert.Null(Sample([rows[0] with { Instance = null }, rows[3]]).BatteryWear.Value);
        Assert.Null(Sample([rows[0] with { Capacity = uint.MaxValue }, rows[3]]).BatteryWear.Value);
        var unknown = Sample([rows[0] with { Capabilities = null }, rows[3], rows[4],
            new("BatteryCycleCount", "pack-a", 1, Cycles: 81)]);
        Assert.Null(unknown.PowerRate.Value);
        Assert.Null(unknown.BatteryWear.Value);
        Assert.Equal(45000, unknown.FullChargeCapacity.Value);
        Assert.Equal("unknown", unknown.FullChargeCapacity.Unit);
        Assert.Equal(81, unknown.ChargeCycles.Value);
        var partial = Sample([rows[0], rows[3], rows[1] with { Capabilities = 0, Capacity = 30000 }]);
        Assert.Equal(80000, partial.DesignCapacity.Value);
        Assert.Null(partial.FullChargeCapacity.Value);
        Assert.Null(partial.BatteryWear.Value);
        Assert.Equal(62, unknown.ChargePercent.Value);
        Assert.Null(Sample([rows[0], rows[4] with { ChargeRate = 0x80000000 }]).PowerRate.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void D3_UnknownPresenceRetriesAndRecovers(bool initialPowerOk)
    {
        byte flag = 255;
        bool powerOk = initialPowerOk;
        int reads = 0;
        var empty = new BatteryMonitor.BatteryEnumerationSnapshot(0, false, null, [], []);
        var monitor = new BatteryMonitor(() => (powerOk, new() { BatteryFlag = flag, BatteryLifePercent = 72 }),
            () => { reads++; return empty; }, () => empty, () => new(0, null, null, null));
        var inventory = monitor.DiscoverInventory();
        var now = DateTimeOffset.UtcNow;
        Assert.True(inventory.PresenceUnknown);
        for (int tick = 0; tick < 10; tick++)
        {
            var pending = monitor.Sample(inventory, now.AddSeconds(tick * 2), out inventory);
            Assert.True(pending.PresenceUnknown);
            Assert.Equal(initialPowerOk ? 72d : (double?)null, pending.ChargePercent.Value);
            Assert.Equal(DiagnosticCheckStatus.Inconclusive, DiagnosticsService.EvaluateBatteryHealth(pending, inventory).Status);
        }
        Assert.Equal(1, reads);
        monitor.Sample(inventory, now.AddSeconds(31), out inventory);
        Assert.Equal(2, reads);
        powerOk = true;
        flag = 8;
        var present = monitor.Sample(inventory, now.AddSeconds(33), out inventory);
        Assert.True(present.HasBattery);
        Assert.True(inventory.HasBattery);
        Assert.False(present.PresenceUnknown);
        Assert.Equal(72, present.ChargePercent.Value);
        flag = 128;
        var absent = monitor.Sample(inventory, now.AddSeconds(35), out inventory);
        Assert.False(absent.HasBattery);
        Assert.False(absent.PresenceUnknown);
        Assert.Equal(DiagnosticCheckStatus.Unavailable, DiagnosticsService.EvaluateBatteryHealth(absent, inventory).Status);
        Assert.Equal(3, reads);
    }

    [Theory]
    [InlineData("NVMe", null, 0, DiagnosticCheckStatus.Inconclusive)]
    [InlineData("NVMe", 0, 0, DiagnosticCheckStatus.Inconclusive)]
    [InlineData("NVMe", 1, 0, DiagnosticCheckStatus.FindingsDetected)]
    [InlineData("NVMe", null, 3, DiagnosticCheckStatus.FindingsDetected)]
    [InlineData("SATA", 0, 0, DiagnosticCheckStatus.Passed)]
    public void D2_WindowsStatusAndControllerCoverage(string bus, int? status, double errors, DiagnosticCheckStatus expected)
    {
        var now = DateTimeOffset.UtcNow;
        string os = StorageMonitor.DecodeHealthStatus((ushort?)status);
        Assert.Equal(status switch { 0 => "Healthy", 1 => "Warning", _ => "Unavailable" }, os);
        var info = new PhysicalDriveInfo("disk:0", 0, "Fixture disk", "SSD", bus, null, bus);
        var drive = StorageMonitor.BuildPhysicalDriveTelemetry(info, 36, null, null, errors, null, os,
            false, null, null, null, now);
        Assert.Equal(36, drive.Temperature.Value);
        Assert.Equal(os, drive.WindowsHealthStatus);
        Assert.Null(drive.NvmeHealth);
        Assert.Equal(expected, RunSingleSyncDiagnostic(CreateDiagnosticsServiceWithSnapshot(
            BuildBaseSnapshot(now, drives: [drive])), DiagnosticCheckIds.StorageHealthSmart).Status);
    }

    [Fact]
    public void D2_InvalidControllerMeasurementPreservesIndependentWindowsEvidence()
    {
        var now = DateTimeOffset.UtcNow;
        var info = new PhysicalDriveInfo("disk:0", 0, "Fixture disk", "SSD", "NVMe", null, "NVMe");
        var elevated = new ElevatedStorageSmartReading(0, 999, null, null, null, null, "Fixture",
            HasNvmeHealthLog: true, NvmeCriticalWarning: 4, NvmePercentageUsed: 300);
        var drive = StorageMonitor.BuildPhysicalDriveTelemetry(info, 36, 10, null, null, null, "Healthy",
            false, elevated, null, null, now);
        Assert.Equal(36, drive.Temperature.Value);
        Assert.Equal(90, drive.Health.Value);
        Assert.Equal("Healthy", drive.WindowsHealthStatus);
        Assert.Equal("Unhealthy", drive.HealthSummary);
        Assert.True(drive.NvmeHealth!.IsPartialCoverage);
        Assert.DoesNotContain("NVMe", drive.Temperature.DataSource);
        Assert.DoesNotContain("NVMe", drive.Health.DataSource);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, RunSingleSyncDiagnostic(CreateDiagnosticsServiceWithSnapshot(
            BuildBaseSnapshot(now, drives: [drive])), DiagnosticCheckIds.StorageHealthSmart).Status);
    }

    [Fact]
    public void D2_TemperatureDescriptorUsesSdkLayoutAndReturnedLength()
    {
        byte[] descriptor = new byte[56];
        BitConverter.GetBytes(40).CopyTo(descriptor, 0);
        BitConverter.GetBytes(40).CopyTo(descriptor, 4);
        descriptor[12] = 1;
        descriptor[26] = 37;
        Assert.Equal(37, AdvancedSensorProvider.ParseStorageTemperature(52, descriptor.AsSpan(0, 40)));
        Assert.Null(AdvancedSensorProvider.ParseStorageTemperature(56, descriptor));
        Assert.Null(AdvancedSensorProvider.ParseStorageTemperature(52, descriptor.AsSpan(0, 12)));
        Assert.Null(AdvancedSensorProvider.ParseStorageTemperature(52, descriptor.AsSpan(0, 39)));
        descriptor[12] = 2;
        Assert.Null(AdvancedSensorProvider.ParseStorageTemperature(52, descriptor));
        descriptor[4] = 56;
        descriptor[40] = 1;
        descriptor[42] = 61;
        Assert.Equal(37, AdvancedSensorProvider.ParseStorageTemperature(52, descriptor));
        BitConverter.GetBytes(short.MinValue).CopyTo(descriptor, 26);
        Assert.Equal(61, AdvancedSensorProvider.ParseStorageTemperature(52, descriptor));
        descriptor[42] = 255;
        Assert.Null(AdvancedSensorProvider.ParseStorageTemperature(52, descriptor));
        descriptor[12] = 0;
        Assert.Null(AdvancedSensorProvider.ParseStorageTemperature(52, descriptor));
        descriptor[12] = 2;
        descriptor[0] = 8;
        Assert.Null(AdvancedSensorProvider.ParseStorageTemperature(52, descriptor));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task D1_CollidingInventoryCannotRegainIdentity(bool reverse)
    {
        var a = new GpuDeviceInfo("", "Fixture A", "NVIDIA", GpuAdapterKind.Dedicated, "luid_a", null,
            null, null, null, true, PnpDeviceId: "fixture-a", PciBusId: "0000:01:00.0");
        var b = a with { Name = "Fixture B", Luid = "luid_b", PnpDeviceId = "fixture_a", PciBusId = "0000:02:00.0" };
        var inventory = GpuMonitor.AssignInventoryIdentities(reverse ? [b, a] : [a, b]);
        Assert.All(inventory, gpu => Assert.True(gpu.IdentityConflict));
        var now = DateTimeOffset.UtcNow;
        var advanced = new AdvancedSensorSnapshotPayload(now, false, null, null, null, null, null,
            [new ElevatedGpuSensorReading(a.Name, a.Vendor, true, false, 70, null, null, null, null, null,
                null, "Fixture", PnpDeviceId: a.PnpDeviceId, PciBusId: a.PciBusId)], [], [], []);
        var sampled = new GpuMonitor().SampleCore(inventory, now, advanced,
            new Dictionary<string, (double?, double?)>(), new Dictionary<string, double> { ["luid_a"] = 20, ["luid_b"] = 80 });
        Assert.All(sampled, gpu =>
        {
            Assert.Null(gpu.PersistentHardwareId);
            Assert.Null(gpu.Temperature.Value);
            Assert.Equal(gpu.Name == a.Name ? 20d : 80d, gpu.Utilization.Value);
        });
        Assert.Equal(2, sampled.Select(g => g.DeviceId).Distinct().Count());
        var rows = TelemetryPersistenceExtractor.ExtractValidatedSamples(BuildSnapshotWithInventory(now, inventory, sampled));
        Assert.DoesNotContain(rows, row => row.SensorId.StartsWith("gpu:"));
        using var store = new SqlitePersistenceStore(CreateDbPath("collision.db"));
        store.EnqueueTelemetryBatch(now, rows);
        await store.FlushAsync();
        Assert.Empty(store.QueryPersistedHistory("24h", now).GpuNamesByDeviceId!);
    }

    // =========================================================================
    // Test helpers
    // =========================================================================

    private static TelemetrySnapshotEnvelope BuildSnapshotWithInventory(
        DateTimeOffset ts,
        IReadOnlyList<GpuDeviceInfo> gpuInventory,
        IReadOnlyList<GpuTelemetry> gpus)
    {
        var baseSnap = BuildBaseSnapshot(ts, gpus: gpus);
        return baseSnap with { Inventory = baseSnap.Inventory with { Gpus = gpuInventory } };
    }

    private static GpuTelemetry BuildGpuTelemetry(
        string deviceId,
        string name,
        GpuAdapterKind kind,
        double tempC,
        double utilPct,
        DateTimeOffset ts,
        string? pnpId = null,
        string? pciBusId = null,
        double? criticalTempC = null,
        string? criticalSource = null) =>
        new(
            DeviceId: deviceId,
            Name: name,
            AdapterKind: kind,
            PassiveMonitoringOnly: false,
            MonitoringLimitationNote: null,
            Utilization: new TelemetryMetric(deviceId, $"{deviceId}:utilization", "Utilization", utilPct, "%", ts, "NVML", MetricAvailabilityState.Available),
            Temperature: new TelemetryMetric(deviceId, $"{deviceId}:temperature", "Temperature", tempC, "°C", ts, "NVML", MetricAvailabilityState.Available),
            HotspotTemperature: TelemetryMetric.Unavailable(deviceId, $"{deviceId}:hotspot", "Temperature", "°C", ts, "NVML", MetricAvailabilityState.Unsupported),
            CoreFrequency: TelemetryMetric.Unavailable(deviceId, $"{deviceId}:clock", "Frequency", "MHz", ts, "NVML", MetricAvailabilityState.Unsupported),
            MemoryFrequency: TelemetryMetric.Unavailable(deviceId, $"{deviceId}:memclock", "Frequency", "MHz", ts, "NVML", MetricAvailabilityState.Unsupported),
            DedicatedVramUsed: TelemetryMetric.Unavailable(deviceId, $"{deviceId}:vram:used", "MemoryUsage", "GiB", ts, "PDH", MetricAvailabilityState.Unsupported),
            DedicatedVramTotal: TelemetryMetric.Unavailable(deviceId, $"{deviceId}:vram:total", "MemoryCapacity", "GiB", ts, "DXGI", MetricAvailabilityState.Unsupported),
            SharedMemoryUsed: TelemetryMetric.Unavailable(deviceId, $"{deviceId}:shared", "MemoryUsage", "GiB", ts, "PDH", MetricAvailabilityState.Unsupported),
            Power: TelemetryMetric.Unavailable(deviceId, $"{deviceId}:power", "Power", "W", ts, "NVML", MetricAvailabilityState.Unsupported),
            FanSpeed: TelemetryMetric.Unavailable(deviceId, $"{deviceId}:fan", "FanSpeed", "RPM", ts, "NVML", MetricAvailabilityState.Unsupported),
            PnpDeviceId: pnpId,
            PciBusId: pciBusId,
            CriticalTemperatureC: criticalTempC,
            CriticalTemperatureSource: criticalSource);

    private static TelemetrySnapshotEnvelope BuildBaseSnapshot(
        DateTimeOffset ts,
        double? cpuTempC = null,
        bool? cpuThrottling = null,
        IReadOnlyList<GpuTelemetry>? gpus = null,
        IReadOnlyList<PhysicalDriveTelemetry>? drives = null)
    {
        var gpuList = gpus ?? Array.Empty<GpuTelemetry>();
        var driveList = drives ?? Array.Empty<PhysicalDriveTelemetry>();
        var gpuInv = gpuList.Select(g => new GpuDeviceInfo(
            g.DeviceId, g.Name, "NVIDIA", g.AdapterKind, null, null, null, "560.94", null, false,
            PnpDeviceId: g.PnpDeviceId, PciBusId: g.PciBusId, HasVerifiedIdentity: g.PnpDeviceId is not null || g.PciBusId is not null)).ToList();
        var driveInv = driveList.Select(d => new PhysicalDriveInfo(d.DeviceId, d.DriveIndex, d.Model, d.MediaType, "NVMe", 1_000_000_000_000, "NVMe")).ToList();

        var inv = new HardwareInventory(
            ts,
            new OsInventory("Windows 11", "10.0.26100", "X64", ts.AddHours(-2)),
            new CpuInventory("cpu:0", "Test CPU", "AMD", "x64", 8, 16, 3600, null, null, null, null, true, []),
            new MemoryInventory("memory:0", 32L << 30, 32L << 30, 2, []),
            gpuInv,
            new StorageInventory(driveInv, []),
            new BatteryInventory(false, null, null, null, null),
            [],
            IsHybridGpuSystem: false,
            DiscoveryNotes: []);

        TelemetryMetric cpuTempMetric = cpuTempC.HasValue
            ? new TelemetryMetric("cpu:0", "cpu:temperature:primary", "Temperature", cpuTempC.Value, "°C", ts, "AMD ADL2", MetricAvailabilityState.Available)
            : TelemetryMetric.Unavailable("cpu:0", "cpu:temperature:primary", "Temperature", "°C", ts, "AMD ADL2", MetricAvailabilityState.Unsupported);

        return new TelemetrySnapshotEnvelope(
            CapturedAtUtc: ts,
            SampleSequence: 1,
            SamplingDurationMs: 5,
            SamplingIntervalMs: 2000,
            ServiceState: MonitoringServiceState.Running,
            SystemUptimeSeconds: 7200,
            SensorErrorCount: 0,
            Inventory: inv,
            Cpu: new CpuTelemetry(
                "cpu:0",
                new TelemetryMetric("cpu:0", "cpu:utilization:total", "Utilization", 25.0, "%", ts, "Win32", MetricAvailabilityState.Available),
                cpuTempMetric,
                cpuTempC.HasValue ? "AMD ADL2" : null,
                new TelemetryMetric("cpu:0", "cpu:frequency:average", "Frequency", 3600, "MHz", ts, "PowerAPI", MetricAvailabilityState.Available),
                TelemetryMetric.Unavailable("cpu:0", "cpu:power:package", "Power", "W", ts, "MSR", MetricAvailabilityState.Unsupported),
                TelemetryMetric.Unavailable("cpu:0", "cpu:thermal:throttling", "ThermalThrottling", "", ts, "MSR", MetricAvailabilityState.Unsupported),
                cpuThrottling,
                [], []),
            Memory: new MemoryTelemetry(
                "memory:0",
                new TelemetryMetric("memory:0", "memory:total", "MemoryCapacity", 32, "GiB", ts, "Win32", MetricAvailabilityState.Available),
                new TelemetryMetric("memory:0", "memory:used", "MemoryUsage", 10, "GiB", ts, "Win32", MetricAvailabilityState.Available),
                new TelemetryMetric("memory:0", "memory:available", "MemoryAvailable", 22, "GiB", ts, "Win32", MetricAvailabilityState.Available),
                new TelemetryMetric("memory:0", "memory:utilization", "Utilization", 31.25, "%", ts, "Win32", MetricAvailabilityState.Available)),
            Gpus: gpuList,
            Storage: new StorageTelemetry(driveList, []),
            Cooling: new CoolingTelemetry([], [], null),
            Battery: new BatteryTelemetry(false, "Connected", "NotPresent",
                TelemetryMetric.Unavailable("battery:0", "battery:charge", "BatteryCharge", "%", ts, "Win32", MetricAvailabilityState.Unsupported),
                TelemetryMetric.Unavailable("battery:0", "battery:design", "BatteryCapacity", "mWh", ts, "IOCTL", MetricAvailabilityState.Unsupported),
                TelemetryMetric.Unavailable("battery:0", "battery:full", "BatteryCapacity", "mWh", ts, "IOCTL", MetricAvailabilityState.Unsupported),
                TelemetryMetric.Unavailable("battery:0", "battery:wear", "BatteryWear", "%", ts, "IOCTL", MetricAvailabilityState.Unsupported),
                TelemetryMetric.Unavailable("battery:0", "battery:cycles", "BatteryCycles", "cycles", ts, "IOCTL", MetricAvailabilityState.Unsupported),
                TelemetryMetric.Unavailable("battery:0", "battery:rem", "BatteryRemainingTime", "s", ts, "Win32", MetricAvailabilityState.Unsupported),
                TelemetryMetric.Unavailable("battery:0", "battery:power", "Power", "W", ts, "IOCTL", MetricAvailabilityState.Unsupported)),
            Network: new NetworkTelemetry(null, []),
            TotalProcessCount: 100,
            InaccessibleProcessCount: 0,
            SessionStartedUtc: ts,
            HistorySampleCount: 1,
            SessionStats: new Dictionary<string, MetricSessionStats>(),
            LatestHistoryPoint: new HistorySamplePoint(ts, cpuTempC, 25.0, null, null, 31.25));
    }

    private static PhysicalDriveTelemetry BuildDrive(
        PhysicalDriveInfo driveInfo,
        DateTimeOffset ts,
        ElevatedStorageSmartReading? elev,
        double? readMiB = null,
        double? writeMiB = null) =>
        StorageMonitor.BuildPhysicalDriveTelemetry(
            driveInfo,
            null,
            null,
            null,
            null,
            null,
            null,
            false,
            elev,
            readMiB,
            writeMiB,
            ts);

    private DiagnosticsService CreateDiagnosticsServiceWithSnapshot(TelemetrySnapshotEnvelope snapshot)
    {
        var mon = new StaticSnapshotMonitoringService(snapshot);
        return new DiagnosticsService(mon, new NoOpElevatedDiagnosticsClient(), persistenceStore: null, activitySink: null, reportsDirectory: _tempDir);
    }

    private static DiagnosticCheckResult RunSingleSyncDiagnostic(DiagnosticsService svc, string checkId)
    {
        var start = svc.StartChecks(new DiagnosticRunStartRequest([checkId]));
        Assert.True(start.Started, start.Message);
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var snap = svc.GetStateSnapshot();
            if (!snap.Progress.IsRunning && snap.LatestByCheckId.TryGetValue(checkId, out var res))
            {
                return res;
            }
            Thread.Sleep(25);
        }
        throw new TimeoutException($"Diagnostic check '{checkId}' did not complete within 10s.");
    }

    private sealed class NoOpElevatedDiagnosticsClient : IElevatedDiagnosticsClient
    {
        public bool IsElevatedHelperConnected => false;
        public bool EnsureElevatedForDiagnostics(out string? failureReason) { failureReason = "Not needed for non-elevated test."; return false; }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error) { payload = null; error = "Not used"; return false; }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error) { payload = null; error = "Not used"; return false; }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error) { payload = null; error = "Not used"; return false; }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation) =>
            new(PrivilegedOperationStartOutcome.NotStarted, operation, "noop", DateTimeOffset.UtcNow, Error: "Not used");
    }

    private sealed class StaticSnapshotMonitoringService : IHardwareMonitoringService
    {
        private readonly TelemetrySnapshotEnvelope _snapshot;
        public StaticSnapshotMonitoringService(TelemetrySnapshotEnvelope snapshot) => _snapshot = snapshot;
        public event EventHandler<TelemetrySnapshotEnvelope>? SnapshotUpdated { add { } remove { } }
        public MonitoringServiceState State => MonitoringServiceState.Running;
        public int SamplingIntervalMs => 2000;
        public bool SetSamplingIntervalSeconds(int intervalSeconds) => true;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public TelemetrySnapshotEnvelope? GetLatestSnapshot() => _snapshot;
        public ProcessTelemetry? GetLatestProcesses() => null;
        public TelemetryHistoryResponse GetHistory(string range) => new(range, true, null, _snapshot.CapturedAtUtc, null, null, [], new Dictionary<string, MetricSessionStats>());
        public void ClearSessionHistory() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() { }
    }
}
