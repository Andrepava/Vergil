using System.IO;
using System.Text.Json;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;
using Microsoft.Data.Sqlite;
using Vergil.Core.Contracts;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Desktop.Services;
using Vergil.Elevated;
using Vergil.Infrastructure;
using Vergil.Infrastructure.Notifications;
using Vergil.Infrastructure.Persistence;
using Vergil.Infrastructure.Security;
using Xunit;

namespace Vergil.Tests;

public sealed class SecurityAndUpdatesTests
{
    private const string ValidToken = "FEDCBA9876543210FEDCBA9876543210FEDCBA9876543210FEDCBA9876543210";
    private const int ExpectedPid = 8181;

    // -------------------------------------------------------------------------
    // 1. Defender Availability, Third-Party AV Restrictions & Simulated Execution
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(DefenderProtectionState.Active, true)]
    [InlineData(DefenderProtectionState.Passive, false)]
    [InlineData(DefenderProtectionState.ReplacedByThirdParty, false)]
    [InlineData(DefenderProtectionState.Disabled, false)]
    [InlineData(DefenderProtectionState.Unavailable, false)]
    [InlineData(DefenderProtectionState.UnknownOrContradictory, false)]
    public void DefenderAvailability_AllowsActionsOnlyWhenActive_AndExplainsRestrictions(
        DefenderProtectionState state, bool expectedAllowed)
    {
        var status = MakeDefenderStatus(state);
        DefenderActionAvailability avail = SecurityUpdateValidator.EvaluateDefenderAvailability(status);

        Assert.Equal(expectedAllowed, avail.CanUpdateSignatures);
        Assert.Equal(expectedAllowed, avail.CanRunQuickScan);
        if (!expectedAllowed)
        {
            Assert.False(string.IsNullOrWhiteSpace(avail.DisabledReason));
        }
    }

    [Fact]
    public void DefenderExecution_BlockedWhenReplacedByThirdPartyAv_BothInServiceAndElevatedRunner()
    {
        var thirdPartyDefender = new StubDefenderProvider(MakeDefenderStatus(DefenderProtectionState.ReplacedByThirdParty));
        var fakeElevated = new FakeSecurityElevatedClient();
        var fakeRunner = new FakeSecurityCommandRunner();

        using var service = new SecurityUpdateService(thirdPartyDefender, fakeElevated, commandRunner: fakeRunner);

        SecurityActionStartResponse sigResp = service.StartDefenderAction(SecurityActionIds.DefenderUpdateSignatures, confirmed: true);
        Assert.False(sigResp.Started);
        Assert.Contains("third-party", sigResp.Message, StringComparison.OrdinalIgnoreCase);

        SecurityActionStartResponse scanResp = service.StartDefenderAction(SecurityActionIds.DefenderQuickScan, confirmed: true);
        Assert.False(scanResp.Started);
        Assert.Empty(fakeRunner.Invocations);
        Assert.Equal(0, fakeElevated.StartCalls);

        // Defense in depth: ElevatedDiagnosticRunner ALSO rejects when Defender is not Active
        using var elevatedRunner = new ElevatedDiagnosticRunner(
            servicingLogDirectory: Path.Combine(Path.GetTempPath(), $"vergil-def-test-{Guid.NewGuid():N}"),
            defenderStatusCheck: () => MakeDefenderStatus(DefenderProtectionState.ReplacedByThirdParty));

        Assert.Throws<InvalidOperationException>(() =>
            elevatedRunner.StartJob(PrivilegedOperations.SecDefenderQuickScan, null));
    }

    [Fact]
    public async Task DefenderExecution_RequiresConfirmation_RequiresNativeAuthorizerOnAccessDenied_AndRefreshesStatus()
    {
        var defenderProvider = new StubDefenderProvider(MakeDefenderStatus(DefenderProtectionState.Active, sigVersion: "1.421.1.0"));
        var fakeElevated = new FakeSecurityElevatedClient();
        var fakeRunner = new FakeSecurityCommandRunner
        {
            // Simulate standard-user Access Denied (0x80041003) -> V-06: MUST NOT fall back to elevated PowerShell!
            NextPowerShellOutput = new CommandExecutionOutput(true, 1, string.Empty, "Access denied (0x80041003)")
        };

        using var service = new SecurityUpdateService(defenderProvider, fakeElevated, commandRunner: fakeRunner);

        // Unconfirmed rejected
        Assert.False(service.StartDefenderAction(SecurityActionIds.DefenderUpdateSignatures, confirmed: false).Started);

        // Missing native authorization prevents fallback and status is refreshed afterward.
        int callsBefore = defenderProvider.QueryCount;
        SecurityActionStartResponse started = service.StartDefenderAction(SecurityActionIds.DefenderUpdateSignatures, confirmed: true);
        Assert.True(started.Started);
        await WaitForSecurityIdleAsync(service);

        Assert.Equal(0, fakeElevated.StartCalls); // No native authorization available.
        Assert.True(defenderProvider.QueryCount >= callsBefore + 2); // Pre-check + post-completion refresh

        var latest = Assert.Single(service.GetStateSnapshot().RecentResults);
        Assert.Equal(SecurityOperationStatus.Unavailable, latest.Status);
        Assert.False(latest.UsedElevation);
        Assert.Contains("native authorization is unavailable", latest.Summary, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    [Theory]
    [InlineData(SecurityActionIds.DefenderUpdateSignatures, true, true, false, SecurityOperationStatus.Completed)]
    [InlineData(SecurityActionIds.DefenderQuickScan, true, true, false, SecurityOperationStatus.Completed)]
    [InlineData(SecurityActionIds.DefenderQuickScan, true, true, true, SecurityOperationStatus.Unavailable)]
    [InlineData(SecurityActionIds.DefenderQuickScan, true, false, false, SecurityOperationStatus.Skipped)]
    [InlineData(SecurityActionIds.DefenderUpdateSignatures, false, true, false, SecurityOperationStatus.Completed)]
    [InlineData(SecurityActionIds.DefenderQuickScan, false, true, false, SecurityOperationStatus.Completed)]
    public async Task DefenderDispatch_UsesOnlyAuthorizedScopeAndRecordsOutcome(string action, bool accessDenied,
        bool approve, bool uacDenied, SecurityOperationStatus expected)
    {
        var provider = new StubDefenderProvider(MakeDefenderStatus(DefenderProtectionState.Active)) { FreshAfterAction = true };
        var client = new FakeSecurityElevatedClient { UacDenied = uacDenied };
        var authorization = new DefenderAuthorizer(approve);
        var runner = new FakeSecurityCommandRunner { NextPowerShellOutput = new(true, accessDenied ? 5 : 0, "", "") };
        using var service = new SecurityUpdateService(provider, client, commandRunner: runner, mutationAuthorizer: authorization);
        Assert.True(service.StartDefenderAction(action, true).Started);
        await WaitForSecurityIdleAsync(service);
        var result = Assert.Single(service.GetStateSnapshot().RecentResults);
        string operation = action == SecurityActionIds.DefenderQuickScan
            ? PrivilegedOperations.SecDefenderQuickScan : PrivilegedOperations.SecDefenderUpdateSignatures;
        Assert.Equal(expected, result.Status);
        Assert.Equal(accessDenied ? operation : null, authorization.Authorized);
        Assert.Equal(accessDenied && approve ? operation : null, client.LastOperation);
        Assert.Equal(accessDenied && approve ? 1 : 0, client.StartCalls);
        Assert.Equal(accessDenied && approve && !uacDenied ? 1 : 0, client.PollCount);
        Assert.Equal(accessDenied && approve && !uacDenied, result.UsedElevation);
        if (uacDenied) Assert.Contains("UAC", result.Summary);
    }

    [Fact]
    public void DefenderDispatch_CompletionOfAnEarlierScanIsInconclusive()
    {
        var started = DateTimeOffset.UtcNow;
        var before = MakeDefenderStatus(DefenderProtectionState.Active) with { LastQuickScanStartedUtc = started.AddMinutes(-4) };
        var after = before with { CapturedAtUtc = started.AddMinutes(2), LastQuickScanUtc = started.AddMinutes(1) };
        Assert.False(SecurityUpdateValidator.HasDefenderCompletionEvidence(true, before, after, started));
        Assert.False(SecurityUpdateValidator.HasDefenderCompletionEvidence(true, before,
            after with { LastQuickScanStartedUtc = null }, started));
        Assert.True(SecurityUpdateValidator.HasDefenderCompletionEvidence(true, before,
            after with { LastQuickScanStartedUtc = started }, started));
    }

    [Fact]
    public async Task DefenderDispatch_ExitWaitsForResultAndActivity()
    {
        var dir = Directory.CreateTempSubdirectory("vergil-defender-exit-");
        try
        {
            using var store = new SqlitePersistenceStore(Path.Combine(dir.FullName, "fixture.db"));
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var elevated = new FakeSecurityElevatedClient
            {
                BeforePoll = () => { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(10))); }
            };
            using var service = new SecurityUpdateService(new StubDefenderProvider(MakeDefenderStatus(DefenderProtectionState.Active)),
                elevated, persistenceStore: store, mutationAuthorizer: new DefenderAuthorizer(true),
                commandRunner: new FakeSecurityCommandRunner { NextPowerShellOutput = new(true, 5, "", "") });
            Assert.True(service.StartDefenderAction(SecurityActionIds.DefenderQuickScan, true).Started);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            Task exit = Task.Run(service.Dispose);
            try
            {
                Assert.False(exit.IsCompleted);
                Assert.Empty(store.QueryRecentSecurityUpdateResults());
            }
            finally { release.Set(); }
            await exit.WaitAsync(TimeSpan.FromSeconds(5));
            await store.FlushAsync();
            var saved = Assert.Single(store.QueryRecentSecurityUpdateResults());
            Assert.Equal(SecurityOperationStatus.Completed, saved.Status);
            Assert.True(saved.UsedElevation);
            Assert.Contains(store.QueryActivityEvents(new ActivityLogQuery(Category: "security")).Items,
                e => e.EventType == "defender:quickScan" && e.Title.Contains("Completed"));
        }
        finally { SqliteConnection.ClearAllPools(); dir.Delete(true); }
    }

    // 2. WinGet Package & Argument Validation, Localized Parsing & Ambiguous Output
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("GitHub.GitHubDesktop", "winget", "3.7.1", true)]
    [InlineData("9NBLGGH4NNS1", "msstore", "2026.1.0", true)]
    [InlineData("--all", "winget", "1.0", false)]
    [InlineData("Foo.Bar --silent", "winget", "1.0", false)]
    [InlineData("Foo.Truncated\u2026", "winget", "1.0", false)]
    [InlineData("Foo.Bar", "custom-untrusted", "1.0", false)]
    [InlineData("Foo.Bar", "winget", "< 3.14.7", false)]
    [InlineData("Foo.Bar", "winget", "Unknown", false)]
    [InlineData("Foo.Bar", "winget", "1.0 --force", false)]
    [InlineData("..\\Evil", "winget", "1.0", false)]
    public void WinGetValidator_EnforcesExactPackageIdApprovedSourceAndVersion(
        string id, string source, string version, bool expectedValid)
    {
        string? err = SecurityUpdateValidator.ValidateSelectedPackage(new WinGetSelectedPackageRequest(id, source, version));
        Assert.Equal(expectedValid, err is null);
    }

    [Fact]
    public void WinGetOutputParser_ParsesItalianAndEnglishTables_AndMarksTruncatedRowsAmbiguous()
    {
        string italianTable =
            "   - \r   \\ \r" +
            "Nome                                    Id                             Versione              Disponibile               Origine\r\n" +
            "------------------------------------------------------------------------------------------------------------------------------\r\n" +
            "GitHub Desktop                          GitHub.GitHubDesktop           3.6.11                3.7.1                     winget\r\n" +
            "Python Launcher                         Python.Launcher                < 3.14.7              3.15.2                    winget\r\n" +
            "Long Package                            Vendor.VeryLongPackageId\u2026      1.0.0                 2.0.0                     winget\r\n" +
            "Custom App                              Vendor.CustomApp               1.0.0                 1.1.0                     thirdparty\r\n" +
            "4 aggiornamenti disponibili.\r\n" +
            "3 pacchetti contengono numeri di versione che non possono essere determinati.\r\n";

        ParsedWinGetUpgradeTable parsed = WinGetOutputParser.ParseUpgradeList(italianTable);
        Assert.True(parsed.HeaderRecognized);
        Assert.Equal(4, parsed.Updates.Count);
        Assert.Equal(3, parsed.UnknownVersionCount);

        Assert.Equal("GitHub.GitHubDesktop", parsed.Updates[0].PackageId);
        Assert.Equal("3.7.1", parsed.Updates[0].AvailableVersion);
        Assert.False(parsed.Updates[0].IsAmbiguous);

        Assert.Equal("< 3.14.7", parsed.Updates[1].InstalledVersion);
        Assert.Equal("3.15.2", parsed.Updates[1].AvailableVersion);
        Assert.False(parsed.Updates[1].IsAmbiguous);

        // Truncated ID and unapproved source must be flagged ambiguous (unselectable)
        Assert.True(parsed.Updates[2].IsAmbiguous);
        Assert.True(parsed.Updates[3].IsAmbiguous);
    }

    [Fact]
    public void WinGetClassifier_HandlesCompletedRestartRequiredPinnedFailedAndAmbiguous()
    {
        // Completed EN & IT
        Assert.Equal(SecurityOperationStatus.Completed,
            WinGetOutputParser.ClassifyWinGetUpgradeResult("GitHub.GitHubDesktop", "3.7.1", 0, "Successfully installed", null).Status);
        Assert.Equal(SecurityOperationStatus.Completed,
            WinGetOutputParser.ClassifyWinGetUpgradeResult("GitHub.GitHubDesktop", "3.7.1", 0, "Installazione riuscita", null).Status);

        // Restart required (3010 & 0x8A150109)
        var r1 = WinGetOutputParser.ClassifyWinGetUpgradeResult("Microsoft.WSL", "3.0.5", 3010, "", null);
        Assert.Equal(SecurityOperationStatus.RestartRequired, r1.Status);
        Assert.True(r1.RestartRequired);

        var r2 = WinGetOutputParser.ClassifyWinGetUpgradeResult("Microsoft.WSL", "3.0.5", unchecked((int)0x8A150109), "", null);
        Assert.Equal(SecurityOperationStatus.RestartRequired, r2.Status);
        Assert.True(r2.RestartRequired);

        // Pinned & Not applicable -> Skipped
        Assert.Equal(SecurityOperationStatus.Skipped,
            WinGetOutputParser.ClassifyWinGetUpgradeResult("Foo.Pinned", "2.0", unchecked((int)0x8A150068), "", null).Status);
        Assert.Equal(SecurityOperationStatus.Skipped,
            WinGetOutputParser.ClassifyWinGetUpgradeResult("Foo.UpToDate", "2.0", WinGetOutputParser.ExitUpdateNotApplicable, "", null).Status);

        // In use & non-zero -> Failed
        Assert.Equal(SecurityOperationStatus.Failed,
            WinGetOutputParser.ClassifyWinGetUpgradeResult("Foo.Busy", "2.0", WinGetOutputParser.ExitPackageInUse, "", null).Status);

        // Exit code 0 with unrecognized localized output -> MUST be Inconclusive, never Completed!
        Assert.Equal(SecurityOperationStatus.Inconclusive,
            WinGetOutputParser.ClassifyWinGetUpgradeResult("Foo.UnknownLocale", "2.0", 0, "Unbekannte Ausgabe ohne Bestätigung", null).Status);
    }

    // -------------------------------------------------------------------------
    [Theory]
    [InlineData(0x8A150039u, false, "invalid data")]
    [InlineData(0x8A15003Au, false, "policy")]
    [InlineData(0x8A150011u, false, "hash mismatch")]
    [InlineData(0x8A150102u, false, "in progress")]
    [InlineData(0x8A15010Au, true, "before installation")]
    [InlineData(0xDEADBEEFu, false, "DEADBEEF")]
    public void WinGetFailureCodes(uint code, bool restart, string diagnostic)
    {
        var result = WinGetOutputParser.ClassifyWinGetUpgradeResult("Fixture", "2", unchecked((int)code), "Successfully installed", null);
        Assert.Equal(SecurityOperationStatus.Failed, result.Status);
        Assert.Equal(restart, result.RestartRequired);
        Assert.Contains(diagnostic, result.Summary);
    }

    [Theory]
    [InlineData(0u, WinGetSignatureValidationStatus.ValidWithCachedRevocation)]
    [InlineData(0x80092013u, WinGetSignatureValidationStatus.ValidOfflineOnly)]
    [InlineData(0x80092010u, WinGetSignatureValidationStatus.Revoked)]
    [InlineData(0x800B010Cu, WinGetSignatureValidationStatus.Revoked)]
    [InlineData(0x80096010u, WinGetSignatureValidationStatus.InvalidOrUntrusted)]
    [InlineData(1u, WinGetSignatureValidationStatus.InvalidOrUntrusted)]
    public void CachedTrustCodes(uint code, WinGetSignatureValidationStatus expected)
        => Assert.Equal(expected, WindowsAuthenticodeSignatureVerifier.ClassifyCachedTrust(code));

    [Theory]
    [InlineData("No restart required.")]
    [InlineData("Restart the application.")]
    [InlineData("Nessun riavvio richiesto.")]
    [InlineData("Riavviare l'applicazione.")]
    [InlineData("You may need to reboot.")]
    [InlineData("Restart required.")]
    public void WinGet015D_AmbiguousOrNegativeRestartIsNotWindowsEvidence(string statement)
    {
        var result = WinGetOutputParser.ClassifyWinGetUpgradeResult("Test.App", "2", 0,
            "Successfully installed. " + statement, null);
        Assert.Equal(SecurityOperationStatus.Completed, result.Status);
        Assert.Equal(WindowsRestartDisposition.None, result.Restart);
        Assert.Equal(SecurityOperationStatus.Inconclusive,
            WinGetOutputParser.ClassifyWinGetUpgradeResult("Test.App", "2", 0, statement, null).Status);
    }

    [Theory]
    [InlineData("Restart your PC to finish installation.", WindowsRestartDisposition.Deferred)]
    [InlineData("È necessario riavviare Windows.", WindowsRestartDisposition.Deferred)]
    [InlineData("Your PC will restart to finish installation.", WindowsRestartDisposition.Initiated)]
    [InlineData("Restart your PC then try again.", WindowsRestartDisposition.Prerequisite)]
    public void WinGet015D_ExplicitWindowsInstructions(string statement, WindowsRestartDisposition disposition)
    {
        var result = WinGetOutputParser.ClassifyWinGetUpgradeResult("Test.App", "2", 0,
            "Successfully installed. " + statement, null);
        Assert.Equal(disposition, result.Restart);
        Assert.Equal(disposition == WindowsRestartDisposition.Deferred, result.AllowsNextPackage);
    }

    private static Task<SecurityAndUpdatesStateSnapshot> Run015DBatch(
        FakeSecurityCommandRunner runner, params CommandExecutionOutput[] commands) =>
        Run015DBatch(runner, null, commands);

    private static async Task<SecurityAndUpdatesStateSnapshot> Run015DBatch(
        FakeSecurityCommandRunner runner, IPersistenceStore? store, params CommandExecutionOutput[] commands)
    {
        var packages = commands.Select((command, i) =>
        {
            string id = $"Test.App{i}";
            runner.InstallResultsByPackageId[id] = command;
            return new WinGetSelectedPackageRequest(id, "winget", "2.0");
        }).ToArray();
        runner.WinGetUpgradeListOutput =
            "Name             Id                    Version  Available  Source\n" +
            "-----------------------------------------------------------------\n" +
            string.Concat(packages.Select(pkg => $"Fixture          {pkg.PackageId,-22}1.0      2.0        winget\n"));
        var notifications = new NotificationService();
        using var service = new SecurityUpdateService(
            new StubDefenderProvider(MakeDefenderStatus(DefenderProtectionState.Active)),
            new FakeSecurityElevatedClient(), persistenceStore: store, commandRunner: runner, notificationService: notifications);
        Assert.True(service.DiscoverWinGetUpdates().Succeeded);
        Assert.True(service.StartWinGetUpdates(packages, confirmed: true).Started);
        await WaitForSecurityIdleAsync(service);
        var state = service.GetStateSnapshot();
        var summary = Assert.Single(notifications.GetSnapshot().Items);
        Assert.Equal("notif.winget.summary", summary.MessageKey);
        Assert.Equal(state.Progress.BatchSummary, summary.Parameters);
        Assert.Equal(state.Progress.StatusMessage, summary.Message);
        return state;
    }

    private static CommandExecutionOutput Command(int code) => new(true, code, "Successfully installed", "");

    private sealed class FixtureBoot(WindowsBootSessionInfo boot) : IWindowsBootSessionProvider
    {
        public WindowsBootSessionInfo GetCurrentBootSession() => boot;
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(WinGetOutputParser.ExitRebootRequiredForInstall, 2)]
    [InlineData(1641, 2)]
    public async Task WinGet015H_TerminalRestartNoticesSurviveReopenAndRequireIndependentProbe(int code, int notices)
    {
        var dir = Directory.CreateTempSubdirectory("vergil-015h-");
        try
        {
            string path = Path.Combine(dir.FullName, "fixture.db");
            using (var store = new SqlitePersistenceStore(path))
            {
                var state = await Run015DBatch(new FakeSecurityCommandRunner { QueryExit = 1 }, store,
                    Command(3010), Command(1603), Command(code), Command(0));
                Assert.Equal(notices, state.WinGetRestartNotices!.Count);
                Assert.Equal(code == 0 ? "0" : "1", state.Progress.BatchSummary!["withheldCount"]);
                Assert.Equal("Test.App0", state.Progress.BatchSummary["deferred"]);
                await store.FlushAsync();
            }
            using var reopened = new SqlitePersistenceStore(path);
            var record = reopened.QueryRecentSoftwareUpdateOperations().Single(r => r.PackageId == "Test.App0");
            Assert.Equal(SecurityOperationStatus.Inconclusive, record.TerminalStatus);
            var defender = new StubDefenderProvider(MakeDefenderStatus(DefenderProtectionState.Active));
            var runner = new FakeSecurityCommandRunner();
            SecurityUpdateService Open(DateTimeOffset? boot, int? id) => new(defender, new FakeSecurityElevatedClient(),
                persistenceStore: reopened, commandRunner: runner,
                bootSessionProvider: new FixtureBoot(new(boot.HasValue, boot, id, "fixture")));
            foreach (var time in new DateTimeOffset?[] { null, record.CreatedAtUtc.AddHours(-2) })
            {
                using var same = Open(time, record.BootId);
                Assert.Equal(notices, same.GetStateSnapshot().WinGetRestartNotices!.Count);
                Assert.All(same.GetStateSnapshot().WinGetRestartNotices!, n => Assert.False(n.RebootVerified));
                Assert.False(same.ReconcileSoftwareUpdates(record.OperationInstanceId).Attempted);
            }
            using var delayed = Open(record.UpdatedAtUtc.AddDays(5), record.BootId + 3);
            var bridge = new WebViewHostSecurity(new FoundationMetadataProvider(), defenderProvider: defender,
                securityUpdateService: delayed);
            JsonElement Request(object body) => JsonSerializer.Deserialize<JsonElement>(
                bridge.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, JsonSerializer.Serialize(body))).GetProperty("payload");
            var items = Request(new { action = "security:getState" }).GetProperty("winGetRestartNotices");
            Assert.Equal(notices, items.GetArrayLength());
            Assert.All(items.EnumerateArray(), n => Assert.True(n.GetProperty("rebootVerified").GetBoolean()));
            Assert.Contains(items.EnumerateArray(), n => n.GetProperty("disposition").GetString() == "Deferred");
            Assert.Empty(runner.Invocations);
            var probe = new { action = "updates:reconcile", operationInstanceId = record.OperationInstanceId };
            runner.InstalledVersionByPackageId[record.PackageId] = "2.0.0";
            Assert.False(Request(probe).GetProperty("targetVersionVerified").GetBoolean());
            runner.InstalledVersionByPackageId[record.PackageId] = "2.0";
            Assert.True(Request(probe).GetProperty("targetVersionVerified").GetBoolean());
            Assert.False(delayed.ReconcileSoftwareUpdates("unrelated").Attempted);
            if (code == WinGetOutputParser.ExitRebootRequiredForInstall)
                Assert.False(delayed.ReconcileSoftwareUpdates(reopened.QueryRecentSoftwareUpdateOperations()
                    .Single(r => r.PackageId == "Test.App2").OperationInstanceId).Attempted);
            Assert.Equal(2, runner.Invocations.Count);
            Assert.All(runner.Invocations, i => Assert.Equal("list", i.Args[0]));
            Assert.Equal(SecurityOperationStatus.Inconclusive, reopened.QueryRecentSoftwareUpdateOperations()
                .Single(r => r.PackageId == record.PackageId).TerminalStatus);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task WinGet015H_SelectionUsesLatestExactOutcomeAndSeparateConfirmedRetry()
    {
        var dir = Directory.CreateTempSubdirectory("vergil-015h-");
        try
        {
            using var store = new SqlitePersistenceStore(Path.Combine(dir.FullName, "fixture.db"));
            var runner = new FakeSecurityCommandRunner();
            var state = await Run015DBatch(runner, store, Command(unchecked((int)0x8A150011)),
                Command(unchecked((int)0x8A150010)), Command(WinGetOutputParser.ExitUpdateNotApplicable),
                Command(unchecked((int)0x80070020)), Command(WinGetOutputParser.ExitPackagePinned), Command(0));
            Assert.Empty(state.WinGetRestartNotices!);
            var rows = state.LatestWinGetDiscovery!.Updates;
            Assert.Equal([false, false, false, true, false, true], rows.Select(r => r.Selectable));
            Assert.Equal([WinGetOutcomeReason.Integrity, WinGetOutcomeReason.NoInstaller, WinGetOutcomeReason.NotApplicable,
                WinGetOutcomeReason.InUse, WinGetOutcomeReason.Pinned, null], rows.Select(r => r.SelectionReason));
            Assert.Null(rows[4].RetryOperationId);
            Assert.All(rows.Take(3), row => Assert.NotNull(row.RetryOperationId));
            await store.FlushAsync();
            var defender = new StubDefenderProvider(MakeDefenderStatus(DefenderProtectionState.Active));
            using var service = new SecurityUpdateService(defender, new FakeSecurityElevatedClient(), store, commandRunner: runner);
            string original = runner.WinGetUpgradeListOutput;
            foreach (string changed in new[] { original.Replace("1.0", "1.1"), original.Replace("2.0", "2.0.0"),
                original.Replace("winget", "msstore"), original.Replace("Test.App", "Test.Alt") })
            {
                runner.WinGetUpgradeListOutput = changed;
                Assert.All(service.DiscoverWinGetUpdates().Updates, u => Assert.True(u.Selectable));
            }
            runner.WinGetUpgradeListOutput = original;
            Assert.Equal(rows, service.DiscoverWinGetUpdates().Updates);
            var ordinary = new WinGetSelectedPackageRequest("Test.App0", "winget", "2.0");
            var retry = ordinary with { RetryOperationId = rows[0].RetryOperationId };
            Assert.False(service.StartWinGetUpdates([ordinary], true).Started);
            Assert.False(service.StartWinGetUpdates([retry], false).Started);
            Assert.False(service.StartWinGetUpdates([retry with { RetryOperationId = "stale" }], true).Started);
            Assert.False(service.StartWinGetUpdates([retry, ordinary with { PackageId = "Test.App3" }], true).Started);
            runner.InstallResultsByPackageId[retry.PackageId] = Command(0);
            runner.Invocations.Clear();
            var bridge = new WebViewHostSecurity(new FoundationMetadataProvider(), defenderProvider: defender, securityUpdateService: service);
            var snapshot = JsonSerializer.Deserialize<JsonElement>(bridge.HandleWebMessage(WebViewHostSecurity.EntryPointUrl,
                """{"action":"security:getState"}""")).GetProperty("payload");
            var blocked = snapshot.GetProperty("latestWinGetDiscovery").GetProperty("updates")[0];
            Assert.False(blocked.GetProperty("selectable").GetBoolean());
            Assert.Equal("Integrity", blocked.GetProperty("selectionReason").GetString());
            Assert.Equal(retry.RetryOperationId, blocked.GetProperty("retryOperationId").GetString());
            var history = snapshot.GetProperty("recentResults").EnumerateArray()
                .Single(result => result.GetProperty("targetId").GetString() == retry.PackageId);
            Assert.Equal("Integrity", history.GetProperty("winGetReason").GetString());
            Assert.Equal(unchecked((int)0x8A150011), history.GetProperty("exitCode").GetInt32());
            Assert.Equal("Successfully installed", history.GetProperty("rawOutputExcerpt").GetString());
            var json = JsonSerializer.Serialize(new { action = "updates:installSelected", confirmed = true, packages = new[] { retry } });
            Assert.True(JsonSerializer.Deserialize<JsonElement>(bridge.HandleWebMessage(WebViewHostSecurity.EntryPointUrl, json))
                .GetProperty("ok").GetBoolean());
            await WaitForSecurityIdleAsync(service);
            var install = Assert.Single(runner.Invocations, i => i.Args[0] == "upgrade" && i.Args.Contains("--id"));
            Assert.DoesNotContain("--ignore-security-hash", install.Args);
            Assert.DoesNotContain("--force", install.Args);
            Assert.True(service.DiscoverWinGetUpdates().Updates[0].Selectable);
            Assert.False(service.StartWinGetUpdates([retry], true).Started);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task WinGet015H_FailedRefreshCannotReenableAnIntegrityFailure()
    {
        var runner = new FakeSecurityCommandRunner { ThrowOnRefresh = true };
        var state = await Run015DBatch(runner, Command(unchecked((int)0x8A150011)), Command(0));
        Assert.False(state.LatestWinGetDiscovery!.Updates[0].Selectable);
        Assert.Equal(WinGetOutcomeReason.Integrity, state.LatestWinGetDiscovery.Updates[0].SelectionReason);
        Assert.True(state.LatestWinGetDiscovery.Updates[1].Selectable);
        Assert.Empty(state.WinGetRestartNotices!);
    }

    [Theory]
    [InlineData(3010, WindowsRestartDisposition.None)]
    [InlineData(1641, WindowsRestartDisposition.Initiated)]
    [InlineData(WinGetOutputParser.ExitRebootRequiredForInstall, WindowsRestartDisposition.Prerequisite)]
    public async Task WinGet015H_ActiveChildNeverCreatesDeferralOrSuccess(int code, WindowsRestartDisposition stop)
    {
        var state = await Run015DBatch(new FakeSecurityCommandRunner(), Command(3010), Command(code) with
        {
            ActiveDescendants = [new TrackedUpdateProcessIdentity(101, 500, "fixture.exe")]
        }, Command(0));
        var unresolved = Assert.Single(state.UnresolvedWinGetOperations!);
        Assert.False(state.Progress.IsRunning);
        Assert.Equal("Test.App1", unresolved.PackageId);
        Assert.Equal(UpdateRecoveryReason.InstallerActive, unresolved.RecoveryReason);
        Assert.Equal("1", state.Progress.BatchSummary!["installerActive"]);
        Assert.Equal("Test.App2", state.Progress.BatchSummary["withheld"]);
        Assert.Equal(SecurityOperationStatus.PendingReconciliation, state.RecentResults[0].Status);
        var notices = state.WinGetRestartNotices!;
        Assert.Equal("Test.App0", Assert.Single(notices, n => n.Disposition == WindowsRestartDisposition.Deferred).PackageId);
        Assert.Equal(stop, notices.SingleOrDefault(n => n.PackageId == "Test.App1")?.Disposition ?? WindowsRestartDisposition.None);
        Assert.All(notices, n => Assert.False(n.RebootVerified));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task WinGet015HR1_HistoricalObservationsAreNotConfirmedActivity(bool timeout, bool communicationFailed)
    {
        var state = await Run015DBatch(new FakeSecurityCommandRunner(), Command(3010), Command(-1) with
        {
            ProcessTreeObservationIncomplete = true, TimedOut = timeout, CommunicationFailed = communicationFailed,
            ActiveDescendants = timeout || communicationFailed ? [new TrackedUpdateProcessIdentity(101, 500, "fixture.exe")] : []
        });
        Assert.NotEqual(UpdateRecoveryReason.InstallerActive, Assert.Single(state.UnresolvedWinGetOperations!).RecoveryReason);
        Assert.False(state.Progress.BatchSummary!.TryGetValue("installerActive", out var active) && active == "1");
        Assert.Equal("Test.App0", Assert.Single(state.WinGetRestartNotices!).PackageId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WinGet015HR1_OnlyCommittedRetrySupersedesHydratedFailure(bool rejectTerminal)
    {
        var dir = Directory.CreateTempSubdirectory("vergil-015hr1-");
        try
        {
            string path = Path.Combine(dir.FullName, "fixture.db");
            var runner = new FakeSecurityCommandRunner();
            using (var seed = new SqlitePersistenceStore(path))
                await Run015DBatch(runner, seed, Command(unchecked((int)0x8A150011)));

            int writes = 0;
            using var store = new SqlitePersistenceStore(path, 7, 90, 16, 64, 32, beforeOperationHook: op =>
            {
                if (rejectTerminal && op == "write:softwareUpdate" && Interlocked.Increment(ref writes) == 3)
                    throw new IOException("Fixture rejected terminal write");
            });
            SecurityUpdateService Open() => new(new StubDefenderProvider(MakeDefenderStatus(DefenderProtectionState.Active)),
                new FakeSecurityElevatedClient(), persistenceStore: store, commandRunner: runner);
            using var service = Open();
            var blocked = Assert.Single(service.DiscoverWinGetUpdates().Updates);
            Assert.Equal(WinGetOutcomeReason.Integrity, blocked.SelectionReason);
            Assert.False(blocked.Selectable);
            Assert.NotNull(blocked.RetryOperationId);
            runner.InstallResultsByPackageId[blocked.PackageId] = Command(rejectTerminal ? 0 : 3010);
            var request = new WinGetSelectedPackageRequest(blocked.PackageId, blocked.Source, blocked.AvailableVersion,
                blocked.RetryOperationId);
            Assert.True(service.StartWinGetUpdates([request], confirmed: true).Started);
            await WaitForSecurityIdleAsync(service);
            var current = service.GetStateSnapshot();
            var row = Assert.Single(current.LatestWinGetDiscovery!.Updates);
            var outcomes = store.QuerySoftwareUpdateOutcomes();
            if (rejectTerminal)
            {
                Assert.Equal("terminalPersistence", current.Progress.BatchSummary!["stopReason"]);
                Assert.Single(current.UnresolvedWinGetOperations!);
                Assert.Equal(blocked, row);
                Assert.Equal(blocked.RetryOperationId, Assert.Single(outcomes).OperationInstanceId);
                Assert.False(service.StartWinGetUpdates([request], confirmed: true).Started);
                Assert.Empty(current.WinGetRestartNotices!);
                using var pending = Open();
                Assert.Single(pending.GetUnresolvedSoftwareUpdateOperations());
                Assert.Equal(blocked, Assert.Single(pending.DiscoverWinGetUpdates().Updates));
                Assert.Empty(pending.GetStateSnapshot().WinGetRestartNotices!);
                return;
            }

            Assert.Equal(2, outcomes.Count);
            Assert.Equal(SoftwareUpdateReconciliationState.RestartRequired, outcomes[0].ReconciliationState);
            Assert.Equal(blocked.RetryOperationId, outcomes[1].OperationInstanceId);
            Assert.True(row.Selectable);
            Assert.Null(row.RetryOperationId);
            var notice = Assert.Single(current.WinGetRestartNotices!);
            Assert.Equal(outcomes[0].OperationInstanceId, notice.OperationInstanceId);
            Assert.Equal(WindowsRestartDisposition.Deferred, notice.Disposition);
            Assert.False(service.ReconcileSoftwareUpdates(notice.OperationInstanceId).Attempted);
            using var reopened = Open();
            Assert.Equal(row, Assert.Single(reopened.DiscoverWinGetUpdates().Updates));
            Assert.Equal(notice, Assert.Single(reopened.GetStateSnapshot().WinGetRestartNotices!));
            Assert.Equal(notice, Assert.Single(service.GetStateSnapshot().WinGetRestartNotices!));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task WinGet015H_InconclusiveReasonsRequirePositiveEvidence()
    {
        var state = await Run015DBatch(new FakeSecurityCommandRunner { QueryExit = 1 },
            Command(0), Command(0) with { StdOut = "Unknown output" },
            Command(3010) with { ProcessTreeObservationIncomplete = true });
        Assert.Empty(state.WinGetRestartNotices!);
        Assert.Single(state.UnresolvedWinGetOperations!);
        Assert.Null(state.RecentResults[0].WinGetReason);
        Assert.Null(state.RecentResults[1].WinGetReason);
        Assert.Equal(WinGetOutcomeReason.ReportedSuccess, state.RecentResults[2].WinGetReason);
        Assert.Equal("Successfully installed", state.RecentResults[2].RawOutputExcerpt);
        var different = await Run015DBatch(new FakeSecurityCommandRunner { QueryVersion = "2.0.0" }, Command(0));
        Assert.Equal(WinGetOutcomeReason.DifferentVersion, Assert.Single(different.RecentResults).WinGetReason);
        Assert.Empty(different.WinGetRestartNotices!);
    }

    [Theory]
    [InlineData("Restart your PC to finish installation.", WindowsRestartDisposition.Deferred)]
    [InlineData("Restart your PC then try again.", WindowsRestartDisposition.Prerequisite)]
    [InlineData("Your PC will restart to finish installation.", WindowsRestartDisposition.Initiated)]
    public async Task WinGet015DR1_TextDispositionSurvivesReopeningHistoryAndOperations(
        string instruction, WindowsRestartDisposition expected)
    {
        var dir = Directory.CreateTempSubdirectory("vergil-restart-");
        try
        {
            string path = Path.Combine(dir.FullName, "fixture.db");
            using (var store = new SqlitePersistenceStore(path))
            {
                var state = await Run015DBatch(new FakeSecurityCommandRunner(), store,
                    Command(0) with { StdOut = "Successfully installed. " + instruction });
                Assert.Equal(expected, Assert.Single(state.RecentResults).RestartDisposition);
                await store.FlushAsync();
            }

            using var reopened = new SqlitePersistenceStore(path);
            using var service = new SecurityUpdateService(
                new StubDefenderProvider(MakeDefenderStatus(DefenderProtectionState.Active)),
                new FakeSecurityElevatedClient(), persistenceStore: reopened, commandRunner: new FakeSecurityCommandRunner());
            var history = Assert.Single(service.GetStateSnapshot().RecentResults);
            var durable = Assert.Single(reopened.QueryRecentSoftwareUpdateOperations());
            Assert.Equal(0, history.ExitCode);
            Assert.Equal(expected, history.RestartDisposition);
            Assert.Equal(expected, durable.RestartDisposition);
            Assert.Equal(history.Status, durable.TerminalStatus);
            Assert.True(durable.IsResolved);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task WinGet015DR1_MigrationPreservesKnownCodesWithoutInferringFromLegacyText()
    {
        var dir = Directory.CreateTempSubdirectory("vergil-legacy-restart-");
        try
        {
            string path = Path.Combine(dir.FullName, "fixture.db");
            using (var store = new SqlitePersistenceStore(path))
            {
                await Run015DBatch(new FakeSecurityCommandRunner(), store, Command(3010), Command(0));
                await store.FlushAsync();
            }
            // Recreate v8 rows with the old broad text classifier's false positive.
            using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    ALTER TABLE security_update_runs DROP COLUMN restart_disposition;
                    ALTER TABLE software_update_operations DROP COLUMN restart_disposition;
                    DELETE FROM schema_migrations WHERE version = 9;
                    UPDATE security_update_runs SET restart_required = 1, status = 'RestartRequired',
                        raw_output_excerpt = 'Successfully installed. No restart required.' WHERE exit_code = 0;
                    UPDATE software_update_operations SET restart_required = 1 WHERE exit_code = 0;
                    """;
                cmd.ExecuteNonQuery();
            }
            using var migrated = new SqlitePersistenceStore(path);
            Assert.Equal(9, migrated.GetStorageStatistics().SchemaVersion);
            var rows = migrated.QueryRecentSecurityUpdateResults();
            var operations = migrated.QueryRecentSoftwareUpdateOperations();
            Assert.Equal(WindowsRestartDisposition.None, rows.Single(r => r.ExitCode == 0).RestartDisposition);
            Assert.Equal(WindowsRestartDisposition.None, operations.Single(r => r.ExitCode == 0).RestartDisposition);
            Assert.Equal(WindowsRestartDisposition.Deferred, rows.Single(r => r.ExitCode == 3010).RestartDisposition);
            Assert.Equal(WindowsRestartDisposition.Deferred, operations.Single(r => r.ExitCode == 3010).RestartDisposition);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(1, "intentPersistence", 0)]
    [InlineData(2, "dispatchPersistence", 0)]
    [InlineData(4, "intentPersistence", 1)]
    [InlineData(5, "dispatchPersistence", 1)]
    [InlineData(6, "terminalPersistence", 1)]
    public async Task WinGet015DR1_FailedPersistenceCountsEachPackageOnce(
        int failedWrite, string reason, int priorSuccesses)
    {
        var dir = Directory.CreateTempSubdirectory("vergil-dispatch-");
        try
        {
            int writes = 0;
            const string diagnostic = "Injected durable write failure";
            using var store = new SqlitePersistenceStore(Path.Combine(dir.FullName, "fixture.db"), 7, 90, 16, 64, 32,
                beforeOperationHook: op =>
                {
                    if (op == "write:softwareUpdate" && Interlocked.Increment(ref writes) == failedWrite)
                        throw new IOException(diagnostic);
                });
            var runner = new FakeSecurityCommandRunner();
            var state = await Run015DBatch(runner, store, Command(3010), Command(0), Command(0));
            bool terminal = reason == "terminalPersistence";
            var summary = state.Progress.BatchSummary!;
            Assert.Equal("1", summary["halted"]);
            Assert.Equal(reason, summary["stopReason"]);
            Assert.Equal($"Test.App{priorSuccesses}", summary["stopPackage"]);
            Assert.Equal(priorSuccesses == 0 ? "" : "Test.App0", summary["deferred"]);
            Assert.Equal(priorSuccesses.ToString(), summary["verified"]);
            Assert.Equal(terminal ? "0" : "1", summary["failed"]);
            Assert.Equal(terminal ? "1" : "0", summary["pending"]);
            Assert.Equal(priorSuccesses == 0 ? "Test.App1, Test.App2" : "Test.App2", summary["withheld"]);
            Assert.Equal((2 - priorSuccesses).ToString(), summary["withheldCount"]);
            string[] counts = ["verified", "failed", "skipped", "inconclusive", "pending", "withheldCount"];
            Assert.Equal(state.Progress.TotalCount, counts.Sum(key => int.Parse(summary[key])));
            Assert.Equal(priorSuccesses + (terminal ? 1 : 0),
                runner.Invocations.Count(c => c.Args[0] == "upgrade" && c.Args.Contains("--id")));
            Assert.Contains(diagnostic, state.RecentResults[0].Summary);
            if (terminal)
                Assert.Single(state.UnresolvedWinGetOperations!);
            else
            {
                Assert.Contains(diagnostic, state.Progress.StatusMessage);
                Assert.Equal(priorSuccesses + 1, state.Progress.CompletedCount);
                Assert.Equal(SoftwareUpdateReconciliationState.ConfirmedLaunchFailure, state.RecentResults[0].ReconciliationState);
                Assert.DoesNotContain(runner.Invocations, c => c.Args.Contains(summary["stopPackage"]));
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task WinGet015D_SequentialSuccessAndMultipleDeferralsPublishOneSummary()
    {
        var runner = new FakeSecurityCommandRunner();
        var state = await Run015DBatch(runner, Command(0), Command(3010), Command(0),
            Command(WinGetOutputParser.ExitRebootRequiredToFinish), Command(0));
        Assert.Equal(5, state.RecentResults.Count);
        Assert.Equal(["upgrade", "list", "upgrade", "list", "upgrade", "list", "upgrade", "list", "upgrade", "list"],
            runner.Invocations.Where(call => call.Args.Contains("--id")).Select(call => call.Args[0]));
        Assert.All(state.RecentResults, result => Assert.Equal("2.0", result.InstalledVersionAfter));
        Assert.Equal("5", state.Progress.BatchSummary!["verified"]);
        Assert.Equal("Test.App1, Test.App3", state.Progress.BatchSummary["deferred"]);
        Assert.Equal("0", state.Progress.BatchSummary["withheldCount"]);
        Assert.Equal(100, state.Progress.ProgressPercent);
    }

    [Theory]
    [InlineData("resolved")]
    [InlineData("persistent")]
    [InlineData("replaced")]
    public async Task WinGet015F_OnlyVerifiedSnapshotAndExitAllowContinuation(string scenario)
    {
        // Run an inert launcher through the production runner. Use our own PID only
        // for a valid child handle and script the two native termination samples.
        int root = 0;
        long rootCreation = 0;
        FILETIME AtOffset(int ticks) => new()
        {
            dwLowDateTime = unchecked((int)(rootCreation + ticks)),
            dwHighDateTime = (int)((rootCreation + ticks) >> 32)
        };
        var waits = new List<uint>();
        var inspector = new WindowsUpdateProcessInspector(
            snapshotReaderOverride: () => new(true, waits.Count == 0 ? [new(Environment.ProcessId, root, "setup.exe", rootCreation + 100)] : []),
            singleProcessOverride: (_, _, _) => new(UpdateProcessInspectionStatus.ConfirmedProcessExited, rootCreation, null, "Exited", rootCreation + 300),
            readExitCode: (IntPtr _, out uint code) => { code = 0; return true; },
            readProcessTimes: (IntPtr _, out FILETIME creation, out FILETIME exit, out FILETIME kernel, out FILETIME user) =>
            {
                creation = AtOffset(scenario == "replaced" ? 101 : 100);
                exit = waits[^1] == 50 && scenario != "persistent" ? AtOffset(200) : default;
                kernel = user = default;
                return true;
            },
            wait: (_, timeout) =>
            {
                waits.Add(timeout);
                return timeout == 0 ? 258u : 0u;
            });
        var launcher = new WindowsSecurityCommandRunner(processInspector: inspector, allowInertTestExecutable: true);
        var output = launcher.RunProcessWithTracking(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            ["/d", "/c", "echo", "Installazione", "riuscita"], TimeSpan.FromSeconds(10),
            (pid, creation, _) => (root, rootCreation) = (pid, creation));
        bool resolved = scenario == "resolved";
        Assert.True(output.Started);
        Assert.False(output.CommunicationFailed);
        Assert.Equal(0, output.ExitCode);
        Assert.Equal("Installazione riuscita", output.StdOut.Trim());
        Assert.Equal(new uint[] { 0, 50 }, waits);
        Assert.Equal(!resolved, output.ProcessTreeObservationIncomplete);

        var runner = new FakeSecurityCommandRunner();
        var state = await Run015DBatch(runner, Command(3010), output, Command(3010), Command(0));
        var summary = state.Progress.BatchSummary!;
        Assert.Equal(resolved ? "4" : "1", summary["verified"]);
        Assert.Equal(resolved ? "0" : "1", summary["pending"]);
        Assert.Equal("0", summary["failed"]);
        Assert.Equal(resolved ? "Test.App0, Test.App2" : "Test.App0", summary["deferred"]);
        Assert.Equal(resolved ? "" : "Test.App2, Test.App3", summary["withheld"]);
        Assert.Equal(resolved ? "0" : "2", summary["withheldCount"]);
        Assert.Equal(resolved ? 0 : 1, state.UnresolvedWinGetOperations!.Count);
        string[] expected = resolved
            ? ["Test.App0", "Test.App1", "Test.App2", "Test.App3"] : ["Test.App0", "Test.App1"];
        Assert.Equal(expected, runner.Invocations.Where(c => c.Args[0] == "upgrade" && c.Args.Contains("--id"))
            .Select(c => c.Args[2]));
        Assert.Equal(resolved, runner.Invocations.Any(c => c.Args[0] == "list" && c.Args.Contains("Test.App1")));
    }

    [Theory]
    [InlineData(1641, "initiated")]
    [InlineData(WinGetOutputParser.ExitRebootInitiated, "initiated")]
    [InlineData(WinGetOutputParser.ExitRebootRequiredForInstall, "prerequisite")]
    [InlineData(WinGetOutputParser.ExitInstallInProgress, "busy")]
    [InlineData(1618, "busy")]
    public async Task WinGet015D_StopConditionsRetainPriorDeferral(int exitCode, string reason)
    {
        var runner = new FakeSecurityCommandRunner();
        var state = await Run015DBatch(runner, Command(3010), Command(exitCode), Command(0), Command(0));
        Assert.Equal(["Test.App0", "Test.App1"], runner.Invocations
            .Where(c => c.Args[0] == "upgrade" && c.Args.Contains("--id")).Select(c => c.Args[2]));
        var summary = state.Progress.BatchSummary!;
        Assert.Equal("Test.App0", summary["deferred"]);
        Assert.Equal("Test.App1", summary[reason]);
        Assert.Equal("Test.App2, Test.App3", summary["withheld"]);
        Assert.Equal("2", summary["withheldCount"]);
        Assert.Equal("1", summary["verified"]);
        Assert.Equal("1", summary[reason == "initiated" ? "inconclusive" : "failed"]);
        Assert.Empty(state.UnresolvedWinGetOperations!);
    }

    [Theory]
    [InlineData(3010, "")]
    [InlineData(1641, "Test.App0")]
    public async Task WinGet015D_UnresolvedRestartNeverVerifiesOrDefers(int code, string initiated)
    {
        var runner = new FakeSecurityCommandRunner();
        var state = await Run015DBatch(runner, Command(code) with
        {
            ActiveDescendants = [new TrackedUpdateProcessIdentity(101, 500, "fixture.exe")]
        }, Command(0));
        Assert.Single(state.UnresolvedWinGetOperations!);
        Assert.Equal(SecurityOperationStatus.PendingReconciliation, Assert.Single(state.RecentResults).Status);
        Assert.Equal(initiated, state.Progress.BatchSummary!["initiated"]);
        Assert.Equal("", state.Progress.BatchSummary["deferred"]);
        Assert.Equal("0", state.Progress.BatchSummary["verified"]);
        Assert.Equal("Test.App1", state.Progress.BatchSummary["withheld"]);
        Assert.Single(runner.Invocations, c => c.Args.Contains("--id"));
    }

    [Fact]
    public async Task WinGet015D_PendingOverridesSuccessAndStopsWithoutProbing()
    {
        var runner = new FakeSecurityCommandRunner();
        var state = await Run015DBatch(runner, Command(3010), Command(1603), Command(1602),
            Command(0) with { ProcessTreeObservationIncomplete = true }, Command(0));
        Assert.Single(state.UnresolvedWinGetOperations!);
        Assert.Equal(SecurityOperationStatus.PendingReconciliation, state.RecentResults[0].Status);
        Assert.DoesNotContain(runner.Invocations, c => c.Args.Contains("Test.App4")
            || (c.Args[0] == "list" && c.Args.Contains("Test.App3")));
        var summary = state.Progress.BatchSummary!;
        foreach (string key in new[] { "verified", "skipped", "failed", "pending", "withheldCount" })
            Assert.Equal("1", summary[key]);
        Assert.Equal("Test.App0", summary["deferred"]);
        Assert.Equal("Test.App4", summary["withheld"]);
    }

    [Theory]
    [InlineData(0, 1, "2.0", null)]
    [InlineData(3010, 1, "2.0", null)]
    [InlineData(3010, 0, "1.0", "1.0")]
    [InlineData(3010, 0, "", null)]
    [InlineData(0, 0, "", null)]
    [InlineData(0, 0, "1.0", "1.0")]
    public async Task WinGet015D_UnverifiedTargetIsNotSuccessOrAnActiveInstaller(
        int code, int queryExit, string reported, string? observed)
    {
        var runner = new FakeSecurityCommandRunner { QueryExit = queryExit, QueryVersion = reported };
        var state = await Run015DBatch(runner, Command(code), Command(0));
        Assert.Equal(2, state.RecentResults.Count);
        Assert.All(state.RecentResults, result =>
        {
            Assert.Equal(SecurityOperationStatus.Inconclusive, result.Status);
            Assert.Equal(observed, result.InstalledVersionAfter);
        });
        Assert.Empty(state.UnresolvedWinGetOperations!);
        Assert.Equal("0", state.Progress.BatchSummary!["verified"]);
        Assert.Equal("2", state.Progress.BatchSummary["inconclusive"]);
        Assert.Equal(code == 3010 ? "Test.App0" : "", state.Progress.BatchSummary["deferred"]);
    }

    // 3. Simulated Sequential WinGet Updates, Exact Flags & No Elevation
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WinGetUpdates_EnforcesConfirmationExactDiscoveryMatchForbiddenFlagsAbsent_AndNeverElevates()
    {
        var defender = new StubDefenderProvider(MakeDefenderStatus(DefenderProtectionState.Active));
        var fakeElevated = new FakeSecurityElevatedClient();
        var fakeRunner = new FakeSecurityCommandRunner
        {
            WinGetUpgradeListOutput =
                "Name             Id                    Version  Available  Source\n" +
                "-----------------------------------------------------------------\n" +
                "GitHub Desktop   GitHub.GitHubDesktop  3.6.11   3.7.1      winget\n" +
                "Obsidian         Obsidian.Obsidian     1.12.7   1.15.1     winget\n" +
                "GitHub Desktop   GitHub.GitHubDesktop  3.6.11   3.7.2      msstore\n" +
                "GitHub Desktop   GitHub.GitHubDesktop  3.6.11   3.7.2      winget\n" +
                "4 upgrades available.\n"
        };

        using var service = new SecurityUpdateService(defender, fakeElevated, commandRunner: fakeRunner);

        // Must discover first before executing
        Assert.False(service.StartWinGetUpdates(
            [new WinGetSelectedPackageRequest("GitHub.GitHubDesktop", "winget", "3.7.1")], confirmed: true).Started);

        WinGetDiscoveryResult disc = service.DiscoverWinGetUpdates();
        Assert.True(disc.Succeeded);
        Assert.Equal(4, disc.Updates.Count);
        var original = new WinGetSelectedPackageRequest("GitHub.GitHubDesktop", "winget", "3.7.1");
        Assert.False(service.StartWinGetUpdates([original, original], true).Started);
        Assert.False(service.StartWinGetUpdates([original, original with { Source = "msstore", TargetVersion = "3.7.2" }], true).Started);
        Assert.False(service.StartWinGetUpdates([original with { Source = "msstore" }], true).Started);

        // Reject unconfirmed
        Assert.False(service.StartWinGetUpdates(
            [new WinGetSelectedPackageRequest("GitHub.GitHubDesktop", "winget", "3.7.1")], confirmed: false).Started);

        // Reject unreviewed version mismatch
        Assert.False(service.StartWinGetUpdates(
            [new WinGetSelectedPackageRequest("GitHub.GitHubDesktop", "winget", "9.9.9")], confirmed: true).Started);

        string reviewedTable = fakeRunner.WinGetUpgradeListOutput;
        string originalRow = "GitHub Desktop   GitHub.GitHubDesktop  3.6.11   3.7.1      winget\n";
        fakeRunner.WinGetUpgradeListOutput = reviewedTable.Replace(originalRow, originalRow + originalRow);
        Assert.True(service.DiscoverWinGetUpdates().Succeeded);
        Assert.False(service.StartWinGetUpdates([original], true).Started);
        fakeRunner.WinGetUpgradeListOutput = reviewedTable.Replace(originalRow, "");
        Assert.True(service.DiscoverWinGetUpdates().Succeeded);
        Assert.False(service.StartWinGetUpdates([original], true).Started);

        // Execute 2 packages sequentially: 1st succeeds, 2nd requires restart
        fakeRunner.InstallResultsByPackageId["GitHub.GitHubDesktop"] = new CommandExecutionOutput(true, 0, "Successfully installed", string.Empty);
        fakeRunner.InstallResultsByPackageId["Obsidian.Obsidian"] = new CommandExecutionOutput(true, 3010, "Reboot required", string.Empty);

        SecurityActionStartResponse start = service.StartWinGetUpdates(
        [
            new WinGetSelectedPackageRequest("GitHub.GitHubDesktop", "msstore", "3.7.2"),
            new WinGetSelectedPackageRequest("Obsidian.Obsidian", "winget", "1.15.1")
        ], confirmed: true);
        Assert.True(start.Started);

        await WaitForSecurityIdleAsync(service);

        // WinGet MUST NEVER execute through Vergil.Elevated!
        Assert.Equal(0, fakeElevated.StartCalls);

        // Verify exact WinGet CLI arguments (ZERO forbidden flags!)
        var upgradeCalls = fakeRunner.Invocations.Where(c => c.Args.Length >= 2 && c.Args[0] == "upgrade" && c.Args.Contains("--id")).ToList();
        Assert.Equal(2, upgradeCalls.Count);
        Assert.Equal(["upgrade", "--id", "GitHub.GitHubDesktop", "--exact", "--source", "msstore", "--version", "3.7.2"], upgradeCalls[0].Args);
        Assert.Equal(["upgrade", "--id", "Obsidian.Obsidian", "--exact", "--source", "winget", "--version", "1.15.1"], upgradeCalls[1].Args);

        foreach (var call in upgradeCalls)
        {
            Assert.DoesNotContain("--all", call.Args);
            Assert.DoesNotContain("--force", call.Args);
            Assert.DoesNotContain("--silent", call.Args);
            Assert.DoesNotContain("-h", call.Args);
            Assert.DoesNotContain("--ignore-security-hash", call.Args);
            Assert.DoesNotContain("--accept-package-agreements", call.Args);
            Assert.DoesNotContain("--accept-source-agreements", call.Args);
        }

        // Verify per-package results (newest first)
        var results = service.GetStateSnapshot().RecentResults;
        Assert.Equal(2, results.Count);
        Assert.Equal(SecurityOperationStatus.RestartRequired, results[0].Status);
        Assert.True(results[0].RestartRequired);
        Assert.Equal(SecurityOperationStatus.Completed, results[1].Status);
    }

    // -------------------------------------------------------------------------
    // 4. Unauthorized IPC & HostBridge Rejection + SQLite v4 Persistence
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("security:disableDefender")]
    [InlineData("security:addExclusion")]
    [InlineData("security:enableDefender")]
    [InlineData("updates:wingetElevated")]
    public void PrivilegedValidator_RejectsUnauthorizedSecurityAndElevatedWinGetOps(string forbiddenOp)
    {
        string raw = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, forbiddenOp, "s1"),
            PrivilegedJson.SerializerOptions);
        Assert.False(PrivilegedRequestValidator.Validate(raw, ValidToken).IsValid);
    }

    [Fact]
    public void PrivilegedDispatcher_RejectsDefenderOutsideItsAuthenticatedScope()
    {
        var handlers = new RecordingDefenderHandlers();
        var dispatcher = new PrivilegedRequestDispatcher(ValidToken, ExpectedPid, handlers);

        string signedQuickScan = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, PrivilegedOperations.SecDefenderQuickScan, "s1"),
            PrivilegedJson.SerializerOptions);

        using (var wrongPid = JsonDocument.Parse(dispatcher.HandleRawMessage(signedQuickScan, actualCallerPid: 1111)))
        {
            Assert.False(wrongPid.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(0, handlers.StartCalls);
        }

        string withVolume = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, PrivilegedOperations.SecDefenderQuickScan, "s2", volumeLetter: "C:"),
            PrivilegedJson.SerializerOptions);
        using (var badArg = JsonDocument.Parse(dispatcher.HandleRawMessage(withVolume, ExpectedPid)))
        {
            Assert.False(badArg.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(0, handlers.StartCalls);
        }

        // A signed request cannot expand a read-only session.
        var freshDispatcher = new PrivilegedRequestDispatcher(ValidToken, ExpectedPid, handlers);
        using (var withheld = JsonDocument.Parse(freshDispatcher.HandleRawMessage(signedQuickScan, ExpectedPid)))
        {
            Assert.False(withheld.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("scope", withheld.RootElement.GetProperty("error").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, handlers.StartCalls);
        }
    }

    [Fact]
    public void WebViewHostSecurity_ValidatesSecurityAndWinGetBridgeRequests()
    {
        var defender = new StubDefenderProvider(MakeDefenderStatus(DefenderProtectionState.Active));
        var fakeElevated = new FakeSecurityElevatedClient();
        var fakeRunner = new FakeSecurityCommandRunner();
        using var secService = new SecurityUpdateService(defender, fakeElevated, commandRunner: fakeRunner);

        var security = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            defenderProvider: defender,
            securityUpdateService: secService);

        // Unconfirmed Defender action rejected
        using (var unconf = JsonDocument.Parse(security.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"security:runDefenderAction\",\"operationId\":\"defender:quickScan\",\"confirmed\":false}")))
        {
            Assert.False(unconf.RootElement.GetProperty("ok").GetBoolean());
        }

        // Invalid package source rejected
        using (var badSrc = JsonDocument.Parse(security.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"updates:installSelected\",\"confirmed\":true,\"packages\":[{\"packageId\":\"Foo.Bar\",\"source\":\"evil\",\"targetVersion\":\"1.0\"}]}")))
        {
            Assert.False(badSrc.RootElement.GetProperty("ok").GetBoolean());
        }
    }

    [Fact]
    public async Task SqlitePersistenceStore_MigratesToV4_AndPersistsSecurityUpdateResults()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"vergil-sec-db-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "vergil.db");

        try
        {
            DateTimeOffset t0 = new(2026, 11, 30, 20, 0, 0, TimeSpan.Zero);
            var sample = new SecurityOperationResult(
                Id: 0,
                OperationKind: SecurityOperationKind.WinGetPackageUpdate,
                TargetId: "GitHub.GitHubDesktop",
                DisplayName: "GitHub Desktop (GitHub.GitHubDesktop)",
                Status: SecurityOperationStatus.RestartRequired,
                StartedAtUtc: t0,
                CompletedAtUtc: t0.AddSeconds(12),
                DurationMs: 12_100,
                UsedElevation: false,
                ExitCode: 3010,
                InstalledVersionBefore: "3.6.11",
                TargetVersion: "3.7.1",
                InstalledVersionAfter: "3.7.1",
                RestartRequired: true,
                DataSource: "Windows Package Manager",
                Summary: "GitHub.GitHubDesktop (3.7.1) installed; manual restart required.",
                Details: ["Restart Windows manually when convenient."],
                RawOutputExcerpt: "Successfully installed");

            using (var store = new SqlitePersistenceStore(dbPath))
            {
                Assert.True(store.IsHealthy);
                Assert.Equal(SqlitePersistenceStore.CurrentSchemaVersion, store.GetStorageStatistics().SchemaVersion);

                store.RecordSecurityUpdateResult(sample);
                await store.FlushAsync();
            }

            using (var reopened = new SqlitePersistenceStore(dbPath))
            {
                var rows = reopened.QueryRecentSecurityUpdateResults(10);
                var loaded = Assert.Single(rows);
                Assert.Equal(SecurityOperationKind.WinGetPackageUpdate, loaded.OperationKind);
                Assert.Equal("GitHub.GitHubDesktop", loaded.TargetId);
                Assert.Equal(SecurityOperationStatus.RestartRequired, loaded.Status);
                Assert.True(loaded.RestartRequired);
                Assert.Equal("3.6.11", loaded.InstalledVersionBefore);
                Assert.Equal("3.7.1", loaded.TargetVersion);
                Assert.Equal("3.7.1", loaded.InstalledVersionAfter);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // -------------------------------------------------------------------------
    // 5. WinGet AppExecLink Reparse-Point Binding & Provenance Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void WinGetAppExecLinkParser_ValidatesExactMicrosoftDesktopAppInstallerBinding_AndRejectsSpoofedReparseData()
    {
        const string pf = @"C:\Program Files";
        const string validTarget = @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.29.380.0_x64__8wekyb3d8bbwe\winget.exe";

        byte[] validBuf = BuildReparseBuffer(
            reparseTag: 0x8000001Bu,
            version: 3u,
            "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe",
            "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe!winget",
            validTarget,
            "0");

        Assert.True(WindowsSecurityCommandRunner.TryParseAppExecLinkBuffer(validBuf, validBuf.Length, out var parsed));
        Assert.NotNull(parsed);
        Assert.True(WindowsSecurityCommandRunner.TryValidateAppExecLinkTarget(parsed!, pf, out string? canon, out string? ver));
        Assert.Equal(validTarget, canon);
        Assert.Equal("v1.29.380.0", ver);

        // Reject symbolic link reparse tag (IO_REPARSE_TAG_SYMLINK = 0xA000000C)
        byte[] symlinkBuf = BuildReparseBuffer(
            reparseTag: 0xA000000Cu,
            version: 3u,
            "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe",
            "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe!winget",
            validTarget);
        Assert.False(WindowsSecurityCommandRunner.TryParseAppExecLinkBuffer(symlinkBuf, symlinkBuf.Length, out _));

        // Reject spoofed package family or target outside Program Files\WindowsApps
        var spoofedFamily = new WindowsSecurityCommandRunner.AppExecLinkInfo(
            0x8000001Bu, 3u, "Attacker.FakePackage_1234", "Attacker.FakePackage_1234!winget", validTarget);
        Assert.False(WindowsSecurityCommandRunner.TryValidateAppExecLinkTarget(spoofedFamily, pf, out _, out _));

        var spoofedTarget = new WindowsSecurityCommandRunner.AppExecLinkInfo(
            0x8000001Bu, 3u, "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe",
            "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe!winget", @"C:\Users\demo\AppData\Local\Temp\winget.exe");
        Assert.False(WindowsSecurityCommandRunner.TryValidateAppExecLinkTarget(spoofedTarget, pf, out _, out _));

        // Reject a dropped regular (non-reparse) file masquerading as winget.exe
        string tempFile = Path.Combine(Path.GetTempPath(), $"vergil-fake-winget-{Guid.NewGuid():N}.exe");
        try
        {
            File.WriteAllText(tempFile, string.Empty);
            Assert.False(WindowsSecurityCommandRunner.TryVerifyWinGetAppExecLinkBinding(tempFile, out _, out _));

            // RunProcess must fail closed on any unverified executable path
            var realRunner = new WindowsSecurityCommandRunner();
            CommandExecutionOutput blocked = realRunner.RunProcess(tempFile, ["--version"], TimeSpan.FromSeconds(5));
            Assert.False(blocked.Started);
            Assert.Contains("blocked", blocked.LaunchError ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public void WinGetAppExecLinkBinding_VerifiesLiveInstalledAppInstallerAlias_WhenPresent()
    {
        string alias = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "WindowsApps",
            "winget.exe");

        if (!File.Exists(alias))
        {
            return; // Host does not have App Installer installed.
        }

        Assert.True(WindowsSecurityCommandRunner.TryVerifyWinGetAppExecLinkBinding(alias, out string? target, out string? version));
        Assert.NotNull(target);
        Assert.Contains(@"Program Files\WindowsApps\Microsoft.DesktopAppInstaller_", target!, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(@"\winget.exe", target!, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("v", version ?? string.Empty, StringComparison.Ordinal);
    }

    private static byte[] BuildReparseBuffer(uint reparseTag, uint version, params string[] strings)
    {
        byte[] strBytes = System.Text.Encoding.Unicode.GetBytes(string.Join('\0', strings) + '\0');
        ushort dataLen = checked((ushort)(4 + strBytes.Length));
        byte[] buf = new byte[8 + dataLen];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 4), reparseTag);
        BitConverter.TryWriteBytes(buf.AsSpan(4, 2), dataLen);
        BitConverter.TryWriteBytes(buf.AsSpan(8, 4), version);
        Buffer.BlockCopy(strBytes, 0, buf, 12, strBytes.Length);
        return buf;
    }

    // -------------------------------------------------------------------------
    // Helpers & Fakes
    // -------------------------------------------------------------------------

    private static DefenderStatus MakeDefenderStatus(DefenderProtectionState state, string sigVersion = "1.421.0.0") =>
        new(
            DateTimeOffset.UtcNow,
            state,
            $"Fixture state: {state}",
            state == DefenderProtectionState.Active ? "Normal" : state.ToString(),
            state == DefenderProtectionState.Active,
            state == DefenderProtectionState.Active,
            state == DefenderProtectionState.Active,
            state == DefenderProtectionState.Active,
            true,
            sigVersion,
            DateTimeOffset.UtcNow.AddHours(-2),
            DateTimeOffset.UtcNow.AddDays(-1),
            null,
            state == DefenderProtectionState.ReplacedByThirdParty
                ? [new RegisteredAntivirusProduct("ThirdParty AV", true, true, false)]
                : [new RegisteredAntivirusProduct("Windows Defender", state == DefenderProtectionState.Active, true, true)],
            "Fixture",
            false);

    private static async Task WaitForSecurityIdleAsync(ISecurityUpdateService service)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!service.GetStateSnapshot().Progress.IsRunning) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Timed out waiting for security/update operation.");
    }

    private sealed class StubDefenderProvider(DefenderStatus status) : IDefenderStatusProvider
    {
        public bool FreshAfterAction { get; init; }
        public int QueryCount { get; private set; }
        public DefenderStatus GetDefenderStatus()
        {
            QueryCount++;
            return FreshAfterAction && QueryCount >= 2 ? status with
            { CapturedAtUtc = DateTimeOffset.UtcNow, LastQuickScanStartedUtc = DateTimeOffset.UtcNow, LastQuickScanUtc = DateTimeOffset.UtcNow, SignatureVersion = "1.2" } : status;
        }
    }

    private sealed class DefenderAuthorizer(bool approve) : IPrivilegedMutationAuthorizer
    {
        public string? Authorized { get; private set; }
        public bool ConfirmPrivilegedMutation(string operationId, string displayName, string exactCommandOrScope, string consequences)
        {
            Authorized = operationId;
            return approve;
        }
    }

    private sealed class FakeSecurityElevatedClient : IElevatedDiagnosticsClient, IElevatedScopedOperationSession
    {
        public int StartCalls { get; private set; }
        public string? LastOperation { get; private set; }
        public bool IsElevatedHelperConnected => true;
        public bool EnsureElevatedForDiagnostics(out string? failureReason) { failureReason = null; return true; }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error)
        {
            StartCalls++;
            LastOperation = operation;
            error = null;
            payload = new("aaaa1111bbbb2222cccc3333dddd4444", operation, false, DateTimeOffset.UtcNow);
            return true;
        }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
        {
            error = null;
            payload = new(jobId, LastOperation ?? PrivilegedOperations.SecDefenderUpdateSignatures, true, false, false, 0, "", null, 80, null, 100);
            return true;
        }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
        {
            error = null;
            payload = new(jobId, false, false, "N/A");
            return true;
        }
        public Action? BeforePoll { get; init; }
        public bool UacDenied { get; init; }
        public int PollCount { get; private set; }
        public ElevatedSessionScope Scope { get; private set; }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation)
        {
            StartCalls++;
            LastOperation = operation;
            if (UacDenied) return new(PrivilegedOperationStartOutcome.NotStarted, operation, "fixture",
                DateTimeOffset.UtcNow, Error: "Elevation was declined in UAC.");
            Assert.True(PrivilegedOperations.TryGetRequiredScopeForOperation(operation, out var scope));
            Scope = scope;
            return new(PrivilegedOperationStartOutcome.Started, operation, "fixture", DateTimeOffset.UtcNow, this,
                new("aaaa1111bbbb2222cccc3333dddd4444", operation, false, DateTimeOffset.UtcNow));
        }
        public bool TryPollJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
        {
            BeforePoll?.Invoke();
            PollCount++;
            return TryPollDiagnosticJob(jobId, out payload, out error);
        }
        public bool TryCancelJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error) =>
            throw new InvalidOperationException("Defender scope does not support cancellation.");
        public void Dispose() { }
    }

    private sealed class FakeSecurityCommandRunner : ISecurityCommandRunner
    {
        public List<(string Exe, string[] Args)> Invocations { get; } = new();
        public int QueryExit { get; init; }
        public string? QueryVersion { get; init; }
        public bool ThrowOnRefresh { get; init; }
        public string? WinGetPath { get; set; } = @"C:\Users\demo\AppData\Local\Microsoft\WindowsApps\winget.exe";
        public string WinGetUpgradeListOutput { get; set; } = "No applicable upgrade found.";
        public CommandExecutionOutput NextPowerShellOutput { get; set; } = new(true, 0, string.Empty, string.Empty);
        public Dictionary<string, CommandExecutionOutput> InstallResultsByPackageId { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> InstalledVersionByPackageId { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? ResolveWinGetExecutable() => WinGetPath;

        public CommandExecutionOutput RunProcess(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            string[] arr = arguments.ToArray();
            Invocations.Add((executablePath, arr));

            if (executablePath.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase))
            {
                return NextPowerShellOutput;
            }

            if (arr.Length == 1 && arr[0] == "--version")
            {
                return new CommandExecutionOutput(true, 0, "v1.29.380", string.Empty);
            }

            if (arr.Length >= 2 && arr[0] == "source" && arr[1] == "list")
            {
                return new CommandExecutionOutput(true, 0,
                    "Name    Argument\n-----------------------\nwinget  https://cdn.winget.microsoft.com/cache\nmsstore https://storeedgefd.dsx.mp.microsoft.com/v9.0\n",
                    string.Empty);
            }

            if (arr.Length >= 2 && arr[0] == "upgrade" && arr[1] == "--disable-interactivity")
            {
                if (ThrowOnRefresh && Invocations.Count(i => i.Args.SequenceEqual(arr)) > 1)
                    throw new IOException("Fixture refresh failed.");
                return new CommandExecutionOutput(true, 0, WinGetUpgradeListOutput, string.Empty);
            }

            if (arr.Length >= 3 && arr[0] == "list" && arr[1] == "--id")
            {
                string pkgId = arr[2];
                string ver = InstalledVersionByPackageId.TryGetValue(pkgId, out string? v) ? v : "1.0.0";
                string source = arr[Array.IndexOf(arr, "--source") + 1];
                ver = QueryVersion ?? ver;
                string listTable =
                    "Name             Id                    Version  Source\n" +
                    "------------------------------------------------------\n" +
                    $"FixtureApp       {pkgId,-20}  {ver,-7}  {source}\n";
                return new CommandExecutionOutput(true, QueryExit, listTable, string.Empty);
            }

            if (arr.Length >= 3 && arr[0] == "upgrade" && arr[1] == "--id")
            {
                string pkgId = arr[2];
                int verIdx = Array.IndexOf(arr, "--version");
                string? targetVer = verIdx >= 0 && verIdx + 1 < arr.Length ? arr[verIdx + 1] : null;
                if (InstallResultsByPackageId.TryGetValue(pkgId, out var res))
                {
                    if (res.Started && (res.ExitCode is 0 or 3010 or WinGetOutputParser.ExitRebootRequiredToFinish) && targetVer is not null)
                    {
                        InstalledVersionByPackageId[pkgId] = targetVer;
                    }
                    return res;
                }
                if (targetVer is not null)
                {
                    InstalledVersionByPackageId[pkgId] = targetVer;
                }
                return new CommandExecutionOutput(true, 0, "Successfully installed", string.Empty);
            }

            return new CommandExecutionOutput(true, 0, string.Empty, string.Empty);
        }
    }

    private sealed class RecordingDefenderHandlers : IElevatedOperationHandlers
    {
        public int StartCalls { get; private set; }
        public HelperCapabilitiesPayload GetCapabilities() => new(true, false, null, false, PrivilegedOperations.AllowedOperations.ToList());
        public AdvancedSensorSnapshotPayload SampleAdvancedSensors(bool allowActiveGpuPolling, bool includeMotherboardFans) =>
            new(DateTimeOffset.UtcNow, false, null, null, null, null, null, [], [], [], []);
        public DefenderStatus GetDefenderStatus() => MakeDefenderStatus(DefenderProtectionState.Active);
        public ElevatedDiagnosticJobStartPayload StartDiagnosticJob(string operation, string? volumeLetter)
        {
            StartCalls++;
            return new("00112233445566778899aabbccddeeff", operation, false, DateTimeOffset.UtcNow);
        }
        public ElevatedDiagnosticJobStatusPayload PollDiagnosticJob(string jobId) =>
            new(jobId, PrivilegedOperations.SecDefenderQuickScan, true, false, false, 0, "", null, 50, null, 100);
        public ElevatedDiagnosticCancelPayload CancelDiagnosticJob(string jobId) =>
            new(jobId, false, false, "N/A");
        public void RequestShutdown() { }
    }
}
