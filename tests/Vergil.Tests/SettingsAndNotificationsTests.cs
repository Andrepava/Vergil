using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Vergil.Core.Contracts;
using Vergil.Core.Messaging;
using Vergil.Core.Notifications;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Services;
using Vergil.Core.Settings;
using Vergil.Core.Telemetry;
using Vergil.Desktop.Services;
using Vergil.Infrastructure;
using Vergil.Infrastructure.Notifications;
using Vergil.Infrastructure.Persistence;
using Vergil.Infrastructure.Privilege;
using Vergil.Infrastructure.Settings;
using Xunit;

namespace Vergil.Tests;

public sealed class SettingsAndNotificationsTests
{
    private const string TrustedOrigin = "https://app.vergil.local/index.html";

    // -------------------------------------------------------------------------
    // 1. Settings Persistence, Validation, Migration & Corruption Recovery
    // -------------------------------------------------------------------------

    [Fact]
    public void SettingsStore_PersistsAtomically_AndReloadsValidatedPreferences()
    {
        string tempDir = CreateTempDir("settings");
        string settingsPath = Path.Combine(tempDir, "settings.json");

        try
        {
            var store = new JsonAppSettingsStore(settingsPath);
            Assert.False(store.RecoveredFromCorruption);
            Assert.Equal(AppSettings.Default, store.GetCurrent());

            var updated = new AppSettings(
                SchemaVersion: AppSettings.CurrentSchemaVersion,
                Language: SupportedLanguages.Italian,
                UnitSystem: SupportedUnitSystems.Decimal,
                MonitoringIntervalSeconds: 5,
                StartWithWindows: false,
                StartMinimized: true,
                MinimizeToTrayOnClose: true,
                Notifications: new NotificationSettings(
                    Enabled: true,
                    CpuTempEnabled: true,
                    CpuTempThresholdC: 90,
                    GpuTempEnabled: true,
                    GpuTempThresholdC: 82,
                    SsdTempEnabled: true,
                    SsdTempThresholdC: 65,
                    SmartWarningsEnabled: true,
                    LowDiskSpaceEnabled: true,
                    LowDiskSpaceThresholdPercent: 15,
                    LowBatteryEnabled: true,
                    LowBatteryThresholdPercent: 25,
                    MonitoringErrorsEnabled: true,
                    OperationCompletionsEnabled: false,
                    CooldownSeconds: 600));

            store.Save(updated);
            Assert.True(File.Exists(settingsPath));

            // Reload fresh instance from disk.
            var reloaded = new JsonAppSettingsStore(settingsPath);
            Assert.False(reloaded.RecoveredFromCorruption);
            AppSettings loaded = reloaded.GetCurrent();
            Assert.Equal("it", loaded.Language);
            Assert.Equal("decimal", loaded.UnitSystem);
            Assert.Equal(5, loaded.MonitoringIntervalSeconds);
            Assert.True(loaded.StartMinimized);
            Assert.True(loaded.MinimizeToTrayOnClose);
            Assert.Equal(90, loaded.EffectiveNotifications.CpuTempThresholdC);
            Assert.Equal(82, loaded.EffectiveNotifications.GpuTempThresholdC);
            Assert.Equal(65, loaded.EffectiveNotifications.SsdTempThresholdC);
            Assert.Equal(15, loaded.EffectiveNotifications.LowDiskSpaceThresholdPercent);
            Assert.Equal(25, loaded.EffectiveNotifications.LowBatteryThresholdPercent);
            Assert.False(loaded.EffectiveNotifications.OperationCompletionsEnabled);
            Assert.Equal(600, loaded.EffectiveNotifications.CooldownSeconds);

            // Verify persisted JSON never stores an auto-elevate / auto-advanced-monitoring flag.
            string rawJson = File.ReadAllText(settingsPath);
            Assert.DoesNotContain("autoEnableAdvanced", rawJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("autoElevate", rawJson, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void SettingsStore_RecoversGracefully_FromCorruptedJsonFile()
    {
        string tempDir = CreateTempDir("settings-corrupt");
        string settingsPath = Path.Combine(tempDir, "settings.json");
        var events = new List<ActivityEventCreateRequest>();
        var sink = new RecordingActivitySink(events);

        try
        {
            File.WriteAllText(settingsPath, "{ this is not valid JSON !!!");

            var store = new JsonAppSettingsStore(settingsPath, sink);
            Assert.True(store.RecoveredFromCorruption);
            Assert.NotNull(store.RecoveryWarning);
            Assert.Equal(AppSettings.Default, store.GetCurrent());

            // Corrupt file should be backed up and main file replaced with valid defaults.
            string[] backups = Directory.GetFiles(tempDir, "settings.corrupt-*.json");
            Assert.Single(backups);
            Assert.Contains(events, e => e.EventType == "settings:recovered");

            // Subsequent load should succeed cleanly without recovery flag.
            var cleanReload = new JsonAppSettingsStore(settingsPath);
            Assert.False(cleanReload.RecoveredFromCorruption);
            Assert.Equal(AppSettings.Default, cleanReload.GetCurrent());
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void SettingsStore_MigratesSchemaV0_AndClampsOutOfRangeValues()
    {
        string tempDir = CreateTempDir("settings-migrate");
        string settingsPath = Path.Combine(tempDir, "settings.json");

        try
        {
            File.WriteAllText(settingsPath, """
                {
                  "schemaVersion": 0,
                  "language": "fr-FR",
                  "unitSystem": "invalid-unit",
                  "monitoringIntervalSeconds": 99,
                  "notifications": {
                    "enabled": true,
                    "cpuTempThresholdC": 999,
                    "gpuTempThresholdC": 10,
                    "ssdTempThresholdC": 5,
                    "lowDiskSpaceThresholdPercent": 95,
                    "lowBatteryThresholdPercent": 1,
                    "cooldownSeconds": 5
                  }
                }
                """);

            var store = new JsonAppSettingsStore(settingsPath);
            Assert.False(store.RecoveredFromCorruption);
            AppSettings s = store.GetCurrent();
            Assert.Equal(AppSettings.CurrentSchemaVersion, s.SchemaVersion);
            Assert.Equal("en", s.Language);
            Assert.Equal("binary", s.UnitSystem);
            Assert.Equal(2, s.MonitoringIntervalSeconds);
            Assert.Equal(AppSettingsValidator.MaxCpuGpuTempC, s.EffectiveNotifications.CpuTempThresholdC);
            Assert.Equal(AppSettingsValidator.MinCpuGpuTempC, s.EffectiveNotifications.GpuTempThresholdC);
            Assert.Equal(AppSettingsValidator.MinSsdTempC, s.EffectiveNotifications.SsdTempThresholdC);
            Assert.Equal(AppSettingsValidator.MaxLowDiskPercent, s.EffectiveNotifications.LowDiskSpaceThresholdPercent);
            Assert.Equal(AppSettingsValidator.MinLowBatteryPercent, s.EffectiveNotifications.LowBatteryThresholdPercent);
            Assert.Equal(AppSettingsValidator.MinCooldownSeconds, s.EffectiveNotifications.CooldownSeconds);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Dynamic Monitoring Interval Switching (2s / 5s / 10s)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task HardwareMonitoringService_AppliesValidIntervalsDynamically_AndRejectsInvalid()
    {
        using var provider = new DummyTelemetryProvider();
        await using var service = new HardwareMonitoringService(provider, samplingIntervalMs: 2000);

        Assert.Equal(2000, service.SamplingIntervalMs);
        await service.StartAsync();

        Assert.True(service.SetSamplingIntervalSeconds(5));
        Assert.Equal(5000, service.SamplingIntervalMs);

        Assert.True(service.SetSamplingIntervalSeconds(10));
        Assert.Equal(10000, service.SamplingIntervalMs);

        Assert.True(service.SetSamplingIntervalSeconds(2));
        Assert.Equal(2000, service.SamplingIntervalMs);

        Assert.False(service.SetSamplingIntervalSeconds(1));
        Assert.False(service.SetSamplingIntervalSeconds(3));
        Assert.False(service.SetSamplingIntervalSeconds(0));
        Assert.False(service.SetSamplingIntervalSeconds(-5));
        Assert.Equal(2000, service.SamplingIntervalMs);

        await service.StopAsync();
    }

    // -------------------------------------------------------------------------
    // 3. Notifications: Thresholds, Hysteresis, Cooldown, AC-Only Battery, Invalid Sensors & SQLite v5
    // -------------------------------------------------------------------------

    [Fact]
    public void NotificationService_EnforcesHysteresisAndCooldown_AndRejectsInvalidSensors()
    {
        DateTimeOffset clock = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var settings = new NotificationSettings(
            Enabled: true,
            CpuTempEnabled: true,
            CpuTempThresholdC: 85,
            GpuTempEnabled: true,
            GpuTempThresholdC: 85,
            SsdTempEnabled: true,
            SsdTempThresholdC: 60,
            SmartWarningsEnabled: true,
            LowDiskSpaceEnabled: true,
            LowDiskSpaceThresholdPercent: 10,
            LowBatteryEnabled: true,
            LowBatteryThresholdPercent: 20,
            MonitoringErrorsEnabled: true,
            OperationCompletionsEnabled: true,
            CooldownSeconds: 300);

        var service = new NotificationService(settings, clock: () => clock);

        // Unavailable / Stale / Zero / NaN sensors MUST NEVER generate alerts.
        service.EvaluateTelemetry(BuildTestSnapshot(clock, cpuTemp: 99, cpuTempAvail: MetricAvailabilityState.Stale));
        service.EvaluateTelemetry(BuildTestSnapshot(clock, cpuTemp: 110, cpuTempAvail: MetricAvailabilityState.Unsupported));
        service.EvaluateTelemetry(BuildTestSnapshot(clock, cpuTemp: double.NaN, cpuTempAvail: MetricAvailabilityState.Available));
        service.EvaluateTelemetry(BuildTestSnapshot(clock, cpuTemp: 0, cpuTempAvail: MetricAvailabilityState.Available));
        service.EvaluateTelemetry(BuildTestSnapshot(clock, cpuTemp: 250, cpuTempAvail: MetricAvailabilityState.Available));
        Assert.Empty(service.GetSnapshot().Items);

        // Valid threshold hit (86 C >= 85 C) -> triggers once.
        service.EvaluateTelemetry(BuildTestSnapshot(clock, cpuTemp: 86, cpuTempAvail: MetricAvailabilityState.Available));
        Assert.Single(service.GetSnapshot().Items);
        Assert.Equal(1, service.GetSnapshot().UnreadCount);

        // Repeated high readings do not spam.
        clock = clock.AddSeconds(10);
        service.EvaluateTelemetry(BuildTestSnapshot(clock, cpuTemp: 88, cpuTempAvail: MetricAvailabilityState.Available));
        Assert.Single(service.GetSnapshot().Items);

        // Small drop (82 C, still > 85 - 5 = 80 C) does not reset hysteresis.
        clock = clock.AddSeconds(400);
        service.EvaluateTelemetry(BuildTestSnapshot(clock, cpuTemp: 82, cpuTempAvail: MetricAvailabilityState.Available));
        service.EvaluateTelemetry(BuildTestSnapshot(clock, cpuTemp: 87, cpuTempAvail: MetricAvailabilityState.Available));
        Assert.Single(service.GetSnapshot().Items);

        // Drop below hysteresis (79 C <= 80 C) while cooldown elapsed -> re-arms and triggers once on next spike.
        service.EvaluateTelemetry(BuildTestSnapshot(clock, cpuTemp: 79, cpuTempAvail: MetricAvailabilityState.Available));
        service.EvaluateTelemetry(BuildTestSnapshot(clock, cpuTemp: 86, cpuTempAvail: MetricAvailabilityState.Available));
        Assert.Equal(2, service.GetSnapshot().Items.Count);

        // Drop below hysteresis immediately, but cooldown (300s) has NOT elapsed -> suppressed.
        clock = clock.AddSeconds(30);
        service.EvaluateTelemetry(BuildTestSnapshot(clock, cpuTemp: 70, cpuTempAvail: MetricAvailabilityState.Available));
        service.EvaluateTelemetry(BuildTestSnapshot(clock, cpuTemp: 89, cpuTempAvail: MetricAvailabilityState.Available));
        Assert.Equal(2, service.GetSnapshot().Items.Count);
    }

    [Fact]
    public void NotificationService_LowBatteryOnlyOnBattery_AndSmartRequiresAvailable()
    {
        DateTimeOffset clock = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var service = new NotificationService(NotificationSettings.Default, clock: () => clock);

        // 15% battery while CONNECTED to AC -> must NOT alert.
        service.EvaluateTelemetry(BuildTestSnapshot(clock, hasBattery: true, acStatus: "Connected", batteryPct: 15));
        Assert.Empty(service.GetSnapshot().Items);

        // SMART warning when SmartAvailability is Unsupported -> must NOT alert.
        service.EvaluateTelemetry(BuildTestSnapshot(clock, smartHealth: "Unhealthy", smartAvail: MetricAvailabilityState.Unsupported));
        Assert.Empty(service.GetSnapshot().Items);

        // 15% battery while DISCONNECTED from AC -> alerts once.
        service.EvaluateTelemetry(BuildTestSnapshot(clock, hasBattery: true, acStatus: "Disconnected", batteryPct: 15));
        Assert.Single(service.GetSnapshot().Items);
        Assert.Equal("battery:low", service.GetSnapshot().Items[0].NotificationKey);

        // SMART warning when SmartAvailability is Available -> alerts once.
        service.EvaluateTelemetry(BuildTestSnapshot(clock, smartHealth: "Warning", smartAvail: MetricAvailabilityState.Available));
        Assert.Equal(2, service.GetSnapshot().Items.Count);
        Assert.Contains(service.GetSnapshot().Items, n => n.NotificationKey == "storage:smart:disk:0");

        // Low disk space (8% free <= 10% threshold) -> alerts once.
        service.EvaluateTelemetry(BuildTestSnapshot(clock, volumeUsedPercent: 92.0));
        Assert.Equal(3, service.GetSnapshot().Items.Count);
        Assert.Contains(service.GetSnapshot().Items, n => n.NotificationKey == "storage:lowspace:C:");

        // Monitoring state error -> recovery notifications.
        service.EvaluateTelemetry(BuildTestSnapshot(clock, serviceState: MonitoringServiceState.Degraded, sensorErrors: 2));
        service.EvaluateTelemetry(BuildTestSnapshot(clock, serviceState: MonitoringServiceState.Running, sensorErrors: 0));
        Assert.Contains(service.GetSnapshot().Items, n => n.NotificationKey == "monitoring:error");
        Assert.Contains(service.GetSnapshot().Items, n => n.NotificationKey == "monitoring:recovered");
    }

    [Fact]
    public void SqlitePersistenceStore_MigratesToV5_AndPersistsNotificationLifecycle()
    {
        string tempDir = CreateTempDir("notif-db");
        string dbPath = Path.Combine(tempDir, "vergil.db");
        DateTimeOffset t0 = new(2026, 11, 30, 14, 0, 0, TimeSpan.Zero);

        try
        {
            long firstId;
            using (var store = new SqlitePersistenceStore(dbPath))
            {
                Assert.True(store.IsHealthy);
                Assert.Equal(SqlitePersistenceStore.CurrentSchemaVersion, store.GetStorageStatistics().SchemaVersion);

                var svc = new NotificationService(NotificationSettings.Default, persistenceStore: store, clock: () => t0);
                svc.EvaluateTelemetry(BuildTestSnapshot(t0, cpuTemp: 90, cpuTempAvail: MetricAvailabilityState.Available));
                svc.NotifyOperationCompleted(
                    "diagnostics:run:1",
                    "notif.op.diagnostics.title",
                    "notif.op.diagnostics.completed",
                    new Dictionary<string, string> { ["completed"] = "3", ["total"] = "3" },
                    "Windows Diagnostics completed",
                    "Completed 3/3 diagnostic check(s).");

                NotificationCenterSnapshot snap = svc.GetSnapshot();
                Assert.Equal(2, snap.UnreadCount);
                firstId = snap.Items[0].Id;
                Assert.True(firstId > 0);

                // Mark single read.
                snap = svc.MarkRead(firstId);
                Assert.Equal(1, snap.UnreadCount);
            }

            // Reopen store and verify state persisted accurately.
            using (var reopened = new SqlitePersistenceStore(dbPath))
            {
                var svc2 = new NotificationService(NotificationSettings.Default, persistenceStore: reopened, clock: () => t0);
                NotificationCenterSnapshot snap = svc2.GetSnapshot();
                Assert.Equal(2, snap.Items.Count);
                Assert.Equal(1, snap.UnreadCount);

                // Dismiss one and clear all.
                snap = svc2.Dismiss(firstId);
                Assert.Single(snap.Items);

                snap = svc2.ClearAll();
                Assert.Empty(snap.Items);
                Assert.Equal(0, snap.UnreadCount);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDir(tempDir);
        }
    }

    // -------------------------------------------------------------------------
    // 4. Windows Startup Registration Path Validation (Mocked Registry Backend)
    // -------------------------------------------------------------------------

    [Fact]
    public void StartupRegistrar_AcceptsStableInstallPath_AndRejectsBuildAndTempPaths()
    {
        var mockReg = new InMemoryRunKeyBackend();
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string stableExe = Path.Combine(programFiles, "VERGIL", "Vergil.Desktop.exe");

        var eligibleRegistrar = new WindowsStartupRegistrar(
            currentExecutablePath: stableExe,
            registryBackend: mockReg,
            fileExists: _ => true,
            containsReparsePoint: _ => false);

        StartupRegistrationStatus initial = eligibleRegistrar.GetStatus();
        Assert.True(initial.IsCurrentPathEligible);
        Assert.False(initial.IsRegistered);

        // Enable with StartMinimized = true -> writes quoted path + --minimized.
        StartupRegistrationUpdateResult enableRes = eligibleRegistrar.Apply(enable: true, startMinimized: true);
        Assert.True(enableRes.Succeeded);
        Assert.True(enableRes.Status.IsRegistered);
        Assert.Equal($"\"{stableExe}\" --minimized", mockReg.GetValue(WindowsStartupRegistrar.RegistryValueName));

        // Disable removes entry cleanly.
        StartupRegistrationUpdateResult disableRes = eligibleRegistrar.Apply(enable: false, startMinimized: false);
        Assert.True(disableRes.Succeeded);
        Assert.False(disableRes.Status.IsRegistered);
        Assert.Null(mockReg.GetValue(WindowsStartupRegistrar.RegistryValueName));

        // Reject build output, temp, UNC, and reparse-point paths.
        string[] invalidPaths =
        [
            @"C:\Users\andre\Boolean\VERGIL\src\Vergil.Desktop\bin\Release\net10.0-windows\Vergil.Desktop.exe",
            @"C:\Users\andre\Boolean\VERGIL\src\Vergil.Desktop\bin\Debug\net10.0-windows\Vergil.Desktop.exe",
            Path.Combine(Path.GetTempPath(), "VERGIL", "Vergil.Desktop.exe"),
            @"\\fileserver\share\VERGIL\Vergil.Desktop.exe",
            Path.Combine(programFiles, "VERGIL", "OtherBinary.exe")
        ];

        foreach (string badPath in invalidPaths)
        {
            var badReg = new WindowsStartupRegistrar(
                currentExecutablePath: badPath,
                registryBackend: mockReg,
                fileExists: _ => true,
                containsReparsePoint: _ => false);

            StartupRegistrationUpdateResult res = badReg.Apply(enable: true, startMinimized: false);
            Assert.False(res.Succeeded);
            Assert.False(res.Status.IsCurrentPathEligible);
            Assert.Null(mockReg.GetValue(WindowsStartupRegistrar.RegistryValueName));
        }

        // Reject reparse points even under Program Files.
        var reparseReg = new WindowsStartupRegistrar(
            currentExecutablePath: stableExe,
            registryBackend: mockReg,
            fileExists: _ => true,
            containsReparsePoint: _ => true);

        StartupRegistrationUpdateResult reparseRes = reparseReg.Apply(enable: true, startMinimized: false);
        Assert.False(reparseRes.Succeeded);
        Assert.Null(mockReg.GetValue(WindowsStartupRegistrar.RegistryValueName));
    }

    // -------------------------------------------------------------------------
    // 5. Host Bridge Settings & Notifications Contract + Standard-Mode Enforcement
    // -------------------------------------------------------------------------

    [Fact]
    public void HostBridge_ValidatesSettingsAndNotifications_AndRejectsSpoofedPushEvents()
    {
        string tempDir = CreateTempDir("bridge-settings");
        string settingsPath = Path.Combine(tempDir, "settings.json");
        var mockReg = new InMemoryRunKeyBackend();

        try
        {
            var store = new JsonAppSettingsStore(settingsPath);
            var registrar = new WindowsStartupRegistrar(
                currentExecutablePath: @"C:\Dev\bin\Release\Vergil.Desktop.exe",
                registryBackend: mockReg,
                fileExists: _ => true,
                containsReparsePoint: _ => false);
            var notifs = new NotificationService(store.GetCurrent().EffectiveNotifications);
            using var provider = new DummyTelemetryProvider();
            using var monitoring = new HardwareMonitoringService(provider);

            var security = new WebViewHostSecurity(
                new FoundationMetadataProvider(),
                monitoringService: monitoring,
                settingsStore: store,
                startupRegistrar: registrar,
                notificationService: notifs);

            // Reject invalid language, unit system, and interval.
            using (var badLang = JsonDocument.Parse(security.HandleWebMessage(TrustedOrigin, """{"action":"settings:update","settings":{"language":"de"}}""")))
            {
                Assert.False(badLang.RootElement.GetProperty("ok").GetBoolean());
            }

            using (var badUnit = JsonDocument.Parse(security.HandleWebMessage(TrustedOrigin, """{"action":"settings:update","settings":{"unitSystem":"imperial"}}""")))
            {
                Assert.False(badUnit.RootElement.GetProperty("ok").GetBoolean());
            }

            using (var badInterval = JsonDocument.Parse(security.HandleWebMessage(TrustedOrigin, """{"action":"settings:update","settings":{"monitoringIntervalSeconds":7}}""")))
            {
                Assert.False(badInterval.RootElement.GetProperty("ok").GetBoolean());
            }

            // Valid update applies immediately to MonitoringService and NotificationService.
            using (var okUpdate = JsonDocument.Parse(security.HandleWebMessage(TrustedOrigin, """{"action":"settings:update","settings":{"language":"it","unitSystem":"decimal","monitoringIntervalSeconds":10,"notifications":{"enabled":true,"cpuTempEnabled":true,"cpuTempThresholdC":92,"gpuTempEnabled":true,"gpuTempThresholdC":88,"ssdTempEnabled":true,"ssdTempThresholdC":62,"smartWarningsEnabled":true,"lowDiskSpaceEnabled":true,"lowDiskSpaceThresholdPercent":12,"lowBatteryEnabled":true,"lowBatteryThresholdPercent":25,"monitoringErrorsEnabled":true,"operationCompletionsEnabled":true,"cooldownSeconds":420}}}""")))
            {
                Assert.True(okUpdate.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal(10000, monitoring.SamplingIntervalMs);
                Assert.Equal("it", store.GetCurrent().Language);
                Assert.Equal("decimal", store.GetCurrent().UnitSystem);
                Assert.Equal(92, store.GetCurrent().EffectiveNotifications.CpuTempThresholdC);
                Assert.Equal(420, store.GetCurrent().EffectiveNotifications.CooldownSeconds);
            }

            // Enabling StartWithWindows from dev build path is rejected cleanly.
            using (var badStartup = JsonDocument.Parse(security.HandleWebMessage(TrustedOrigin, """{"action":"settings:update","settings":{"startWithWindows":true}}""")))
            {
                Assert.False(badStartup.RootElement.GetProperty("ok").GetBoolean());
                Assert.False(store.GetCurrent().StartWithWindows);
            }

            // Inbound forged host-push events are rejected.
            using (var spoofed = JsonDocument.Parse(security.HandleWebMessage(TrustedOrigin, """{"action":"notifications:updated"}""")))
            {
                Assert.False(spoofed.RootElement.GetProperty("ok").GetBoolean());
            }
            using (var spoofedUi = JsonDocument.Parse(security.HandleWebMessage(TrustedOrigin, """{"action":"ui:openNotifications"}""")))
            {
                Assert.False(spoofedUi.RootElement.GetProperty("ok").GetBoolean());
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void ElevatedHelperClient_StartsInStandardMode_AndRemovesObsoletePawnIoRecommendation()
    {
        using var client = new ElevatedHelperClient();
        MonitoringModeStatus status = client.GetStatus();

        Assert.Equal(MonitoringMode.Standard, status.ActiveMode);
        Assert.Equal(MonitoringMode.Standard, status.RequestedMode);
        Assert.DoesNotContain(status.MissingPrerequisites, p => p.Contains("PawnIO", StringComparison.OrdinalIgnoreCase));
    }

    // -------------------------------------------------------------------------
    // 6. Single-Instance Guard & Tray Cleanup
    // -------------------------------------------------------------------------

    [Fact]
    public void SingleInstanceGuard_PreventsDuplicateInstance_AndSignalsPrimary()
    {
        string key = $"test-{Guid.NewGuid():N}";
        using var primary = new SingleInstanceGuard(key);
        using var signaled = new ManualResetEventSlim(false);
        primary.ActivationRequested += (_, _) => signaled.Set();

        Assert.True(primary.TryAcquirePrimaryInstance());

        using var duplicate = new SingleInstanceGuard(key);
        Assert.False(duplicate.TryAcquirePrimaryInstance());
        Assert.True(signaled.Wait(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void SystemTrayController_InitializesUpdatesLanguageAndMode_AndDisposesCleanly()
    {
        using var tray = new SystemTrayController(SupportedLanguages.English);
        Assert.True(tray.IsVisible);

        tray.UpdateLanguage(SupportedLanguages.Italian);
        tray.UpdateMonitoringMode(MonitoringMode.Advanced);
        tray.UpdateUnreadNotifications(3);

        tray.Dispose();
        Assert.False(tray.IsVisible);
    }

    // -------------------------------------------------------------------------
    // 7. EN/IT Translation Key Parity & Exact Mathematical Unit Conversion Check
    // -------------------------------------------------------------------------

    [Fact]
    public void LocalizationCatalog_HasCompleteEnItKeyParity_AndFormattersUseExactMath()
    {
        string repoRoot = FindRepoRoot();
        string translationsPath = Path.Combine(repoRoot, "src", "vergil-ui", "src", "i18n", "translations.ts");
        string formattersPath = Path.Combine(repoRoot, "src", "vergil-ui", "src", "utils", "formatters.ts");

        string translationsText = File.ReadAllText(translationsPath);
        int enStart = translationsText.IndexOf("export const EN_TRANSLATIONS", StringComparison.Ordinal);
        int itStart = translationsText.IndexOf("export const IT_TRANSLATIONS", StringComparison.Ordinal);
        int endMarker = translationsText.IndexOf("export const TRANSLATIONS:", StringComparison.Ordinal);

        Assert.True(enStart >= 0 && itStart > enStart && endMarker > itStart);

        string enBlock = translationsText.Substring(enStart, itStart - enStart);
        string itBlock = translationsText.Substring(itStart, endMarker - itStart);

        var keyRegex = new Regex(@"^\s*'([^']+)':\s*'(.+)',?\s*$", RegexOptions.Multiline);
        var enKeys = keyRegex.Matches(enBlock).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        var itKeys = keyRegex.Matches(itBlock).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

        Assert.True(enKeys.Count >= 100, $"Expected comprehensive EN catalog, found {enKeys.Count} keys.");
        Assert.Equal(enKeys, itKeys);

        // Verify formatters.ts uses exact binary-to-decimal conversion factors (never just label swapping).
        string formattersText = File.ReadAllText(formattersPath);
        Assert.Contains("const KIB_TO_KB = 1024 / 1000;", formattersText);
        Assert.Contains("const MIB_TO_MB = (1024 * 1024) / 1_000_000;", formattersText);
        Assert.Contains("const GIB_TO_GB = (1024 * 1024 * 1024) / 1_000_000_000;", formattersText);
        Assert.Contains("const TIB_TO_TB = (1024 * 1024 * 1024 * 1024) / 1_000_000_000_000;", formattersText);
        Assert.Contains("formatBytesDecimalExplicit", formattersText);
        Assert.Contains("formatBytesBinaryExplicit", formattersText);
        Assert.Contains("formatLinkSpeedBits", formattersText);

        // Verify zero misleading NVAPI terminology remains in translations.
        Assert.DoesNotContain("NVAPI", translationsText, StringComparison.OrdinalIgnoreCase);

        // Verify actual component coverage across every page and hardware view (not just dictionary parity).
        string[] localizedComponents =
        [
            Path.Combine("src", "vergil-ui", "src", "components", "AppShell.tsx"),
            Path.Combine("src", "vergil-ui", "src", "components", "QuickJumpModal.tsx"),
            Path.Combine("src", "vergil-ui", "src", "components", "TelemetryMetricCard.tsx"),
            Path.Combine("src", "vergil-ui", "src", "components", "TemperatureHistoryChart.tsx"),
            Path.Combine("src", "vergil-ui", "src", "pages", "DashboardPage.tsx"),
            Path.Combine("src", "vergil-ui", "src", "pages", "HardwarePage.tsx"),
            Path.Combine("src", "vergil-ui", "src", "pages", "DiagnosticsPage.tsx"),
            Path.Combine("src", "vergil-ui", "src", "pages", "MaintenancePage.tsx"),
            Path.Combine("src", "vergil-ui", "src", "pages", "SecurityPage.tsx"),
            Path.Combine("src", "vergil-ui", "src", "pages", "ActivityPage.tsx"),
            Path.Combine("src", "vergil-ui", "src", "pages", "SettingsPage.tsx"),
            Path.Combine("src", "vergil-ui", "src", "components", "hardware", "CpuHardwareView.tsx"),
            Path.Combine("src", "vergil-ui", "src", "components", "hardware", "GpuHardwareView.tsx"),
            Path.Combine("src", "vergil-ui", "src", "components", "hardware", "MemoryStorageViews.tsx"),
            Path.Combine("src", "vergil-ui", "src", "components", "hardware", "SystemPeripheralViews.tsx")
        ];

        foreach (string relPath in localizedComponents)
        {
            string full = Path.Combine(repoRoot, relPath);
            Assert.True(File.Exists(full), $"Missing component file: {relPath}");
            string src = File.ReadAllText(full);
            Assert.Contains("useI18n", src);
        }

        // Verify native VERGIL multi-resolution .ico exists with valid ICO header.
        string icoPath = Path.Combine(repoRoot, "src", "Vergil.Desktop", "Assets", "vergil.ico");
        Assert.True(File.Exists(icoPath));
        byte[] icoBytes = File.ReadAllBytes(icoPath);
        Assert.True(icoBytes.Length > 100);
        Assert.Equal(0, icoBytes[0]);
        Assert.Equal(0, icoBytes[1]);
        Assert.Equal(1, icoBytes[2]);
        Assert.Equal(0, icoBytes[3]);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static TelemetrySnapshotEnvelope BuildTestSnapshot(
        DateTimeOffset ts,
        double? cpuTemp = 45.0,
        MetricAvailabilityState cpuTempAvail = MetricAvailabilityState.Available,
        bool hasBattery = false,
        string acStatus = "Connected",
        double? batteryPct = 90.0,
        string smartHealth = "Healthy",
        MetricAvailabilityState smartAvail = MetricAvailabilityState.Available,
        double volumeUsedPercent = 40.0,
        MonitoringServiceState serviceState = MonitoringServiceState.Running,
        int sensorErrors = 0)
    {
        TelemetryMetric Metric(string id, string unit, double? val, MetricAvailabilityState avail = MetricAvailabilityState.Available) =>
            avail == MetricAvailabilityState.Available && val.HasValue
                ? new TelemetryMetric("dev:0", id, id, val.Value, unit, ts, "Test", MetricAvailabilityState.Available)
                : TelemetryMetric.Unavailable("dev:0", id, id, unit, ts, "Test", avail);

        var inv = new HardwareInventory(
            ts,
            new OsInventory("Windows 11", "10.0.26100", "X64", ts.AddHours(-1)),
            new CpuInventory("cpu:0", "Test CPU", "Test", "X64", 8, 16, 3600, null, null, null, null, true, []),
            new MemoryInventory("mem:0", 16L * 1024 * 1024 * 1024, null, 2, []),
            [],
            new StorageInventory([], []),
            new BatteryInventory(hasBattery, hasBattery ? "bat:0" : null, null, null, null),
            [],
            false,
            []);

        var cpu = new CpuTelemetry(
            "cpu:0",
            Metric("cpu:util", "%", 25),
            Metric("cpu:temp", "°C", cpuTemp, cpuTempAvail),
            "Test",
            Metric("cpu:freq", "MHz", 3600),
            Metric("cpu:power", "W", null, MetricAvailabilityState.Unsupported),
            Metric("cpu:throttle", "", null, MetricAvailabilityState.Unsupported),
            null,
            [],
            []);

        var mem = new MemoryTelemetry(
            "mem:0",
            Metric("mem:total", "GiB", 16),
            Metric("mem:used", "GiB", 8),
            Metric("mem:avail", "GiB", 8),
            Metric("mem:util", "%", 50));

        var disk = new PhysicalDriveTelemetry(
            "disk:0",
            0,
            "Test NVMe SSD",
            "SSD",
            Metric("disk:temp", "°C", 38),
            Metric("disk:health", "%", 100),
            smartHealth,
            smartAvail,
            null,
            Metric("disk:hours", "h", 100),
            Metric("disk:read", "MiB/s", 0),
            Metric("disk:write", "MiB/s", 0),
            Metric("disk:totalread", "GiB", 10),
            Metric("disk:totalwrite", "GiB", 10),
            []);

        var vol = new LogicalVolumeTelemetry(
            "vol:c",
            "C:",
            "Windows",
            "NTFS",
            0,
            Metric("vol:total", "GiB", 500),
            Metric("vol:used", "GiB", 500 * (volumeUsedPercent / 100.0)),
            Metric("vol:free", "GiB", 500 * ((100.0 - volumeUsedPercent) / 100.0)),
            Metric("vol:util", "%", volumeUsedPercent));

        var battery = new BatteryTelemetry(
            hasBattery,
            acStatus,
            hasBattery ? (acStatus == "Connected" ? "Charging" : "Discharging") : "NotPresent",
            hasBattery ? Metric("bat:charge", "%", batteryPct) : Metric("bat:charge", "%", null, MetricAvailabilityState.Unsupported),
            Metric("bat:design", "mWh", null, MetricAvailabilityState.Unsupported),
            Metric("bat:full", "mWh", null, MetricAvailabilityState.Unsupported),
            Metric("bat:wear", "%", null, MetricAvailabilityState.Unsupported),
            Metric("bat:cycles", "cycles", null, MetricAvailabilityState.Unsupported),
            Metric("bat:rem", "s", null, MetricAvailabilityState.Unsupported),
            Metric("bat:power", "W", null, MetricAvailabilityState.Unsupported));

        return new TelemetrySnapshotEnvelope(
            CapturedAtUtc: ts,
            SampleSequence: 1,
            SamplingDurationMs: 10,
            SamplingIntervalMs: 2000,
            ServiceState: serviceState,
            SystemUptimeSeconds: 3600,
            SensorErrorCount: sensorErrors,
            Inventory: inv,
            Cpu: cpu,
            Memory: mem,
            Gpus: [],
            Storage: new StorageTelemetry([disk], [vol]),
            Cooling: new CoolingTelemetry([], [], null),
            Battery: battery,
            Network: new NetworkTelemetry(null, []),
            TotalProcessCount: 100,
            InaccessibleProcessCount: 0,
            SessionStartedUtc: ts.AddMinutes(-5),
            HistorySampleCount: 1,
            SessionStats: new Dictionary<string, MetricSessionStats>(),
            LatestHistoryPoint: new HistorySamplePoint(ts, cpuTemp, 25, null, null, 50));
    }

    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"vergil-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch { }
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Vergil.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate Vergil.slnx repository root.");
    }

    private sealed class InMemoryRunKeyBackend : IStartupRunKeyBackend
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public string? GetValue(string valueName) =>
            _values.TryGetValue(valueName, out string? v) ? v : null;

        public void SetValue(string valueName, string commandLine) =>
            _values[valueName] = commandLine;

        public void DeleteValue(string valueName) =>
            _values.Remove(valueName);
    }

    private sealed class RecordingActivitySink(List<ActivityEventCreateRequest> events) : IActivityEventSink
    {
        public void RecordEvent(ActivityEventCreateRequest request) => events.Add(request);
    }

    private sealed class DummyTelemetryProvider : IHardwareTelemetryProvider
    {
        public HardwareInventory DiscoverInventory(CancellationToken cancellationToken)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return new HardwareInventory(
                now,
                new OsInventory("Windows 11", "10.0.26100", "X64", now.AddHours(-1)),
                new CpuInventory("cpu:0", "Dummy CPU", "Test", "X64", 4, 8, 3000, null, null, null, null, true, []),
                new MemoryInventory("mem:0", 16L * 1024 * 1024 * 1024, null, 2, []),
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
            TelemetrySnapshotEnvelope env = BuildTestSnapshot(DateTimeOffset.UtcNow) with
            {
                SampleSequence = sampleSequence,
                SamplingIntervalMs = samplingIntervalMs
            };
            return new FullMonitoringCycleResult(env, new ProcessTelemetry(DateTimeOffset.UtcNow, 0, 0, []));
        }

        public void Dispose() { }
    }
}
