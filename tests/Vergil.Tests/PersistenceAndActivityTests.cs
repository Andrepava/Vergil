using System.Text.Json;
using Vergil.Core.Contracts;
using Vergil.Core.Persistence;
using Vergil.Core.Services;
using Vergil.Core.Telemetry;
using Vergil.Desktop.Services;
using Vergil.Infrastructure;
using Vergil.Infrastructure.Persistence;
using Xunit;

namespace Vergil.Tests;

public sealed class PersistenceAndActivityTests : IDisposable
{
    private readonly string _tempDir;

    public PersistenceAndActivityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"vergil-sqlite-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    private string CreateDbPath(string name = "vergil.db") => Path.Combine(_tempDir, name);

    [Fact]
    public async Task SqliteStore_InitializesWalSchema_AndPersistsAcrossRestart()
    {
        string dbPath = CreateDbPath("restart.db");
        DateTimeOffset t1 = DateTimeOffset.UtcNow.AddMinutes(-20);
        DateTimeOffset t2 = DateTimeOffset.UtcNow.AddMinutes(-2);

        // Session 1: write telemetry & activity events, then dispose (simulating app close)
        using (var store1 = new SqlitePersistenceStore(dbPath))
        {
            Assert.True(store1.IsHealthy, store1.LastError);
            StorageStatistics initStats = store1.GetStorageStatistics();
            Assert.Equal(SqlitePersistenceStore.CurrentSchemaVersion, initStats.SchemaVersion);
            Assert.Equal("WAL", initStats.JournalMode);

            store1.EnqueueTelemetryBatch(t1,
            [
                new PersistedTelemetrySample(t1, "gpu:dedicated:nvidia:rtx_3060", "NVIDIA GeForce RTX 3060 Laptop GPU", "DedicatedGpu", "gpu:dedicated:temperature", "Temperature", 58.5, "°C", "Official NVIDIA NVML"),
                new PersistedTelemetrySample(t1, "gpu:integrated:amd:radeon_graphics", "AMD Radeon(TM) Graphics", "IntegratedGpu", "gpu:integrated:temperature", "Temperature", 44.0, "°C", "Official AMD ADL2"),
                new PersistedTelemetrySample(t1, "memory:0", "System Memory", "Memory", "memory:utilization", "Utilization", 52.3, "%", "GlobalMemoryStatusEx")
            ]);

            store1.EnqueueTelemetryBatch(t2,
            [
                new PersistedTelemetrySample(t2, "gpu:dedicated:nvidia:rtx_3060", "NVIDIA GeForce RTX 3060 Laptop GPU", "DedicatedGpu", "gpu:dedicated:temperature", "Temperature", 64.0, "°C", "Official NVIDIA NVML"),
                new PersistedTelemetrySample(t2, "gpu:integrated:amd:radeon_graphics", "AMD Radeon(TM) Graphics", "IntegratedGpu", "gpu:integrated:temperature", "Temperature", 46.5, "°C", "Official AMD ADL2"),
                new PersistedTelemetrySample(t2, "memory:0", "System Memory", "Memory", "memory:utilization", "Utilization", 55.1, "%", "GlobalMemoryStatusEx")
            ]);

            store1.RecordEvent(new ActivityEventCreateRequest(
                ActivityCategory.System, ActivitySeverity.Info, "app:startup", "VERGIL started", "Session 1 startup.", ActivityResult.Success, TimestampUtc: t1));

            await store1.FlushAsync();
        }

        // Session 2: reopen same database file and confirm full persistence + GPU separation + gap marker!
        using (var store2 = new SqlitePersistenceStore(dbPath))
        {
            Assert.True(store2.IsHealthy, store2.LastError);

            TelemetryHistoryResponse hist24h = store2.QueryPersistedHistory("24h");
            Assert.True(hist24h.IsAvailable);
            Assert.True(hist24h.IsPersisted);
            Assert.Equal("NVIDIA GeForce RTX 3060 Laptop GPU", hist24h.DedicatedGpuName);
            Assert.Equal("AMD Radeon(TM) Graphics", hist24h.IntegratedGpuName);

            // Gap between t1 (-20m) and t2 (-2m) > 10m (2 * 5m bucket) must insert an explicit null gap marker!
            Assert.Contains(hist24h.Points, p => p.DedicatedGpuTemperature is null && p.IntegratedGpuTemperature is null && p.MemoryUtilization is null);

            MetricSessionStats dgpuStats = hist24h.Stats["gpu:dedicated:temperature"];
            Assert.Equal(2, dgpuStats.ValidSampleCount);
            Assert.Equal(58.5, dgpuStats.Min);
            Assert.Equal(64.0, dgpuStats.Max);
            Assert.Equal("NVIDIA GeForce RTX 3060 Laptop GPU", dgpuStats.HardwareName);

            MetricSessionStats igpuStats = hist24h.Stats["gpu:integrated:temperature"];
            Assert.Equal(2, igpuStats.ValidSampleCount);
            Assert.Equal(44.0, igpuStats.Min);
            Assert.Equal(46.5, igpuStats.Max);
            Assert.Equal("AMD Radeon(TM) Graphics", igpuStats.HardwareName);

            // Session hydration restores recent points cleanly across restarts
            IReadOnlyList<HistorySamplePoint> hydrated = store2.LoadRecentHistoryPoints(TimeSpan.FromHours(1));
            Assert.True(hydrated.Count >= 3); // t1 + gap marker + t2

            ActivityLogPageResult events = store2.QueryActivityEvents(new ActivityLogQuery(Range: "24h"));
            Assert.Equal(1, events.TotalCount);
            Assert.Equal("VERGIL started", events.Items[0].Title);
        }
    }

    [Fact]
    public void TelemetryPersistenceExtractor_RejectsInvalidStaleAndThermalZoneReadings_AndPreservesGpuAttribution()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var inv = new HardwareInventory(
            now,
            new OsInventory("Windows 11", "10.0", "X64", null),
            new CpuInventory("cpu:0", "AMD Ryzen 9 5900HX", "AMD", "x64", 8, 16, 3300, null, null, null, null, null, []),
            new MemoryInventory("memory:0", 16L * 1024 * 1024 * 1024, null, 2, []),
            [
                new GpuDeviceInfo("gpu:pnp:pci_ven_1002_dev_1638_igpu", "AMD Radeon(TM) Graphics", "AMD", GpuAdapterKind.Integrated, "0x1", null, null, "30.0", null, false, PnpDeviceId: @"PCI\VEN_1002&DEV_1638\IGPU", PciBusId: "0000:05:00.0", HasVerifiedIdentity: true),
                new GpuDeviceInfo("gpu:pnp:pci_ven_10de_dev_2520_dgpu", "NVIDIA GeForce RTX 3060 Laptop GPU", "NVIDIA", GpuAdapterKind.Dedicated, "0x2", 6L * 1024 * 1024 * 1024, null, "581.57", null, false, PnpDeviceId: @"PCI\VEN_10DE&DEV_2520\DGPU", PciBusId: "0000:01:00.0", HasVerifiedIdentity: true)
            ],
            new StorageInventory([new PhysicalDriveInfo("disk:0", 0, "SK hynix NVMe", "NVMe SSD", "NVMe", 1_000_000_000_000, "NVMe")], []),
            new BatteryInventory(true, "battery:0", "Primary Battery", "Li-Ion", 90000),
            [new NetworkAdapterInfo("net:0", "Wi-Fi", "Intel Wi-Fi 6", "Wireless", false, 866)],
            IsHybridGpuSystem: true,
            DiscoveryNotes: []);

        var snapshot = new TelemetrySnapshotEnvelope(
            CapturedAtUtc: now,
            SampleSequence: 1,
            SamplingDurationMs: 12,
            SamplingIntervalMs: 2000,
            ServiceState: MonitoringServiceState.Running,
            SystemUptimeSeconds: 1000,
            SensorErrorCount: 0,
            Inventory: inv,
            Cpu: new CpuTelemetry(
                "cpu:0",
                new TelemetryMetric("cpu:0", "cpu:utilization:total", "Utilization", 0.0, "%", now, "Kernel", MetricAvailabilityState.Available), // Valid 0%
                new TelemetryMetric("cpu:0", "cpu:temperature:primary", "Temperature", 45.0, "°C", now, "ACPI Thermal Zone (TZ0)", MetricAvailabilityState.Available), // MUST BE REJECTED (thermal zone)
                null,
                new TelemetryMetric("cpu:0", "cpu:frequency:average", "Frequency", 3400, "MHz", now.AddMinutes(-5), "PowerAPI", MetricAvailabilityState.Available), // MUST BE REJECTED (stale)
                new TelemetryMetric("cpu:0", "cpu:power:package", "Power", 0.0, "W", now, "MSR", MetricAvailabilityState.Available), // MUST BE REJECTED (0.0 W)
                TelemetryMetric.Unavailable("cpu:0", "cpu:thermal:throttling", "ThermalThrottling", "", now, "MSR", MetricAvailabilityState.Unsupported),
                null, [], []),
            Memory: new MemoryTelemetry(
                "memory:0",
                new TelemetryMetric("memory:0", "memory:total", "MemoryCapacity", 16, "GiB", now, "Win32", MetricAvailabilityState.Available),
                new TelemetryMetric("memory:0", "memory:used", "MemoryUsage", 8.2, "GiB", now, "Win32", MetricAvailabilityState.Available),
                new TelemetryMetric("memory:0", "memory:available", "MemoryAvailable", 7.8, "GiB", now, "Win32", MetricAvailabilityState.Available),
                new TelemetryMetric("memory:0", "memory:utilization", "Utilization", 51.2, "%", now, "Win32", MetricAvailabilityState.Available)),
            Gpus:
            [
                new GpuTelemetry("gpu:pnp:pci_ven_1002_dev_1638_igpu", "AMD Radeon(TM) Graphics", GpuAdapterKind.Integrated, false, null,
                    new TelemetryMetric("gpu:0", "gpu:0:utilization", "Utilization", 8.0, "%", now, "PDH", MetricAvailabilityState.Available),
                    TelemetryMetric.Unavailable("gpu:0", "gpu:0:temperature", "Temperature", "°C", now, "AMD ADL2", MetricAvailabilityState.Unsupported),
                    TelemetryMetric.Unavailable("gpu:0", "gpu:0:hotspot", "Temperature", "°C", now, "AMD ADL2", MetricAvailabilityState.Unsupported),
                    TelemetryMetric.Unavailable("gpu:0", "gpu:0:clock", "Frequency", "MHz", now, "AMD ADL2", MetricAvailabilityState.Unsupported),
                    TelemetryMetric.Unavailable("gpu:0", "gpu:0:memclock", "Frequency", "MHz", now, "AMD ADL2", MetricAvailabilityState.Unsupported),
                    TelemetryMetric.Unavailable("gpu:0", "gpu:0:vram:used", "MemoryUsage", "GiB", now, "PDH", MetricAvailabilityState.Unsupported),
                    TelemetryMetric.Unavailable("gpu:0", "gpu:0:vram:total", "MemoryCapacity", "GiB", now, "DXGI", MetricAvailabilityState.Unsupported),
                    TelemetryMetric.Unavailable("gpu:0", "gpu:0:shared", "MemoryUsage", "GiB", now, "PDH", MetricAvailabilityState.Unsupported),
                    TelemetryMetric.Unavailable("gpu:0", "gpu:0:power", "Power", "W", now, "AMD ADL2", MetricAvailabilityState.Unsupported),
                    TelemetryMetric.Unavailable("gpu:0", "gpu:0:fan", "FanSpeed", "RPM", now, "AMD ADL2", MetricAvailabilityState.Unsupported),
                    PnpDeviceId: @"PCI\VEN_1002&DEV_1638\IGPU", PciBusId: "0000:05:00.0", HasVerifiedPersistentIdentity: true),
                new GpuTelemetry("gpu:pnp:pci_ven_10de_dev_2520_dgpu", "NVIDIA GeForce RTX 3060 Laptop GPU", GpuAdapterKind.Dedicated, false, null,
                    new TelemetryMetric("gpu:1", "gpu:1:utilization", "Utilization", 22.0, "%", now, "NVML", MetricAvailabilityState.Available),
                    new TelemetryMetric("gpu:1", "gpu:1:temperature", "Temperature", 61.0, "°C", now, "Official NVIDIA NVML", MetricAvailabilityState.Available),
                    TelemetryMetric.Unavailable("gpu:1", "gpu:1:hotspot", "Temperature", "°C", now, "NVML", MetricAvailabilityState.Unsupported),
                    new TelemetryMetric("gpu:1", "gpu:1:clock", "Frequency", 1520, "MHz", now, "NVML", MetricAvailabilityState.Available),
                    TelemetryMetric.Unavailable("gpu:1", "gpu:1:memclock", "Frequency", "MHz", now, "NVML", MetricAvailabilityState.Unsupported),
                    TelemetryMetric.Unavailable("gpu:1", "gpu:1:vram:used", "MemoryUsage", "GiB", now, "PDH", MetricAvailabilityState.Unsupported),
                    TelemetryMetric.Unavailable("gpu:1", "gpu:1:vram:total", "MemoryCapacity", "GiB", now, "DXGI", MetricAvailabilityState.Unsupported),
                    TelemetryMetric.Unavailable("gpu:1", "gpu:1:shared", "MemoryUsage", "GiB", now, "PDH", MetricAvailabilityState.Unsupported),
                    new TelemetryMetric("gpu:1", "gpu:1:power", "Power", 38.4, "W", now, "NVML", MetricAvailabilityState.Available),
                    TelemetryMetric.Unavailable("gpu:1", "gpu:1:fan", "FanSpeed", "RPM", now, "NVML", MetricAvailabilityState.Unsupported),
                    PnpDeviceId: @"PCI\VEN_10DE&DEV_2520\DGPU", PciBusId: "0000:01:00.0", HasVerifiedPersistentIdentity: true)
            ],
            Storage: new StorageTelemetry(
            [
                new PhysicalDriveTelemetry("disk:0", 0, "SK hynix NVMe", "NVMe SSD",
                    new TelemetryMetric("disk:0", "disk:0:temperature", "Temperature", 41.0, "°C", now, "NVMe IOCTL", MetricAvailabilityState.Available),
                    new TelemetryMetric("disk:0", "disk:0:health:remainingLife", "Health", 97.0, "%", now, "NVMe IOCTL", MetricAvailabilityState.Available),
                    "Healthy", MetricAvailabilityState.Available, null,
                    TelemetryMetric.Unavailable("disk:0", "disk:0:hours", "OperatingHours", "h", now, "NVMe", MetricAvailabilityState.Unsupported),
                    new TelemetryMetric("disk:0", "disk:0:read", "TransferRate", 0.0, "MiB/s", now, "PDH", MetricAvailabilityState.Available),
                    new TelemetryMetric("disk:0", "disk:0:write", "TransferRate", 1.5, "MiB/s", now, "PDH", MetricAvailabilityState.Available),
                    TelemetryMetric.Unavailable("disk:0", "disk:0:totr", "Data", "GiB", now, "PDH", MetricAvailabilityState.Unsupported),
                    TelemetryMetric.Unavailable("disk:0", "disk:0:totw", "Data", "GiB", now, "PDH", MetricAvailabilityState.Unsupported),
                    [])
            ], []),
            Cooling: new CoolingTelemetry([], [], null),
            Battery: new BatteryTelemetry(true, "Connected", "Charging",
                new TelemetryMetric("battery:0", "battery:charge", "BatteryCharge", 84.0, "%", now, "Battery", MetricAvailabilityState.Available),
                TelemetryMetric.Unavailable("battery:0", "battery:design", "BatteryCapacity", "mWh", now, "Battery", MetricAvailabilityState.Unsupported),
                TelemetryMetric.Unavailable("battery:0", "battery:full", "BatteryCapacity", "mWh", now, "Battery", MetricAvailabilityState.Unsupported),
                TelemetryMetric.Unavailable("battery:0", "battery:wear", "BatteryWear", "%", now, "Battery", MetricAvailabilityState.Unsupported),
                TelemetryMetric.Unavailable("battery:0", "battery:cycles", "BatteryCycles", "cycles", now, "Battery", MetricAvailabilityState.Unsupported),
                TelemetryMetric.Unavailable("battery:0", "battery:rem", "BatteryRemainingTime", "s", now, "Battery", MetricAvailabilityState.Unsupported),
                new TelemetryMetric("battery:0", "battery:power", "Power", 14.2, "W", now, "Battery", MetricAvailabilityState.Available)),
            Network: new NetworkTelemetry("net:0",
            [
                new NetworkInterfaceTelemetry("net:0", "Wi-Fi", "Intel Wi-Fi 6", "Wireless", false, true, "Up", true, 866,
                    new TelemetryMetric("net:0", "net:0:up", "TransferRate", 0.0, "KiB/s", now, "NIC", MetricAvailabilityState.Available),
                    new TelemetryMetric("net:0", "net:0:down", "TransferRate", 120.5, "KiB/s", now, "NIC", MetricAvailabilityState.Available),
                    TelemetryMetric.Unavailable("net:0", "net:0:sent", "Data", "MiB", now, "NIC", MetricAvailabilityState.Unsupported),
                    TelemetryMetric.Unavailable("net:0", "net:0:recv", "Data", "MiB", now, "NIC", MetricAvailabilityState.Unsupported))
            ]),
            TotalProcessCount: 120,
            InaccessibleProcessCount: 2,
            SessionStartedUtc: now,
            HistorySampleCount: 1,
            SessionStats: new Dictionary<string, MetricSessionStats>(),
            LatestHistoryPoint: new HistorySamplePoint(now, null, 0.0, 61.0, 22.0, 51.2, null, 8.0, 61.0, 22.0));

        IReadOnlyList<PersistedTelemetrySample> extracted = TelemetryPersistenceExtractor.ExtractValidatedSamples(snapshot);

        // Rejected: ACPI thermal zone as CPU temp, stale CPU frequency, 0.0 W CPU power, unavailable AMD iGPU temp.
        Assert.DoesNotContain(extracted, s => s.SensorId == "cpu:temperature:primary");
        Assert.DoesNotContain(extracted, s => s.SensorId == "cpu:frequency:average");
        Assert.DoesNotContain(extracted, s => s.SensorId == "cpu:power:package");
        Assert.DoesNotContain(extracted, s => s.HardwareRole == "IntegratedGpu" && s.MetricType == "Temperature");

        // Accepted: legitimate 0% CPU utilization, NVIDIA dedicated GPU temp explicitly attributed to per-adapter sensor ID (V-19)!
        Assert.Contains(extracted, s => s.SensorId == "cpu:utilization:total" && s.Value == 0.0);
        var nvTemp = Assert.Single(extracted, s => s.HardwareRole == "DedicatedGpu" && s.MetricType == "Temperature");
        Assert.StartsWith("gpu:adapter:", nvTemp.SensorId, StringComparison.Ordinal);
        Assert.EndsWith(":temperature", nvTemp.SensorId, StringComparison.Ordinal);
        Assert.Equal("DedicatedGpu", nvTemp.HardwareRole);
        Assert.Equal("NVIDIA GeForce RTX 3060 Laptop GPU", nvTemp.HardwareName);
        Assert.Equal(61.0, nvTemp.Value);

        // Accepted: Storage NVMe temp, Network download, Battery charge
        Assert.Contains(extracted, s => s.SensorId == "disk:0:temperature" && s.Value == 41.0);
        Assert.Contains(extracted, s => s.SensorId == "net:primary:downloadRate" && s.Value == 120.5);
        Assert.Contains(extracted, s => s.SensorId == "battery:charge" && s.Value == 84.0);
    }

    [Fact]
    public async Task SqliteStore_EnforcesRetentionPeriods_7dTelemetry_And_90dActivity()
    {
        string dbPath = CreateDbPath("retention.db");
        DateTimeOffset now = DateTimeOffset.UtcNow;

        using var store = new SqlitePersistenceStore(dbPath, telemetryRetentionDays: 7, activityRetentionDays: 90);

        DateTimeOffset oldTel = now.AddDays(-8);
        DateTimeOffset freshTel = now.AddDays(-1);
        store.EnqueueTelemetryBatch(oldTel, [new PersistedTelemetrySample(oldTel, "memory:0", "Memory", "Memory", "memory:utilization", "Utilization", 40, "%", "Test")]);
        store.EnqueueTelemetryBatch(freshTel, [new PersistedTelemetrySample(freshTel, "memory:0", "Memory", "Memory", "memory:utilization", "Utilization", 55, "%", "Test")]);

        store.RecordEvent(new ActivityEventCreateRequest(ActivityCategory.System, ActivitySeverity.Info, "old", "Old event", "Expired >90d", ActivityResult.Info, TimestampUtc: now.AddDays(-95)));
        store.RecordEvent(new ActivityEventCreateRequest(ActivityCategory.System, ActivitySeverity.Info, "fresh", "Recent event", "Retained <90d", ActivityResult.Info, TimestampUtc: now.AddDays(-10)));
        await store.FlushAsync();

        int removed = store.EnforceRetention(now);
        Assert.True(removed >= 2);

        StorageStatistics stats = store.GetStorageStatistics();
        Assert.Equal(1, stats.TelemetrySampleCount);
        Assert.Equal(1, stats.ActivityEventCount);
    }

    [Fact]
    public async Task SqliteStore_FiltersAndPaginatesActivityEventsAccurately()
    {
        string dbPath = CreateDbPath("filter.db");
        DateTimeOffset now = DateTimeOffset.UtcNow;

        using var store = new SqlitePersistenceStore(dbPath);
        for (int i = 0; i < 12; i++)
        {
            store.RecordEvent(new ActivityEventCreateRequest(
                i % 2 == 0 ? ActivityCategory.Security : ActivityCategory.Monitoring,
                i % 3 == 0 ? ActivitySeverity.Warning : ActivitySeverity.Info,
                $"test:ev:{i}",
                $"Event #{i} {(i == 5 ? "100%_Match" : "Regular")}",
                $"Description for item {i}",
                ActivityResult.Success,
                TimestampUtc: now.AddMinutes(-i)));
        }
        await store.FlushAsync();

        // Filter by category + severity
        ActivityLogPageResult secWarn = store.QueryActivityEvents(new ActivityLogQuery(Category: "security", Severity: "warning", Range: "24h"));
        Assert.Equal(2, secWarn.TotalCount); // indices 0 and 6

        // Keyword with SQL LIKE wildcard characters (% and _) must be escaped literally
        ActivityLogPageResult kw = store.QueryActivityEvents(new ActivityLogQuery(Keyword: "100%_Match", Range: "24h"));
        Assert.Equal(1, kw.TotalCount);
        Assert.Contains("100%_Match", kw.Items[0].Title);

        // Pagination
        ActivityLogPageResult page1 = store.QueryActivityEvents(new ActivityLogQuery(Range: "24h", Page: 1, PageSize: 5));
        ActivityLogPageResult page3 = store.QueryActivityEvents(new ActivityLogQuery(Range: "24h", Page: 3, PageSize: 5));
        Assert.Equal(12, page1.TotalCount);
        Assert.Equal(3, page1.TotalPages);
        Assert.Equal(5, page1.Items.Count);
        Assert.Equal(2, page3.Items.Count);
    }

    [Fact]
    public void ActivityLogExporter_PreventsCsvFormulaInjection_AndEscapesHtml()
    {
        var maliciousEvents = new[]
        {
            new ActivityEventRecord(
                1,
                DateTimeOffset.UtcNow,
                ActivityCategory.Security,
                ActivitySeverity.Critical,
                "security:test",
                "=CMD|' /C calc'!A0",
                "<script>alert('xss')</script> +1+1",
                ActivityResult.Denied,
                "  @SUM(A1:A9) & <b>bold</b>")
        };

        string csv = ActivityLogExporter.FormatCsv(maliciousEvents);
        Assert.Contains("\"'=CMD|' /C calc'!A0\"", csv, StringComparison.Ordinal);
        Assert.Contains("\"'  @SUM(A1:A9) & <b>bold</b>\"", csv, StringComparison.Ordinal);

        string html = ActivityLogExporter.FormatHtml(maliciousEvents, DateTimeOffset.UtcNow);
        Assert.DoesNotContain("<script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;alert(&#39;xss&#39;)&lt;/script&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);

        string txt = ActivityLogExporter.FormatTxt(maliciousEvents, DateTimeOffset.UtcNow);
        Assert.Contains("VERGIL Activity Log Export", txt, StringComparison.Ordinal);
        Assert.Contains("security:test", txt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DatabaseFailure_DoesNotInterruptLiveMonitoring_AndBridgeValidatesConfirmations()
    {
        // 1. Create a file where a directory is expected so SQLite initialization fails gracefully without throwing!
        string blockingFile = Path.Combine(_tempDir, "not-a-directory");
        File.WriteAllText(blockingFile, "block");
        string impossibleDbPath = Path.Combine(blockingFile, "vergil.db");

        using var brokenStore = new SqlitePersistenceStore(impossibleDbPath);
        Assert.False(brokenStore.IsHealthy);
        Assert.False(string.IsNullOrWhiteSpace(brokenStore.LastError));

        // Live monitoring service must continue sampling cleanly despite a broken SQLite store.
        using var provider = new StubTelemetryProvider();
        using var monitoring = new HardwareMonitoringService(provider, 500, 100, brokenStore, TimeSpan.Zero);
        TelemetrySnapshotEnvelope? snap = await monitoring.ExecuteSingleCycleAsync(CancellationToken.None);
        Assert.NotNull(snap);
        Assert.Equal(MonitoringServiceState.Running, snap!.ServiceState);

        // 2. HostBridge validation for activity query, export format allowlist, and confirmed-only clearData
        string goodDbPath = CreateDbPath("bridge.db");
        using var goodStore = new SqlitePersistenceStore(goodDbPath);
        goodStore.RecordEvent(new ActivityEventCreateRequest(ActivityCategory.System, ActivitySeverity.Info, "app:startup", "Started", "OK", ActivityResult.Success));
        await goodStore.FlushAsync();

        string exportTarget = Path.Combine(_tempDir, "exported.csv");
        var security = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            monitoring,
            persistenceStore: goodStore,
            selectExportDestination: (_, _) => exportTarget);

        // Unconfirmed clear MUST be rejected
        using (var unconfirmed = JsonDocument.Parse(security.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"storage:clearData\",\"target\":\"activity\",\"confirmed\":false,\"requestId\":\"c1\"}")))
        {
            Assert.False(unconfirmed.RootElement.GetProperty("ok").GetBoolean());
        }

        // Unsupported export format MUST be rejected
        using (var badFmt = JsonDocument.Parse(security.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"activity:export\",\"format\":\"exe\",\"requestId\":\"e1\"}")))
        {
            Assert.False(badFmt.RootElement.GetProperty("ok").GetBoolean());
        }

        // Valid CSV export writes to explicitly selected destination
        using (var goodExp = JsonDocument.Parse(security.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"activity:export\",\"format\":\"csv\",\"range\":\"24h\",\"requestId\":\"e2\"}")))
        {
            Assert.True(goodExp.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(File.Exists(exportTarget));
        }

        // Confirmed clear succeeds and leaves fresh audit record
        using (var confirmed = JsonDocument.Parse(security.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"storage:clearData\",\"target\":\"activity\",\"confirmed\":true,\"requestId\":\"c2\"}")))
        {
            Assert.True(confirmed.RootElement.GetProperty("ok").GetBoolean());
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ClearHonorsQueueAndSessionBoundary(bool failClear, bool callerLeavesEarly)
    {
        using var writerEntered = new ManualResetEventSlim();
        using var releaseWriter = new ManualResetEventSlim();
        using var clearEntered = new ManualResetEventSlim();
        using var releaseClear = new ManualResetEventSlim();
        bool holdWriter = false;
        using var store = new SqlitePersistenceStore(CreateDbPath(), 7, 90, 8, 8, 8, beforeOperationHook: op =>
        {
            if (op == "write:activity" && holdWriter)
            {
                writerEntered.Set();
                if (!releaseWriter.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            if (op == "clear:telemetry")
            {
                clearEntered.Set();
                if (!releaseClear.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                if (failClear) throw new IOException("Injected telemetry DELETE failure");
            }
        });
        DateTimeOffset tick = DateTimeOffset.UtcNow.AddMinutes(-1);
        using var provider = new StubTelemetryProvider(() => tick = tick.AddSeconds(2));
        using var monitor = new HardwareMonitoringService(provider, persistenceStore: store, persistenceInterval: TimeSpan.Zero);
        async Task<long> Sample() => (await monitor.ExecuteSingleCycleAsync(default))!.CapturedAtUtc.ToUnixTimeMilliseconds();

        long persisted = await Sample();
        await store.FlushAsync();
        holdWriter = true;
        store.RecordEvent(new ActivityEventCreateRequest(ActivityCategory.System, ActivitySeverity.Info,
            "test:hold", "Gate", "", ActivityResult.Info));
        Assert.True(writerEntered.Wait(TimeSpan.FromSeconds(5)));
        long queued = await Sample();
        using var deadline = new CancellationTokenSource();
        var host = new WebViewHostSecurity(new FoundationMetadataProvider(), monitor, persistenceStore: store);
        var request = host.ValidateAndParseWebMessage(WebViewHostSecurity.EntryPointUrl,
            """{"action":"storage:clearData","target":"telemetry","confirmed":true}""");
        Task<string> clear = Task.Run(() => host.ExecuteValidatedRequest(request, deadline.Token));
        Assert.True(SpinWait.SpinUntil(() => store.GetControlQueueDiagnosticsForTesting().PendingBoundedControlCount > 0,
            TimeSpan.FromSeconds(5)));
        releaseWriter.Set();
        Assert.True(clearEntered.Wait(TimeSpan.FromSeconds(5)));
        if (callerLeavesEarly)
        {
            deadline.Cancel();
            using var initial = JsonDocument.Parse(await clear);
            Assert.False(initial.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("OutcomeIndeterminate", initial.RootElement.GetProperty("payload").GetProperty("state").GetString());
        }
        Assert.Equal(2, monitor.GetHistory("5m").Points.Count);
        long after = await Sample();
        releaseClear.Set();
        if (!callerLeavesEarly)
        {
            using var result = JsonDocument.Parse(await clear);
            Assert.Equal(!failClear, result.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(failClear ? "Failed" : "Committed", result.RootElement.GetProperty("payload").GetProperty("state").GetString());
        }
        PersistenceFlushResult flush = await store.TryFlushAsync();
        Assert.Equal(!failClear, flush.Succeeded);
        Assert.Equal(failClear ? 1 : 0, flush.FailedWriteCount);
        Assert.Equal(0, store.DroppedTelemetryBatchCount);
        long[] expected = failClear ? [persisted, queued, after] : [after];
        Assert.Equal(expected, monitor.GetHistory("5m").Points.Select(p => p.Timestamp.ToUnixTimeMilliseconds()));
        Assert.Equal(expected, store.LoadRecentHistoryPoints(TimeSpan.FromHours(1)).Select(p => p.Timestamp.ToUnixTimeMilliseconds()));
    }

    private sealed class StubTelemetryProvider(Func<DateTimeOffset>? clock = null) : IHardwareTelemetryProvider
    {
        public HardwareInventory DiscoverInventory(CancellationToken cancellationToken) =>
            new(DateTimeOffset.UtcNow, new OsInventory("Windows", "11", "X64", null),
                new CpuInventory("cpu:0", "Stub CPU", "AMD", "x64", 4, 8, 3000, null, null, null, null, null, []),
                new MemoryInventory("memory:0", 16L * 1024 * 1024 * 1024, null, 2, []),
                [], new StorageInventory([], []), new BatteryInventory(false, null, null, null, null),
                [], false, []);

        public FullMonitoringCycleResult CollectSample(
            HardwareInventory inventory, long sampleSequence, int samplingIntervalMs,
            TelemetryHistoryTracker historyTracker, CancellationToken cancellationToken)
        {
            DateTimeOffset now = clock?.Invoke() ?? DateTimeOffset.UtcNow;
            var util = new TelemetryMetric("cpu:0", "cpu:utilization:total", "Utilization", 15.0, "%", now, "Stub", MetricAvailabilityState.Available);
            var mem = new TelemetryMetric("memory:0", "memory:utilization", "Utilization", 40.0, "%", now, "Stub", MetricAvailabilityState.Available);
            var pt = historyTracker.RecordSample(now, null, util, null, null, mem);
            var snap = new TelemetrySnapshotEnvelope(
                now, sampleSequence, 1.0, samplingIntervalMs, MonitoringServiceState.Running, 100, 0,
                inventory,
                new CpuTelemetry("cpu:0", util,
                    TelemetryMetric.Unavailable("cpu:0", "cpu:temperature:primary", "Temperature", "°C", now, "Stub", MetricAvailabilityState.Unsupported),
                    null,
                    TelemetryMetric.Unavailable("cpu:0", "cpu:frequency:average", "Frequency", "MHz", now, "Stub", MetricAvailabilityState.Unsupported),
                    TelemetryMetric.Unavailable("cpu:0", "cpu:power:package", "Power", "W", now, "Stub", MetricAvailabilityState.Unsupported),
                    TelemetryMetric.Unavailable("cpu:0", "cpu:thermal:throttling", "ThermalThrottling", "", now, "Stub", MetricAvailabilityState.Unsupported),
                    null, [], []),
                new MemoryTelemetry("memory:0", mem, mem, mem, mem),
                [], new StorageTelemetry([], []), new CoolingTelemetry([], [], null),
                new BatteryTelemetry(false, "Connected", "NoBattery", mem, mem, mem, mem, mem, mem, mem),
                new NetworkTelemetry(null, []), 10, 0, historyTracker.SessionStartedUtc, historyTracker.Count,
                historyTracker.GetSessionStatsSnapshot(), pt);
            return new FullMonitoringCycleResult(snap, new ProcessTelemetry(now, 10, 0, []));
        }

        public void Dispose() { }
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
            // Ignore temp cleanup races on Windows file handles.
        }
    }
}
