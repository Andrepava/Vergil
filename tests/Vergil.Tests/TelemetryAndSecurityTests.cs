using System.Text.Json;
using Vergil.Core.Contracts;
using Vergil.Core.Messaging;
using Vergil.Core.Services;
using Vergil.Core.Telemetry;
using Vergil.Desktop.Services;
using Vergil.Infrastructure;
using Vergil.Infrastructure.Hardware;
using Xunit;

namespace Vergil.Tests;

public sealed class TelemetryMetricTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void MissingValue_IsNeverSubstitutedWithZero()
    {
        var metric = TelemetryMetric.FromReading(
            "cpu:0",
            "cpu:temperature:primary",
            "Temperature",
            rawValue: null,
            "°C",
            Now,
            "SyntheticFixture",
            missingState: MetricAvailabilityState.AccessDenied,
            missingReason: "MSR access denied");

        Assert.Null(metric.Value);
        Assert.Equal(MetricAvailabilityState.AccessDenied, metric.Availability);
        Assert.Equal("cpu:0", metric.DeviceId);
        Assert.Equal("cpu:temperature:primary", metric.SensorId);
        Assert.Equal("SyntheticFixture", metric.DataSource);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void NonFiniteValue_IsRejectedAsErrorWithoutZeroSubstitution(double invalid)
    {
        var metric = TelemetryMetric.FromReading(
            "gpu:0",
            "gpu:0:temperature",
            "Temperature",
            invalid,
            "°C",
            Now,
            "SyntheticFixture");

        Assert.Null(metric.Value);
        Assert.Equal(MetricAvailabilityState.Error, metric.Availability);
    }

    [Fact]
    public void OutOfRangeValue_IsRejectedAsError()
    {
        var metric = TelemetryMetric.FromReading(
            "cpu:0",
            "cpu:utilization:total",
            "Utilization",
            145.5,
            "%",
            Now,
            "SyntheticFixture",
            minValid: 0,
            maxValid: 100);

        Assert.Null(metric.Value);
        Assert.Equal(MetricAvailabilityState.Error, metric.Availability);
    }

    [Fact]
    public void ValidReading_PreservesIdentifiersAndCanTransitionToStale()
    {
        var metric = TelemetryMetric.FromReading(
            "cpu:0",
            "cpu:utilization:total",
            "Utilization",
            42.346,
            "%",
            Now,
            "Windows Kernel",
            minValid: 0,
            maxValid: 100);

        Assert.Equal(42.35, metric.Value);
        Assert.Equal(MetricAvailabilityState.Available, metric.Availability);

        var stale = metric.AsStale();
        Assert.Equal(MetricAvailabilityState.Stale, stale.Availability);
        Assert.Equal(42.35, stale.Value);
    }

    [Fact]
    public void UnavailableHelper_NeverCreatesAvailableStateWithNullValue()
    {
        var metric = TelemetryMetric.Unavailable(
            "cooling:fan:0",
            "cooling:fan:0:rpm",
            "FanSpeed",
            "RPM",
            Now,
            "Synthetic",
            MetricAvailabilityState.Available);

        Assert.Null(metric.Value);
        Assert.Equal(MetricAvailabilityState.TemporarilyUnavailable, metric.Availability);
    }
}

public sealed class TelemetryHistoryTrackerTests
{
    private static TelemetryMetric Temp(double? val, DateTimeOffset ts, MetricAvailabilityState state = MetricAvailabilityState.Available) =>
        val.HasValue && state == MetricAvailabilityState.Available
            ? TelemetryMetric.FromReading("cpu:0", "cpu:temp", "Temperature", val, "°C", ts, "Fixture")
            : TelemetryMetric.Unavailable("cpu:0", "cpu:temp", "Temperature", "°C", ts, "Fixture", state);

    [Fact]
    public void BoundedHistory_EnforcesMaxCapacity()
    {
        var tracker = new TelemetryHistoryTracker(maxSamples: 5);
        var start = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

        for (int i = 0; i < 12; i++)
        {
            var ts = start.AddSeconds(i * 2);
            tracker.RecordSample(ts, Temp(40 + i, ts), null, null, null, null);
        }

        Assert.Equal(5, tracker.Count);
        var range = tracker.QueryRange("5m", start.AddSeconds(22));
        Assert.True(range.IsAvailable);
        Assert.Equal(5, range.Points.Count);
        Assert.Equal(47, range.Points[0].CpuTemperature);
        Assert.Equal(51, range.Points[^1].CpuTemperature);
    }

    [Fact]
    public void SessionStatistics_ExcludeMissingSamplesAndDoNotExtrapolate()
    {
        var tracker = new TelemetryHistoryTracker(maxSamples: 100);
        var t0 = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

        tracker.RecordSample(t0, Temp(50, t0), null, null, null, null);
        tracker.RecordSample(t0.AddSeconds(2), Temp(null, t0.AddSeconds(2), MetricAvailabilityState.TemporarilyUnavailable), null, null, null, null);
        tracker.RecordSample(t0.AddSeconds(4), Temp(70, t0.AddSeconds(4)), null, null, null, null);

        var response = tracker.QueryRange("1h", t0.AddSeconds(4));
        Assert.True(response.IsAvailable);
        Assert.Equal(3, response.Points.Count); // Short session is NOT extrapolated to 1h
        Assert.Null(response.Points[1].CpuTemperature); // Missing sample preserved as gap

        var stats = response.Stats["cpu:temperature"];
        Assert.Equal(2, stats.ValidSampleCount);
        Assert.Equal(50, stats.Min);
        Assert.Equal(60, stats.Avg);
        Assert.Equal(70, stats.Max);
        Assert.Equal(70, stats.Current);
    }

    [Theory]
    [InlineData("24h")]
    [InlineData("7d")]
    public void PersistentRanges_RemainUnavailableWithoutSqlite(string range)
    {
        var tracker = new TelemetryHistoryTracker();
        var response = tracker.QueryRange(range);

        Assert.False(response.IsAvailable);
        Assert.Empty(response.Points);
        Assert.Contains("SQLite", response.UnavailableReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class ProcessCpuCalculatorTests
{
    [Fact]
    public void ComputesDeltaCpu_HandlesPidReuseAndInaccessibleProcesses()
    {
        var calc = new ProcessCpuCalculator(logicalProcessorCount: 4);
        var t0 = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddSeconds(2);
        var t2 = t1.AddSeconds(2);

        // First sighting: CPU % must be null (TemporarilyUnavailable), never fabricated 0
        var s0 = calc.Compute(
        [
            new RawProcessSnapshot(100, "worker", 1000, TimeSpan.FromMilliseconds(500), MetricAvailabilityState.Available, 50_000_000, MetricAvailabilityState.Available),
            new RawProcessSnapshot(200, "protected", null, null, MetricAvailabilityState.AccessDenied, 10_000_000, MetricAvailabilityState.Available, "Protected")
        ], t0);

        Assert.Null(s0[0].CpuPercent);
        Assert.Equal(MetricAvailabilityState.TemporarilyUnavailable, s0[0].CpuAvailability);
        Assert.Null(s0[1].CpuPercent);
        Assert.Equal(MetricAvailabilityState.AccessDenied, s0[1].CpuAvailability);

        // Second sighting: 800 ms CPU time over 2000 ms * 4 logical cores = 10%
        var s1 = calc.Compute(
        [
            new RawProcessSnapshot(100, "worker", 1000, TimeSpan.FromMilliseconds(1300), MetricAvailabilityState.Available, 52_000_000, MetricAvailabilityState.Available),
            new RawProcessSnapshot(200, "protected", null, null, MetricAvailabilityState.AccessDenied, 10_000_000, MetricAvailabilityState.Available, "Protected")
        ], t1);

        Assert.Equal(10.0, s1[0].CpuPercent);
        Assert.Equal(MetricAvailabilityState.Available, s1[0].CpuAvailability);

        // Third sighting: PID 100 reused by a new process (different StartTimeUtcTicks) -> must reset baseline (null)
        var s2 = calc.Compute(
        [
            new RawProcessSnapshot(100, "newproc", 9999, TimeSpan.FromMilliseconds(2000), MetricAvailabilityState.Available, 20_000_000, MetricAvailabilityState.Available)
        ], t2);

        Assert.Null(s2[0].CpuPercent);
        Assert.Equal(MetricAvailabilityState.TemporarilyUnavailable, s2[0].CpuAvailability);
    }
}

public sealed class MonitoringServiceLifecycleTests
{
    private sealed class SyntheticProvider : IHardwareTelemetryProvider
    {
        private readonly int _delayMs;
        private readonly ManualResetEventSlim? _enteredSample;
        private readonly ManualResetEventSlim? _releaseSample;
        private int _activeSamples;
        public int DiscoveryCalls;
        public int MaxObservedConcurrency;
        public int SampleCalls;
        public bool Disposed;

        public SyntheticProvider(
            int delayMs = 20,
            ManualResetEventSlim? enteredSample = null,
            ManualResetEventSlim? releaseSample = null)
        {
            _delayMs = delayMs;
            _enteredSample = enteredSample;
            _releaseSample = releaseSample;
        }

        public HardwareInventory DiscoverInventory(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref DiscoveryCalls);
            var now = DateTimeOffset.UtcNow;
            return new HardwareInventory(
                now,
                new OsInventory("Windows Test", "10.0", "X64", now.AddHours(-1)),
                new CpuInventory("cpu:0", "Synthetic CPU", "Test", "x64", 4, 8, 3600, 256, 2048, 16384, "AM5", true,
                    [new CpuCoreMapping(0, [0, 1]), new CpuCoreMapping(1, [2, 3])]),
                new MemoryInventory("memory:0", 16L * 1024 * 1024 * 1024, 16L * 1024 * 1024 * 1024, 2, []),
                [],
                new StorageInventory([], []),
                new BatteryInventory(false, null, null, null, null),
                [],
                false,
                []);
        }

        public FullMonitoringCycleResult CollectSample(
            HardwareInventory inventory,
            long sampleSequence,
            int samplingIntervalMs,
            TelemetryHistoryTracker historyTracker,
            CancellationToken cancellationToken)
        {
            int concurrent = Interlocked.Increment(ref _activeSamples);
            if (concurrent > MaxObservedConcurrency)
            {
                MaxObservedConcurrency = concurrent;
            }

            try
            {
                _enteredSample?.Set();
                _releaseSample?.Wait(TimeSpan.FromSeconds(5), cancellationToken);

                if (_delayMs > 0)
                {
                    Thread.Sleep(_delayMs);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Interlocked.Increment(ref SampleCalls);

                var now = DateTimeOffset.UtcNow;
                var util = TelemetryMetric.FromReading("cpu:0", "cpu:util", "Utilization", 25.0, "%", now, "Synthetic");
                var temp = TelemetryMetric.FromReading("cpu:0", "cpu:temp", "Temperature", 55.0, "°C", now, "Synthetic");
                var unavail = TelemetryMetric.Unavailable("cpu:0", "cpu:na", "Power", "W", now, "Synthetic", MetricAvailabilityState.AccessDenied);

                var cpu = new CpuTelemetry("cpu:0", util, temp, "Synthetic", unavail, unavail, unavail, null, [], []);
                var mem = new MemoryTelemetry("memory:0", util, util, util, util);
                var storage = new StorageTelemetry([], []);
                var cooling = new CoolingTelemetry([], [], null);
                var battery = new BatteryTelemetry(false, "Connected", "NotPresent", unavail, unavail, unavail, unavail, unavail, unavail, unavail);
                var net = new NetworkTelemetry(null, []);
                var point = historyTracker.RecordSample(now, temp, util, null, null, util);

                var env = new TelemetrySnapshotEnvelope(
                    now, sampleSequence, 5, samplingIntervalMs, MonitoringServiceState.Running, 3600, 0,
                    inventory, cpu, mem, [], storage, cooling, battery, net, 10, 0,
                    historyTracker.SessionStartedUtc, historyTracker.Count,
                    historyTracker.GetSessionStatsSnapshot(), point);

                return new FullMonitoringCycleResult(env, new ProcessTelemetry(now, 10, 0, []));
            }
            finally
            {
                Interlocked.Decrement(ref _activeSamples);
            }
        }

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task PreventsOverlappingSamplingCycles_AndDiscoversInventoryOnce()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var provider = new SyntheticProvider(delayMs: 0, enteredSample: entered, releaseSample: release);
        await using var service = new HardwareMonitoringService(provider, samplingIntervalMs: 250);

        Task<TelemetrySnapshotEnvelope?> first = Task.Run(() => service.ExecuteSingleCycleAsync(CancellationToken.None));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));

        // Invoke a second cycle while the first cycle is still executing
        TelemetrySnapshotEnvelope? overlapped = await service.ExecuteSingleCycleAsync(CancellationToken.None);
        Assert.Null(overlapped);

        release.Set();
        TelemetrySnapshotEnvelope? firstResult = await first;
        Assert.NotNull(firstResult);
        Assert.Equal(1, provider.MaxObservedConcurrency);
        Assert.Equal(1, provider.DiscoveryCalls);

        // Next sequential call reuses cached inventory
        TelemetrySnapshotEnvelope? third = await service.ExecuteSingleCycleAsync(CancellationToken.None);
        Assert.NotNull(third);
        Assert.Equal(1, provider.DiscoveryCalls);
        Assert.Equal(2, provider.SampleCalls);
    }

    [Fact]
    public async Task SupportsGracefulStartCancellationAndDisposal()
    {
        var provider = new SyntheticProvider(delayMs: 10);
        var service = new HardwareMonitoringService(provider, samplingIntervalMs: 250);

        await service.StartAsync();
        await Task.Delay(120);
        Assert.NotNull(service.GetLatestSnapshot());
        Assert.Equal(MonitoringServiceState.Running, service.State);

        await service.StopAsync();
        Assert.Equal(MonitoringServiceState.Stopped, service.State);

        await service.DisposeAsync();
        Assert.True(provider.Disposed);
    }
}

public sealed class WebViewHostSecurityTests
{
    [Fact]
    public void RejectsUntrustedOrigin_OversizedPayload_MalformedJson_AndUnknownAction()
    {
        var security = new WebViewHostSecurity(new FoundationMetadataProvider());

        var untrusted = JsonDocument.Parse(security.HandleWebMessage("https://evil.example/", "{\"action\":\"app:getMetadata\"}"));
        Assert.False(untrusted.RootElement.GetProperty("ok").GetBoolean());

        var oversized = new string('a', WebViewHostSecurity.MaxIncomingMessageBytes + 10);
        var tooBig = JsonDocument.Parse(security.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, oversized));
        Assert.False(tooBig.RootElement.GetProperty("ok").GetBoolean());

        var malformed = JsonDocument.Parse(security.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, "{not-json"));
        Assert.False(malformed.RootElement.GetProperty("ok").GetBoolean());

        var unauthorized = JsonDocument.Parse(security.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, "{\"action\":\"shell:exec\"}"));
        Assert.False(unauthorized.RootElement.GetProperty("ok").GetBoolean());

        var invalidRange = JsonDocument.Parse(security.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, "{\"action\":\"telemetry:getHistory\",\"range\":\"999d\"}"));
        Assert.False(invalidRange.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void EnforcesRequestRateLimitWindow()
    {
        var fixedNow = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        var security = new WebViewHostSecurity(new FoundationMetadataProvider(), monitoringService: null, clock: () => fixedNow);

        for (int i = 0; i < WebViewHostSecurity.MaxRequestsPerWindow; i++)
        {
            var okResp = JsonDocument.Parse(security.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, "{\"action\":\"app:getMetadata\"}"));
            Assert.True(okResp.RootElement.GetProperty("ok").GetBoolean());
        }

        var throttled = JsonDocument.Parse(security.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, "{\"action\":\"app:getMetadata\"}"));
        Assert.False(throttled.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("frequency limit", throttled.RootElement.GetProperty("error").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AllowsValidMetadataAndNavigationRequests()
    {
        var security = new WebViewHostSecurity(new FoundationMetadataProvider());

        var metaResp = JsonDocument.Parse(security.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, "{\"action\":\"app:getMetadata\",\"requestId\":\"r1\"}"));
        Assert.True(metaResp.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("r1", metaResp.RootElement.GetProperty("requestId").GetString());
        Assert.True(metaResp.RootElement.GetProperty("payload").GetProperty("isMonitoringImplemented").GetBoolean());

        var badNav = JsonDocument.Parse(security.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, "{\"action\":\"app:navigationChanged\",\"section\":\"../../etc\"}"));
        Assert.False(badNav.RootElement.GetProperty("ok").GetBoolean());

        var goodNav = JsonDocument.Parse(security.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, "{\"action\":\"app:navigationChanged\",\"section\":\"hardware\"}"));
        Assert.True(goodNav.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task ServesAllowlistedTelemetryEndpoints_AndMarksPersistentHistoryUnavailable()
    {
        var provider = new FakeTelemetryProvider();
        await using var service = new HardwareMonitoringService(provider, samplingIntervalMs: 250);
        await service.ExecuteSingleCycleAsync(CancellationToken.None);

        var security = new WebViewHostSecurity(new FoundationMetadataProvider(), service);

        var snapResp = JsonDocument.Parse(security.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, "{\"action\":\"telemetry:getSnapshot\",\"requestId\":\"s1\"}"));
        Assert.True(snapResp.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("Running", snapResp.RootElement.GetProperty("payload").GetProperty("serviceState").GetString());

        var hist5m = JsonDocument.Parse(security.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, "{\"action\":\"telemetry:getHistory\",\"range\":\"5m\"}"));
        Assert.True(hist5m.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(hist5m.RootElement.GetProperty("payload").GetProperty("isAvailable").GetBoolean());

        var hist24h = JsonDocument.Parse(security.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, "{\"action\":\"telemetry:getHistory\",\"range\":\"24h\"}"));
        Assert.True(hist24h.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(hist24h.RootElement.GetProperty("payload").GetProperty("isAvailable").GetBoolean());

        var procResp = JsonDocument.Parse(security.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, "{\"action\":\"telemetry:getProcesses\"}"));
        Assert.True(procResp.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(1, procResp.RootElement.GetProperty("payload").GetProperty("totalProcessCount").GetInt32());
    }

    private sealed class FakeTelemetryProvider : IHardwareTelemetryProvider
    {
        public HardwareInventory DiscoverInventory(CancellationToken cancellationToken)
        {
            var now = DateTimeOffset.UtcNow;
            return new HardwareInventory(
                now,
                new OsInventory("Windows Test", "10.0", "X64", now.AddHours(-2)),
                new CpuInventory("cpu:0", "Fixture CPU", "Fixture", "x64", 2, 4, 3000, null, null, null, null, null, []),
                new MemoryInventory("memory:0", 8L * 1024 * 1024 * 1024, 8L * 1024 * 1024 * 1024, 2, []),
                [],
                new StorageInventory([], []),
                new BatteryInventory(false, null, null, null, null),
                [],
                false,
                []);
        }

        public FullMonitoringCycleResult CollectSample(
            HardwareInventory inventory,
            long sampleSequence,
            int samplingIntervalMs,
            TelemetryHistoryTracker historyTracker,
            CancellationToken cancellationToken)
        {
            var now = DateTimeOffset.UtcNow;
            var okMetric = TelemetryMetric.FromReading("cpu:0", "cpu:util", "Utilization", 15, "%", now, "Fixture");
            var naMetric = TelemetryMetric.Unavailable("cpu:0", "cpu:temp", "Temperature", "°C", now, "Fixture", MetricAvailabilityState.AccessDenied);
            var cpu = new CpuTelemetry("cpu:0", okMetric, naMetric, null, naMetric, naMetric, naMetric, null, [], []);
            var mem = new MemoryTelemetry("memory:0", okMetric, okMetric, okMetric, okMetric);
            var pt = historyTracker.RecordSample(now, naMetric, okMetric, null, null, okMetric);
            var env = new TelemetrySnapshotEnvelope(
                now, sampleSequence, 3, samplingIntervalMs, MonitoringServiceState.Running, 7200, 0,
                inventory, cpu, mem, [], new StorageTelemetry([], []), new CoolingTelemetry([], [], null),
                new BatteryTelemetry(false, "Connected", "NotPresent", naMetric, naMetric, naMetric, naMetric, naMetric, naMetric, naMetric),
                new NetworkTelemetry(null, []), 1, 0, historyTracker.SessionStartedUtc, historyTracker.Count,
                historyTracker.GetSessionStatsSnapshot(), pt);
            return new FullMonitoringCycleResult(
                env,
                new ProcessTelemetry(now, 1, 0, [new ProcessSample(42, "fixture", 1.5, MetricAvailabilityState.Available, 1024, MetricAvailabilityState.Available)]));
        }

        public void Dispose() { }
    }
}

public sealed class HardwareAuditRegressionTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 29, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CpuTemperature_ZeroReadingFromUnavailableLowLevelAccess_IsRejectedAsUnavailable()
    {
        // Reproduces observed AMD Ryzen 9 5900HX defect where unloaded PawnIO returned 0.0 °C.
        var metric = TelemetryValidator.ValidateCpuTemperature(
            deviceId: "cpu:0",
            sensorId: "cpu:temperature:primary",
            rawTempC: 0.0,
            timestamp: BaseTime,
            dataSource: "CPU Thermal MSR / SMU",
            isVerifiedCpuThermalSource: true,
            unavailableState: MetricAvailabilityState.AccessDenied);

        Assert.Null(metric.Value);
        Assert.Equal(MetricAvailabilityState.AccessDenied, metric.Availability);
        Assert.False(string.IsNullOrWhiteSpace(metric.Reason));
    }

    [Fact]
    public void CpuPackagePower_ZeroReadingFromUnavailableRaplAccess_IsRejectedAsUnavailable()
    {
        // Reproduces observed 0.0 W CPU package power defect when RAPL MSR access is unavailable.
        var metric = TelemetryValidator.ValidateCpuPackagePower(
            deviceId: "cpu:0",
            sensorId: "cpu:power:package",
            rawPowerW: 0.0,
            timestamp: BaseTime,
            dataSource: "CPU RAPL MSR",
            isVerifiedCpuPowerSource: true,
            unavailableState: MetricAvailabilityState.AccessDenied);

        Assert.Null(metric.Value);
        Assert.Equal(MetricAvailabilityState.AccessDenied, metric.Availability);
    }

    [Fact]
    public void CpuTemperature_AcpiThermalZoneSource_IsNeverAcceptedAsCpuPackageTemperature()
    {
        var metric = TelemetryValidator.ValidateCpuTemperature(
            deviceId: "cpu:0",
            sensorId: "cpu:temperature:primary",
            rawTempC: 59.85,
            timestamp: BaseTime,
            dataSource: "Windows Thermal Zone (\\_TZ.TZ01)",
            isVerifiedCpuThermalSource: true,
            unavailableState: MetricAvailabilityState.AccessDenied);

        Assert.Null(metric.Value);
        Assert.Equal(MetricAvailabilityState.AccessDenied, metric.Availability);
    }

    [Fact]
    public void CpuTemperature_AndPackagePower_ValidVerifiedReadings_AreAccepted()
    {
        var temp = TelemetryValidator.ValidateCpuTemperature(
            "cpu:0", "cpu:temperature:primary", 64.25, BaseTime, "Verified CPU Package Sensor", isVerifiedCpuThermalSource: true);
        var power = TelemetryValidator.ValidateCpuPackagePower(
            "cpu:0", "cpu:power:package", 28.4, BaseTime, "Verified CPU RAPL Sensor", isVerifiedCpuPowerSource: true);

        Assert.Equal(MetricAvailabilityState.Available, temp.Availability);
        Assert.Equal(64.25, temp.Value);
        Assert.Equal(MetricAvailabilityState.Available, power.Availability);
        Assert.Equal(28.4, power.Value);
    }

    [Fact]
    public void ZeroValues_RemainValid_ForUtilizationNetworkThroughputAndDiskActivity()
    {
        var cpuUtil = TelemetryMetric.FromReading("cpu:0", "cpu:util", "Utilization", 0.0, "%", BaseTime, "Windows Kernel", minValid: 0, maxValid: 100);
        var netRate = TelemetryMetric.FromReading("net:0", "net:0:down", "NetworkRate", 0.0, "KiB/s", BaseTime, "Windows Network API", minValid: 0);
        var diskRate = TelemetryMetric.FromReading("disk:0", "disk:0:read", "TransferRate", 0.0, "MiB/s", BaseTime, "PhysicalDisk", minValid: 0);

        Assert.Equal(MetricAvailabilityState.Available, cpuUtil.Availability);
        Assert.Equal(0.0, cpuUtil.Value);
        Assert.Equal(MetricAvailabilityState.Available, netRate.Availability);
        Assert.Equal(0.0, netRate.Value);
        Assert.Equal(MetricAvailabilityState.Available, diskRate.Availability);
        Assert.Equal(0.0, diskRate.Value);
    }

    [Fact]
    public void SessionHistory_ExcludesZeroCpuTemperatures_StaleMetrics_AndAcpiThermalZones()
    {
        var tracker = new TelemetryHistoryTracker(maxSamples: 100, sessionStartedUtc: BaseTime);

        // Simulated faulty 0.0 °C reading (even if caller erroneously marked Available)
        var zeroTemp = new TelemetryMetric("cpu:0", "cpu:temp", "Temperature", 0.0, "°C", BaseTime, "FaultySensor", MetricAvailabilityState.Available);
        // Unrelated ACPI thermal zone masquerading as CPU temperature
        var acpiTemp = new TelemetryMetric("cpu:0", "cpu:temp", "Temperature", 58.0, "°C", BaseTime.AddSeconds(2), "Windows Thermal Zone (\\_TZ.TZ01)", MetricAvailabilityState.Available);
        // Explicitly stale sensor state
        var staleStateTemp = new TelemetryMetric("cpu:0", "cpu:temp", "Temperature", 62.0, "°C", BaseTime.AddSeconds(4), "VerifiedCPU", MetricAvailabilityState.Stale);
        // Freshness-expired timestamp (30s old when sample is recorded)
        var oldTimestampTemp = new TelemetryMetric("cpu:0", "cpu:temp", "Temperature", 65.0, "°C", BaseTime.AddSeconds(-24), "VerifiedCPU", MetricAvailabilityState.Available);
        // Valid 0% CPU utilization (must be retained!)
        var zeroUtil = TelemetryMetric.FromReading("cpu:0", "cpu:util", "Utilization", 0.0, "%", BaseTime, "Windows Kernel", 0, 100);

        tracker.RecordSample(BaseTime, zeroTemp, zeroUtil, null, null, null);
        tracker.RecordSample(BaseTime.AddSeconds(2), acpiTemp, zeroUtil with { Timestamp = BaseTime.AddSeconds(2) }, null, null, null);
        tracker.RecordSample(BaseTime.AddSeconds(4), staleStateTemp, zeroUtil with { Timestamp = BaseTime.AddSeconds(4) }, null, null, null);
        tracker.RecordSample(BaseTime.AddSeconds(6), oldTimestampTemp, zeroUtil with { Timestamp = BaseTime.AddSeconds(6) }, null, null, null);

        var range = tracker.QueryRange("5m", BaseTime.AddSeconds(6));
        Assert.Equal(4, range.Points.Count);
        Assert.All(range.Points, p => Assert.Null(p.CpuTemperature));

        var tempStats = range.Stats["cpu:temperature"];
        Assert.Equal(0, tempStats.ValidSampleCount);
        Assert.Null(tempStats.Current);
        Assert.Null(tempStats.Min);
        Assert.Null(tempStats.Avg);
        Assert.Null(tempStats.Max);

        // Confirm valid 0% CPU utilization WAS recorded cleanly.
        var utilStats = range.Stats["cpu:utilization"];
        Assert.Equal(4, utilStats.ValidSampleCount);
        Assert.Equal(0.0, utilStats.Min);
        Assert.Equal(0.0, utilStats.Avg);
        Assert.Equal(0.0, utilStats.Max);
    }

    [Fact]
    public void SessionHistory_BoundedEviction_AndDuplicateTimestamps_KeepStatsConsistent()
    {
        var tracker = new TelemetryHistoryTracker(maxSamples: 3, sessionStartedUtc: BaseTime);

        var t0 = BaseTime;
        var t1 = BaseTime.AddSeconds(2);
        var t2 = BaseTime.AddSeconds(4);
        var t3 = BaseTime.AddSeconds(6);

        tracker.RecordSample(t0, new TelemetryMetric("cpu:0", "cpu:temp", "Temperature", 95.0, "°C", t0, "VerifiedCPU", MetricAvailabilityState.Available), null, null, null, null);
        tracker.RecordSample(t1, new TelemetryMetric("cpu:0", "cpu:temp", "Temperature", 50.0, "°C", t1, "VerifiedCPU", MetricAvailabilityState.Available), null, null, null, null);
        // Duplicate timestamp should be ignored rather than corrupting timeline
        tracker.RecordSample(t1, new TelemetryMetric("cpu:0", "cpu:temp", "Temperature", 99.0, "°C", t1, "VerifiedCPU", MetricAvailabilityState.Available), null, null, null, null);
        tracker.RecordSample(t2, new TelemetryMetric("cpu:0", "cpu:temp", "Temperature", 55.0, "°C", t2, "VerifiedCPU", MetricAvailabilityState.Available), null, null, null, null);
        tracker.RecordSample(t3, new TelemetryMetric("cpu:0", "cpu:temp", "Temperature", 60.0, "°C", t3, "VerifiedCPU", MetricAvailabilityState.Available), null, null, null, null);

        Assert.Equal(3, tracker.Count);
        var stats = tracker.GetSessionStatsSnapshot()["cpu:temperature"];
        Assert.Equal(3, stats.ValidSampleCount);
        Assert.Equal(50.0, stats.Min);
        Assert.Equal(55.0, stats.Avg);
        Assert.Equal(60.0, stats.Max); // Evicted 95.0 °C and ignored duplicate 99.0 °C must not remain!
    }

    [Theory]
    [InlineData("DDR4", "MT/s")]
    [InlineData("DDR5", "MT/s")]
    [InlineData("LPDDR4", "MT/s")]
    [InlineData("LPDDR5", "MT/s")]
    [InlineData("SDRAM", "MHz")]
    public void MemorySpeedUnit_UsesMTsForDdrAndLpddr(string memType, string expectedUnit)
    {
        Assert.Equal(expectedUnit, MemoryMonitor.GetSpeedUnitForMemoryType(memType));
    }

    [Fact]
    public void NetworkPrimarySelection_PrefersActivePhysicalDefaultRouteOverVirtualHyperVWsl()
    {
        // Reproduces observed defect where 10 Gbps virtual WSL Hyper-V interface beat active 1201 Mbps Wi-Fi.
        var candidates = new List<NetworkMonitor.PrimaryCandidate>
        {
            new("net:wsl", IsActive: true, IsVirtual: true, HasDefaultRoute: false, HasGateway: false, DefaultRouteMetric: null, ThroughputKiBs: 0, LinkSpeedMbps: 10000),
            new("net:eth", IsActive: false, IsVirtual: false, HasDefaultRoute: false, HasGateway: false, DefaultRouteMetric: null, ThroughputKiBs: 0, LinkSpeedMbps: null),
            new("net:wifi", IsActive: true, IsVirtual: false, HasDefaultRoute: true, HasGateway: true, DefaultRouteMetric: 30, ThroughputKiBs: 0, LinkSpeedMbps: 1201),
            new("net:bt", IsActive: false, IsVirtual: true, HasDefaultRoute: false, HasGateway: false, DefaultRouteMetric: null, ThroughputKiBs: 0, LinkSpeedMbps: 3)
        };

        string? selected = NetworkMonitor.SelectPrimaryAdapterId(candidates);
        Assert.Equal("net:wifi", selected);
    }

    [Fact]
    public void GpuLimitationNote_DistinguishesIntegratedVsHybridDedicated_WithoutAssumingBatteryPower()
    {
        string igpuNote = GpuMonitor.BuildLimitationNote(GpuAdapterKind.Integrated, isHybridGpuSystem: true);
        string dgpuNote = GpuMonitor.BuildLimitationNote(GpuAdapterKind.Dedicated, isHybridGpuSystem: true);

        Assert.NotEqual(igpuNote, dgpuNote);
        Assert.DoesNotContain("battery-powered", igpuNote, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("battery-powered", dgpuNote, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("dedicated GPU", dgpuNote, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BatteryChargeState_OnlineNotCharging_DoesNotDuplicateAcConnectedLabel()
    {
        var status = new NativeMethods.SystemPowerStatus
        {
            ACLineStatus = 1,
            BatteryFlag = 1, // High, not charging (e.g., 60% charge limit active)
            BatteryLifePercent = 60
        };

        string state = BatteryMonitor.DetermineChargeState(powerOk: true, status, chargePct: 60, ioctlPowerState: NativeMethods.BatteryPowerOnLine);
        Assert.Equal("Not Charging", state);
        Assert.DoesNotContain("AC Connected", state, StringComparison.OrdinalIgnoreCase);
    }
}
