using System.IO;
using System.Text;
using System.Text.Json;
using Vergil.Core.Contracts;
using Vergil.Core.Diagnostics;
using Vergil.Core.Messaging;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Core.Telemetry;
using Vergil.Desktop.Services;
using Vergil.Elevated;
using Vergil.Infrastructure;
using Vergil.Infrastructure.Hardware;
using Vergil.Infrastructure.Persistence;
using Vergil.Infrastructure.Security;
using Xunit;

namespace Vergil.Tests;

/// <summary>
/// Focused Task 010B regression tests covering:
/// 1. Capability-aware hardware telemetry & unsupported vs temporarily unavailable sensor states
/// 2. Conservative CHKDSK exit code 3 classification & preservation of final diagnostic summaries
/// 3. Strictly allowlisted native Windows tool navigation
/// 4. Complete WinGet camelCase confirmation-to-execution flow, failure states & progress reporting
/// 5. Residual Italian localization coverage in rendered components
/// </summary>
public sealed class AcceptanceFixesTests
{
    private const string TrustedOrigin = "https://app.vergil.local/index.html";

    // -------------------------------------------------------------------------
    // 1 & 2. Capability-aware hardware states: Unsupported vs TemporarilyUnavailable
    // -------------------------------------------------------------------------

    [Fact]
    public void CpuMonitor_DistinguishesIntelUnsupported_FromAmdStandardAccessDenied_AndAdvancedUnsupported()
    {
        var monitor = new CpuMonitor();
        var now = DateTimeOffset.UtcNow;
        int errs = 0;

        var intelInv = new CpuInventory("cpu:0", "Intel Core i7-13700H", "GenuineIntel", "x64", 14, 20, 2400, null, null, null, null, null,
            [new CpuCoreMapping(0, [0, 1])]);
        var amdInv = new CpuInventory("cpu:0", "AMD Ryzen 7 7840HS", "AuthenticAMD", "x64", 8, 16, 3800, null, null, null, null, null,
            [new CpuCoreMapping(0, [0, 1])]);

        // Intel in Standard Mode -> permanently Unsupported (no driverless Intel MSR provider in VERGIL)
        CpuTelemetry intelStd = monitor.Sample(intelInv, now, advanced: null, ref errs);
        Assert.Equal(MetricAvailabilityState.Unsupported, intelStd.Temperature.Availability);
        Assert.Equal(MetricAvailabilityState.Unsupported, intelStd.PackagePower.Availability);
        Assert.Equal(MetricAvailabilityState.Unsupported, intelStd.ThermalThrottling.Availability);

        // AMD in Standard Mode -> AccessDenied (may be readable via AMD ADL2 in Advanced Mode)
        CpuTelemetry amdStd = monitor.Sample(amdInv, now, advanced: null, ref errs);
        Assert.Equal(MetricAvailabilityState.AccessDenied, amdStd.Temperature.Availability);
        Assert.Equal(MetricAvailabilityState.AccessDenied, amdStd.PackagePower.Availability);

        // AMD in Advanced Mode when ADL2 did not expose CPU temp/power -> confirmed Unsupported
        var advancedNoCpu = new AdvancedSensorSnapshotPayload(
            now, IsPawnIoAvailable: false,
            CpuTemperatureC: null, CpuTemperatureSource: null,
            CpuPackagePowerW: null, CpuPowerSource: null,
            CpuThermalThrottling: null, Gpus: [], StorageSmart: [], Fans: [], DiagnosticsNotes: []);
        CpuTelemetry amdAdvMissing = monitor.Sample(amdInv, now, advancedNoCpu, ref errs);
        Assert.Equal(MetricAvailabilityState.Unsupported, amdAdvMissing.Temperature.Availability);
        Assert.Equal(MetricAvailabilityState.Unsupported, amdAdvMissing.PackagePower.Availability);
    }

    [Fact]
    public void GpuMonitor_DistinguishesUnsupportedIntegratedGpu_FromSleepingOrPassiveDedicatedGpu()
    {
        var monitor = new GpuMonitor();
        var now = DateTimeOffset.UtcNow;
        int errs = 0;

        var igpu = new GpuDeviceInfo(
            "gpu:0", "Intel(R) Iris(R) Xe Graphics", "Intel", GpuAdapterKind.Integrated,
            "0x00000000:0x00001001", 128L * 1024 * 1024, 8L * 1024 * 1024 * 1024, "31.0.101.5000", "2025-01-01",
            true, "Passive only");
        var dgpu = new GpuDeviceInfo(
            "gpu:1", "NVIDIA GeForce RTX 4060 Laptop GPU", "NVIDIA", GpuAdapterKind.Dedicated,
            "0x00000000:0x00002002", 8L * 1024 * 1024 * 1024, 8L * 1024 * 1024 * 1024, "566.03", "2025-01-01",
            true, "Passive only");

        // Standard Mode: Intel iGPU vendor sensors are permanently Unsupported, while NVIDIA dGPU is TemporarilyUnavailable (passive)
        IReadOnlyList<GpuTelemetry> stdResults = monitor.Sample([igpu, dgpu], now, advanced: null, ref errs);
        Assert.Equal(2, stdResults.Count);

        GpuTelemetry stdIgpu = stdResults[0];
        Assert.Equal(MetricAvailabilityState.Unsupported, stdIgpu.Temperature.Availability);
        Assert.Equal(MetricAvailabilityState.Unsupported, stdIgpu.CoreFrequency.Availability);
        Assert.Equal(MetricAvailabilityState.Unsupported, stdIgpu.Power.Availability);
        Assert.Equal(MetricAvailabilityState.Unsupported, stdIgpu.FanSpeed.Availability);

        GpuTelemetry stdDgpu = stdResults[1];
        Assert.Equal(MetricAvailabilityState.TemporarilyUnavailable, stdDgpu.Temperature.Availability);
        Assert.Equal(MetricAvailabilityState.TemporarilyUnavailable, stdDgpu.CoreFrequency.Availability);
        Assert.Equal(MetricAvailabilityState.TemporarilyUnavailable, stdDgpu.Power.Availability);

        // Advanced Mode with sleeping dGPU (D3): dGPU remains TemporarilyUnavailable (NEVER hidden as Unsupported!)
        var sleepingAdv = new AdvancedSensorSnapshotPayload(
            now, false, null, null, null, null, null,
            Gpus:
            [
                new ElevatedGpuSensorReading(
                    Name: "NVIDIA GeForce RTX 4060 Laptop GPU",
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
                    DataSource: "NVML")
            ],
            StorageSmart: [], Fans: [], DiagnosticsNotes: []);

        IReadOnlyList<GpuTelemetry> sleepResults = monitor.Sample([igpu, dgpu], now, sleepingAdv, ref errs);
        Assert.Equal(MetricAvailabilityState.TemporarilyUnavailable, sleepResults[1].Temperature.Availability);
        Assert.Contains("D3 sleep", sleepResults[1].Temperature.Reason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Advanced Mode with active dGPU returning Temp + Clock + Power, but no Hotspot/Fan -> active sensors Available, missing ones Unsupported
        var activeAdv = new AdvancedSensorSnapshotPayload(
            now, false, null, null, null, null, null,
            Gpus:
            [
                new ElevatedGpuSensorReading(
                    Name: "NVIDIA GeForce RTX 4060 Laptop GPU",
                    Vendor: "NVIDIA",
                    IsDedicated: true,
                    WasSkippedAsAsleep: false,
                    TemperatureC: 54.0,
                    HotspotTemperatureC: null,
                    UtilizationPercent: 35.0,
                    CoreClockMHz: 1830.0,
                    MemoryClockMHz: 8000.0,
                    PowerW: 42.5,
                    FanSpeedRpm: null,
                    DataSource: "NVIDIA NVML")
            ],
            StorageSmart: [], Fans: [], DiagnosticsNotes: []);

        IReadOnlyList<GpuTelemetry> activeResults = monitor.Sample([igpu, dgpu], now, activeAdv, ref errs);
        Assert.Equal(MetricAvailabilityState.Available, activeResults[1].Temperature.Availability);
        Assert.Equal(54.0, activeResults[1].Temperature.Value);
        Assert.Equal(MetricAvailabilityState.Available, activeResults[1].Power.Availability);
        Assert.Equal(MetricAvailabilityState.Unsupported, activeResults[1].HotspotTemperature.Availability);
        Assert.Equal(MetricAvailabilityState.Unsupported, activeResults[1].FanSpeed.Availability);
    }

    // -------------------------------------------------------------------------
    // 3 & 4. CHKDSK Exit Code 3 & Preserving Final Diagnostic Summary
    // -------------------------------------------------------------------------

    [Fact]
    public void ChkdskClassifier_TreatsExitCode3Conservatively_DistinguishingIncompleteInconclusiveAndFindings()
    {
        // 1. Exit code 3 with incomplete / locked volume -> Inconclusive (NOT confirmed corruption!)
        ClassifiedDiagnosticOutput incomplete = DiagnosticOutputClassifier.ClassifyChkdskReadOnly(
            "C:", 3,
            "The type of the file system is NTFS.\nCannot lock current drive.\nChkdsk cannot run because the volume is in use by another process.",
            null);
        Assert.Equal(DiagnosticCheckStatus.Inconclusive, incomplete.Status);
        Assert.Contains("does not confirm", incomplete.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(incomplete.Findings, f =>
            (f.Recommendation ?? string.Empty).Contains("Back up", StringComparison.OrdinalIgnoreCase)
            && (f.Recommendation ?? string.Empty).Contains("Error checking", StringComparison.OrdinalIgnoreCase));

        // 2. Exit code 3 with generic/truncated progress output and no explicit error phrase -> Inconclusive (NOT FindingsDetected!)
        ClassifiedDiagnosticOutput genericExit3 = DiagnosticOutputClassifier.ClassifyChkdskReadOnly(
            "C:", 3,
            "Stage 1: Examining basic file system structure...\nStage 2: Examining file name linkage...",
            null);
        Assert.Equal(DiagnosticCheckStatus.Inconclusive, genericExit3.Status);
        Assert.Contains("without confirmed filesystem corruption", genericExit3.Summary, StringComparison.OrdinalIgnoreCase);

        // 3. Exit code 3 with explicit confirmed problem text -> FindingsDetected with active-volume caveat & backup guidance
        ClassifiedDiagnosticOutput explicitError = DiagnosticOutputClassifier.ClassifyChkdskReadOnly(
            "C:", 3,
            "Stage 1 complete.\nWindows found problems with the file system.\nRun CHKDSK with the /F option to correct these.",
            null);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, explicitError.Status);
        Assert.Contains(explicitError.Findings, f =>
            f.Detail.Contains("active writes", StringComparison.OrdinalIgnoreCase)
            && (f.Recommendation ?? string.Empty).Contains("Back up", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task BoundedOutputCapture_PreservesOpeningContextAndFinalDiagnosticSummaryTail()
    {
        string opening = "The type of the file system is NTFS.\nWARNING! /F parameter not specified.\nRunning CHKDSK in read-only mode.\n";
        string noisyMiddle = new string('P', 120_000);
        string finalSummary = "\nWindows has scanned the file system and found no problems.\nNo further action is required.\n";
        string fullOutput = opening + noisyMiddle + finalSummary;

        // 1. DiagnosticOutputClassifier.TruncatePreservingHeadAndTail
        string excerpt = DiagnosticOutputClassifier.TruncatePreservingHeadAndTail(fullOutput, 4000);
        Assert.True(excerpt.Length <= 4000);
        Assert.Contains("The type of the file system is NTFS.", excerpt, StringComparison.Ordinal);
        Assert.Contains("Windows has scanned the file system and found no problems.", excerpt, StringComparison.Ordinal);
        Assert.Contains("No further action is required.", excerpt, StringComparison.Ordinal);
        Assert.Contains(DiagnosticOutputClassifier.MiddleTruncationMarker.Trim(), excerpt, StringComparison.Ordinal);

        // 2. ElevatedDiagnosticRunner.ReadBoundedAsync (32 KiB limit over 120 KiB+ stream)
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(fullOutput));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string captured = await ElevatedDiagnosticRunner.ReadBoundedAsync(reader, 32 * 1024);

        Assert.True(captured.Length <= 32 * 1024 + 128);
        Assert.Contains("The type of the file system is NTFS.", captured, StringComparison.Ordinal);
        Assert.Contains("Windows has scanned the file system and found no problems.", captured, StringComparison.Ordinal);
        Assert.Contains("No further action is required.", captured, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 5. Restricted Native Windows Tool Navigation
    // -------------------------------------------------------------------------

    [Fact]
    public void NativeWindowsToolNavigation_AllowsValidatedTargetsWithFallback_AndRejectsDisallowedInputs()
    {
        string? propsPath = null;
        string? launchedExe = null;
        IReadOnlyList<string>? launchedArgs = null;
        bool simulatePropsFailure = false;

        var launcher = new WindowsNativeToolLauncher(
            openPropertiesOverride: path =>
            {
                propsPath = path;
                return !simulatePropsFailure;
            },
            launchProcessOverride: (exe, args) =>
            {
                launchedExe = exe;
                launchedArgs = args;
                return true;
            },
            localVolumeExistsCheck: root => root.Equals(@"C:\", StringComparison.OrdinalIgnoreCase));

        var host = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            nativeToolLauncher: launcher);

        // Valid volumeProperties via Shell API
        using (var okDoc = JsonDocument.Parse(host.HandleWebMessage(
            TrustedOrigin,
            "{\"action\":\"system:openNativeTool\",\"toolTarget\":\"volumeProperties\",\"volumeLetter\":\"C:\",\"requestId\":\"t1\"}")))
        {
            Assert.True(okDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(@"C:\", propsPath);
            Assert.False(okDoc.RootElement.GetProperty("payload").GetProperty("usedFallback").GetBoolean());
        }

        // Fallback to explorer.exe when Shell properties dialog fails
        simulatePropsFailure = true;
        using (var fbDoc = JsonDocument.Parse(host.HandleWebMessage(
            TrustedOrigin,
            "{\"action\":\"system:openNativeTool\",\"toolTarget\":\"volumeProperties\",\"volumeLetter\":\"C:\",\"requestId\":\"t2\"}")))
        {
            Assert.True(fbDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(fbDoc.RootElement.GetProperty("payload").GetProperty("usedFallback").GetBoolean());
            Assert.EndsWith("explorer.exe", launchedExe, StringComparison.OrdinalIgnoreCase);
            Assert.Equal([@"C:\"], launchedArgs);
        }

        // Reject arbitrary tool target, repair command, volume injection, UNC path, nonexistent drive
        string[] disallowedPayloads =
        [
            "{\"action\":\"system:openNativeTool\",\"toolTarget\":\"chkdskRepair\",\"volumeLetter\":\"C:\"}",
            "{\"action\":\"system:openNativeTool\",\"toolTarget\":\"powershell\"}",
            "{\"action\":\"system:openNativeTool\",\"toolTarget\":\"volumeProperties\",\"volumeLetter\":\"C: /f /r\"}",
            "{\"action\":\"system:openNativeTool\",\"toolTarget\":\"volumeProperties\",\"volumeLetter\":\"\\\\\\\\server\\\\share\"}",
            "{\"action\":\"system:openNativeTool\",\"toolTarget\":\"volumeProperties\",\"volumeLetter\":\"Z:\"}",
            "{\"action\":\"system:openNativeTool\",\"toolTarget\":\"volumeProperties\"}"
        ];

        foreach (string bad in disallowedPayloads)
        {
            using var badDoc = JsonDocument.Parse(host.HandleWebMessage(TrustedOrigin, bad));
            Assert.False(badDoc.RootElement.GetProperty("ok").GetBoolean());
        }

        // Valid fixed System32 Event Viewer
        launchedExe = null;
        launchedArgs = null;
        using (var evDoc = JsonDocument.Parse(host.HandleWebMessage(
            TrustedOrigin,
            "{\"action\":\"system:openNativeTool\",\"toolTarget\":\"eventViewer\",\"requestId\":\"t3\"}")))
        {
            Assert.True(evDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.EndsWith("mmc.exe", launchedExe, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(launchedArgs);
            Assert.Single(launchedArgs!);
            Assert.EndsWith("eventvwr.msc", launchedArgs![0], StringComparison.OrdinalIgnoreCase);
        }
    }

    // -------------------------------------------------------------------------
    // 6 & 7. WinGet Full CamelCase Confirmation-to-Execution & Failure States
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WinGetHostBridgeFlow_DeserializesCamelCasePayload_ExecutesExactArgs_AndPersistsResultAndActivity()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"vergil_test_010b_{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            var runner = new FakeWinGetInstallRunner(delayMs: 120, upgradeExitCode: 0, upgradeStdOut: "Successfully installed");
            using var secService = new SecurityUpdateService(
                new FakeActiveDefenderProvider(),
                new FakeStubElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: runner);

            // Step 1: Discover updates first
            WinGetDiscoveryResult disc = secService.DiscoverWinGetUpdates();
            Assert.True(disc.Succeeded);
            Assert.Single(disc.Updates);

            var host = new WebViewHostSecurity(
                new FoundationMetadataProvider(),
                securityUpdateService: secService);

            // Step 2: Send EXACT camelCase JSON emitted by SecurityPage.tsx through strict WebViewHostSecurity
            string camelCaseRequest =
                "{\"action\":\"updates:installSelected\",\"packages\":[{\"packageId\":\"Contoso.Editor\",\"source\":\"winget\",\"targetVersion\":\"2.4.1\"}],\"confirmed\":true,\"requestId\":\"req-wg-1\"}";

            using (var startDoc = JsonDocument.Parse(host.HandleWebMessage(TrustedOrigin, camelCaseRequest)))
            {
                Assert.True(startDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("req-wg-1", startDoc.RootElement.GetProperty("requestId").GetString());
                Assert.True(startDoc.RootElement.GetProperty("payload").GetProperty("started").GetBoolean());
            }

            // Duplicate concurrent submission while running MUST be rejected
            using (var dupDoc = JsonDocument.Parse(host.HandleWebMessage(TrustedOrigin, camelCaseRequest)))
            {
                Assert.False(dupDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Contains("running", dupDoc.RootElement.GetProperty("error").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }

            // Wait for background mocked execution to finish
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (secService.GetStateSnapshot().Progress.IsRunning && DateTime.UtcNow < deadline)
            {
                await Task.Delay(30);
            }

            SecurityAndUpdatesStateSnapshot finalState = secService.GetStateSnapshot();
            Assert.False(finalState.Progress.IsRunning);
            Assert.Single(finalState.RecentResults);
            Assert.Equal(SecurityOperationStatus.Completed, finalState.RecentResults[0].Status);
            Assert.False(finalState.RecentResults[0].UsedElevation);
            Assert.Equal("2.4.1", finalState.RecentResults[0].InstalledVersionAfter);

            // Verify exact standard-user winget upgrade arguments (zero forbidden flags)
            Assert.NotNull(runner.LastUpgradeArgs);
            Assert.Equal(
                ["upgrade", "--id", "Contoso.Editor", "--exact", "--source", "winget", "--version", "2.4.1"],
                runner.LastUpgradeArgs);

            await store.FlushAsync();
            IReadOnlyList<SecurityOperationResult> persisted = store.QueryRecentSecurityUpdateResults(10);
            Assert.Single(persisted);
            Assert.Equal("Contoso.Editor", persisted[0].TargetId);

            ActivityLogPageResult activity = store.QueryActivityEvents(new ActivityLogQuery(Category: "security", PageSize: 10));
            Assert.Contains(activity.Items, e => e.EventType == "winget:packageUpdate" && e.Result == ActivityResult.Success);
        }
        finally
        {
            TryDeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task WinGetHostBridgeFlow_SurfacesVisibleFailureState_NeverMisleadingSuccess_AndEnforcesValidation()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"vergil_test_010b_fail_{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            var runner = new FakeWinGetInstallRunner(
                delayMs: 20,
                upgradeExitCode: unchecked((int)0x8A150010),
                upgradeStdOut: string.Empty,
                upgradeStdErr: "Installer failed with error.",
                launchError: "WinGet execution blocked: signature mismatch");

            using var secService = new SecurityUpdateService(
                new FakeActiveDefenderProvider(),
                new FakeStubElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: runner);

            _ = secService.DiscoverWinGetUpdates();

            var host = new WebViewHostSecurity(
                new FoundationMetadataProvider(),
                securityUpdateService: secService);

            // Unconfirmed request rejected visibly
            using (var unconf = JsonDocument.Parse(host.HandleWebMessage(
                TrustedOrigin,
                "{\"action\":\"updates:installSelected\",\"packages\":[{\"packageId\":\"Contoso.Editor\",\"source\":\"winget\",\"targetVersion\":\"2.4.1\"}],\"confirmed\":false}")))
            {
                Assert.False(unconf.RootElement.GetProperty("ok").GetBoolean());
                Assert.Contains("confirmation", unconf.RootElement.GetProperty("error").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }

            // Confirmed request with failing launch -> transitions cleanly to Failed (never Completed!)
            using (var startDoc = JsonDocument.Parse(host.HandleWebMessage(
                TrustedOrigin,
                "{\"action\":\"updates:installSelected\",\"packages\":[{\"packageId\":\"Contoso.Editor\",\"source\":\"winget\",\"targetVersion\":\"2.4.1\"}],\"confirmed\":true}")))
            {
                Assert.True(startDoc.RootElement.GetProperty("ok").GetBoolean());
            }

            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (secService.GetStateSnapshot().Progress.IsRunning && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
            }

            SecurityAndUpdatesStateSnapshot state = secService.GetStateSnapshot();
            Assert.False(state.Progress.IsRunning);
            Assert.Null(state.Progress.ProgressPercent); // Must NOT claim 100% success on failure
            Assert.Single(state.RecentResults);
            Assert.Equal(SecurityOperationStatus.Failed, state.RecentResults[0].Status);
            Assert.Contains("signature mismatch", state.RecentResults[0].Summary, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("1 failed", state.Progress.StatusMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDb(dbPath);
        }
    }

    // -------------------------------------------------------------------------
    // 8. Rendered Component Capability & Residual Localization Coverage
    // -------------------------------------------------------------------------

    [Fact]
    public void RenderedFrontendComponents_WireCapabilityAwareHelpers_InlineWinGetErrors_AndZeroHardcodedDisclosures()
    {
        string uiSrc = LocateUiSrcDirectory();

        string cpuView = File.ReadAllText(Path.Combine(uiSrc, "components", "hardware", "CpuHardwareView.tsx"));
        string gpuView = File.ReadAllText(Path.Combine(uiSrc, "components", "hardware", "GpuHardwareView.tsx"));
        string periphView = File.ReadAllText(Path.Combine(uiSrc, "components", "hardware", "SystemPeripheralViews.tsx"));
        string dashView = File.ReadAllText(Path.Combine(uiSrc, "pages", "DashboardPage.tsx"));
        string diagView = File.ReadAllText(Path.Combine(uiSrc, "pages", "DiagnosticsPage.tsx"));
        string maintView = File.ReadAllText(Path.Combine(uiSrc, "pages", "MaintenancePage.tsx"));
        string secView = File.ReadAllText(Path.Combine(uiSrc, "pages", "SecurityPage.tsx"));
        string shellView = File.ReadAllText(Path.Combine(uiSrc, "components", "AppShell.tsx"));
        string capsHelper = File.ReadAllText(Path.Combine(uiSrc, "utils", "sensorCapabilities.ts"));
        string domainLoc = File.ReadAllText(Path.Combine(uiSrc, "i18n", "domainLocalizer.ts"));

        // Adaptive hardware helpers wired across CPU, GPU, Cooling, Dashboard
        Assert.Contains("availability === 'Unsupported'", capsHelper, StringComparison.Ordinal);
        Assert.Contains("getCpuCapabilitySummary", cpuView, StringComparison.Ordinal);
        Assert.Contains("adaptiveGridClass", cpuView, StringComparison.Ordinal);
        Assert.Contains("getGpuCapabilitySummary", gpuView, StringComparison.Ordinal);
        Assert.Contains("cap.showExtendedPanel", gpuView, StringComparison.Ordinal);
        Assert.Contains("getCoolingCapabilitySummary", periphView, StringComparison.Ordinal);
        Assert.Contains("cap.showFanPanel", periphView, StringComparison.Ordinal);
        Assert.Contains("shouldShowTemperatureChart", dashView, StringComparison.Ordinal);

        // Native Windows tool navigation wired in Diagnostics without automatic repair
        Assert.Contains("openNativeWindowsTool", diagView, StringComparison.Ordinal);
        Assert.Contains("'volumeProperties'", diagView, StringComparison.Ordinal);
        Assert.Contains("onOpenMaintenanceReview", diagView, StringComparison.Ordinal);

        // WinGet inline feedback and progress scroll wired in SecurityPage
        Assert.Contains("winGetInlineFeedback", secView, StringComparison.Ordinal);
        Assert.Contains("progressBannerRef", secView, StringComparison.Ordinal);

        // Residual hardcoded English disclosures removed from SecurityPage
        Assert.DoesNotContain("Network & installer disclosure:", secView, StringComparison.Ordinal);
        Assert.DoesNotContain("Registered Windows Security Center Antivirus Products", secView, StringComparison.Ordinal);
        Assert.DoesNotContain("Bounded Command Output Excerpt", secView, StringComparison.Ordinal);
        Assert.DoesNotContain("Close review", secView, StringComparison.Ordinal);

        // Render-time localization wired across Diagnostics, Maintenance, Security, AppShell
        Assert.Contains("localizeDiagnosticCheckDef", diagView, StringComparison.Ordinal);
        Assert.Contains("localizeDiagnosticFinding", diagView, StringComparison.Ordinal);
        Assert.Contains("localizeMaintenanceOpDef", maintView, StringComparison.Ordinal);
        Assert.Contains("localizeRuntimeText", secView, StringComparison.Ordinal);
        Assert.Contains("sev.${item.severity}", shellView, StringComparison.Ordinal);
        Assert.Contains("IT_DIAGNOSTIC_CHECKS", domainLoc, StringComparison.Ordinal);
        Assert.Contains("IT_MAINTENANCE_OPS", domainLoc, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Test Doubles & Helpers
    // -------------------------------------------------------------------------

    private static string LocateUiSrcDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "vergil-ui", "src");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Unable to locate src/vergil-ui/src from test base directory.");
    }

    private static void TryDeleteDb(string path)
    {
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            try { if (File.Exists(path + suffix)) File.Delete(path + suffix); } catch { }
        }
    }

    private sealed class FakeActiveDefenderProvider : IDefenderStatusProvider
    {
        public DefenderStatus GetDefenderStatus() => new(
            CapturedAtUtc: DateTimeOffset.UtcNow,
            ProtectionState: DefenderProtectionState.Active,
            Summary: "Microsoft Defender is active.",
            RunningMode: "Normal",
            ServiceEnabled: true,
            AntivirusEnabled: true,
            RealTimeProtectionEnabled: true,
            BehaviorMonitorEnabled: true,
            TamperProtected: true,
            SignatureVersion: "1.425.10.0",
            SignatureLastUpdatedUtc: DateTimeOffset.UtcNow.AddHours(-1),
            LastQuickScanUtc: DateTimeOffset.UtcNow.AddDays(-1),
            LastFullScanUtc: null,
            RegisteredProducts: [new RegisteredAntivirusProduct("Windows Defender", true, true, true)],
            DataSource: "Fake",
            UsedElevatedAccess: false);
    }

    private sealed class FakeStubElevatedClient : IElevatedDiagnosticsClient
    {
        public bool IsElevatedHelperConnected => false;
        public bool EnsureElevatedForDiagnostics(out string? errorMessage) { errorMessage = "Not used"; return false; }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? job, out string? errorMessage)
        { job = null; errorMessage = "Not used"; return false; }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? status, out string? errorMessage)
        { status = null; errorMessage = "Not used"; return false; }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? result, out string? errorMessage)
        { result = null; errorMessage = "Not used"; return false; }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation) =>
            new(PrivilegedOperationStartOutcome.NotStarted, operation, "accept-fixture", DateTimeOffset.UtcNow, Error: "Not used");
    }

    private sealed class FakeWinGetInstallRunner : ISecurityCommandRunner
    {
        private readonly int _delayMs;
        private readonly int _upgradeExitCode;
        private readonly string _upgradeStdOut;
        private readonly string _upgradeStdErr;
        private readonly string? _launchError;
        private string _installedVersion = "2.3.0";

        public IReadOnlyList<string>? LastUpgradeArgs { get; private set; }

        public FakeWinGetInstallRunner(
            int delayMs,
            int upgradeExitCode,
            string upgradeStdOut,
            string upgradeStdErr = "",
            string? launchError = null)
        {
            _delayMs = delayMs;
            _upgradeExitCode = upgradeExitCode;
            _upgradeStdOut = upgradeStdOut;
            _upgradeStdErr = upgradeStdErr;
            _launchError = launchError;
        }

        public string? ResolveWinGetExecutable() => @"C:\Users\Test\AppData\Local\Microsoft\WindowsApps\winget.exe";
        public string? TryReadInstalledWinGetPackageVersion() => "v1.29.380.0";

        public CommandExecutionOutput RunProcess(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            if (arguments.Count >= 2 && arguments[0] == "upgrade" && arguments[1] == "--disable-interactivity")
            {
                const string table =
                    "Name             Id              Version  Available  Source\n" +
                    "-----------------------------------------------------------\n" +
                    "Contoso Editor   Contoso.Editor  2.3.0    2.4.1      winget\n" +
                    "1 upgrades available.\n";
                return new CommandExecutionOutput(true, 0, table, string.Empty);
            }

            if (arguments.Count >= 3 && arguments[0] == "list" && arguments[1] == "--id")
            {
                string table =
                    "Name             Id              Version  Source\n" +
                    "------------------------------------------------\n" +
                    $"Contoso Editor   {arguments[2],-14}  {_installedVersion,-7}  winget\n";
                return new CommandExecutionOutput(true, 0, table, string.Empty);
            }

            if (arguments.Count >= 2 && arguments[0] == "upgrade" && arguments[1] == "--id")
            {
                LastUpgradeArgs = arguments.ToList();
                if (_delayMs > 0) Thread.Sleep(_delayMs);
                if (!string.IsNullOrWhiteSpace(_launchError))
                {
                    return new CommandExecutionOutput(false, -1, string.Empty, _upgradeStdErr, _launchError);
                }
                if (_upgradeExitCode == 0)
                {
                    _installedVersion = "2.4.1";
                }
                return new CommandExecutionOutput(true, _upgradeExitCode, _upgradeStdOut, _upgradeStdErr);
            }

            return new CommandExecutionOutput(true, 0, "v1.29.380.0", string.Empty);
        }
    }
}
