using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Vergil.Core.Contracts;
using Vergil.Core.Diagnostics;
using Vergil.Core.Messaging;
using Vergil.Core.Maintenance;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Core.Telemetry;
using Vergil.Desktop.Services;
using Vergil.Elevated;
using Vergil.Infrastructure;
using Vergil.Infrastructure.Diagnostics;
using Vergil.Infrastructure.Persistence;
using Xunit;

namespace Vergil.Tests;

public sealed class DiagnosticsTests
{
    private const string ValidToken = "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789";
    private const int ExpectedPid = 5150;

    // -------------------------------------------------------------------------
    // 1. Allowlist, Argument & Volume Validation, Unauthorized IPC Rejection
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("C", true, "C:")]
    [InlineData("c:", true, "C:")]
    [InlineData(" D: ", true, "D:")]
    [InlineData("Z", true, "Z:")]
    [InlineData("", false, "")]
    [InlineData("   ", false, "")]
    [InlineData("C:\\", false, "")]
    [InlineData("C: /f", false, "")]
    [InlineData("C: /r /x", false, "")]
    [InlineData("C: & calc.exe", false, "")]
    [InlineData("\\\\server\\share", false, "")]
    [InlineData("1:", false, "")]
    [InlineData("CD:", false, "")]
    [InlineData("..\\C:", false, "")]
    public void TryNormalizeVolumeLetter_AcceptsOnlySingleDriveLetters_RejectsFlagsAndPaths(
        string raw, bool expectedOk, string expectedDrive)
    {
        bool ok = DiagnosticCatalog.TryNormalizeVolumeLetter(raw, out string normalized);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedDrive, normalized);
    }

    [Theory]
    [InlineData("diagnostics:sfcScanNow")]
    [InlineData("diagnostics:dismRestoreHealth")]
    [InlineData("diagnostics:dismCleanup")]
    [InlineData("diagnostics:chkdskRepair")]
    [InlineData("diagnostics:exec")]
    [InlineData("shell:cmd")]
    public void PrivilegedValidator_RejectsRepairAndNonAllowlistedDiagnosticOperations(string forbiddenOp)
    {
        string raw = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, forbiddenOp, "r1"),
            PrivilegedJson.SerializerOptions);
        PrivilegedValidationResult res = PrivilegedRequestValidator.Validate(raw, ValidToken);
        Assert.False(res.IsValid);
        Assert.Contains("not allowlisted", res.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(2, 0, "", false, 0)] // confirmed missing
    [InlineData(0, 7, "\0", false, 0)]
    [InlineData(0, 7, "\0\0", false, 0)]
    [InlineData(0, 7, "source\0destination\0\0", false, 2)]
    // MoveFileExW specifies source\0\0 for deletion. Also exercise the extra REG_MULTI_SZ sequence terminator.
    [InlineData(0, 7, "delete\0\0", false, 1)]
    [InlineData(0, 7, "delete\0\0\0", false, 1)]
    [InlineData(0, 7, "source\0destination\0delete\0\0", false, 3)]
    [InlineData(0, 7, "source\0destination\0delete\0\0\0", false, 3)]
    [InlineData(0, 7, "first\0\0second\0\0", false, 2)]
    [InlineData(0, 7, "first\0\0second\0\0\0", false, 2)]
    [InlineData(0, 7, "delete\0\0source\0destination\0\0", false, 3)]
    [InlineData(0, 7, "delete\0\0source\0", true, 0)] // final source lacks a destination
    [InlineData(0, 1, "\0", true, 0)] // REG_SZ
    [InlineData(0, 7, "", true, 0)]
    [InlineData(0, 7, "source\0destination", true, 0)]
    [InlineData(0, 7, "\0destination\0\0", true, 0)]
    [InlineData(5, 0, "", true, 0)] // access denied
    [InlineData(234, 7, "", true, 0)] // value changed size during read
    public void PendingRestart_FileRenameProviderStatusAndRawData(int status, int kind, string data, bool failed, int count)
    {
        var (item, observedCount) = DiagnosticsService.ClassifyPendingFileRenames(status,
            (Microsoft.Win32.RegistryValueKind)kind, System.Text.Encoding.Unicode.GetBytes(data));
        Assert.Equal(count, observedCount);
        Assert.Equal(failed ? DiagnosticsService.RegistryIndicatorState.ObservationFailed : count > 0
            ? DiagnosticsService.RegistryIndicatorState.ObservedPresent : DiagnosticsService.RegistryIndicatorState.ObservedAbsent, item.State);
        var absent = new DiagnosticsService.RegistryIndicatorObservation("Clear", DiagnosticsService.RegistryIndicatorState.ObservedAbsent);
        var observations = new DiagnosticsService.PendingRestartObservation(absent, absent, absent, absent, item, observedCount);
        var (result, summary, findings) = DiagnosticsService.EvaluatePendingRestartObservation(observations);
        Assert.Equal(failed ? DiagnosticCheckStatus.Inconclusive : DiagnosticCheckStatus.Passed, result);
        if (count > 0)
            Assert.Contains(findings, f => f.Severity == "Info" && f.Detail.Contains($"{count} path entry/entries"));
        if (failed)
        {
            Assert.Contains("could not be observed", summary);
            Assert.Contains(findings, f => f.Detail.Contains(item.Error!));
        }
        var pending = absent with { State = DiagnosticsService.RegistryIndicatorState.ObservedPresent };
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected,
            DiagnosticsService.EvaluatePendingRestartObservation(observations with { WindowsUpdateRebootRequired = pending }).Status);
    }

    [Fact]
    public void PendingRestart_BrokenUtf16IsUnreadable()
    {
        foreach (byte[] bytes in new byte[][] { [0], [0, 0xd8, 0, 0, 0, 0] })
            Assert.Equal(DiagnosticsService.RegistryIndicatorState.ObservationFailed,
                DiagnosticsService.ClassifyPendingFileRenames(0, Microsoft.Win32.RegistryValueKind.MultiString, bytes).Item1.State);
    }

    // Outcome sentences transcribed from the en-US and it-IT sfc.exe.mui resources, 10.0.26100.7019.
    [Theory]
    [InlineData("Windows Resource Protection did not find any integrity violations.", DiagnosticCheckStatus.Passed, MaintenanceOperationStatus.Completed)]
    [InlineData("Windows Resource Protection did not find any integrity violations but cannot\r\nguarantee the integrity of the system because component metadata is corrupt.", DiagnosticCheckStatus.Inconclusive, MaintenanceOperationStatus.Inconclusive)]
    [InlineData("Protezione risorse di Windows non ha trovato violazioni di integrità, ma non può\ngarantire l'integrità del sistema perché i metadati del componente sono danneggiati.", DiagnosticCheckStatus.Inconclusive, MaintenanceOperationStatus.Inconclusive)]
    [InlineData("Protezione risorse di Windows: nessuna violazione di integrità trovata.", DiagnosticCheckStatus.Passed, MaintenanceOperationStatus.Completed)]
    [InlineData("Protezione risorse di Windows: sono state rilevate violazioni dell'integrità.", DiagnosticCheckStatus.FindingsDetected, MaintenanceOperationStatus.Inconclusive)]
    [InlineData("Protezione risorse di Windows: file danneggiati trovati e ripristinati.", DiagnosticCheckStatus.FindingsDetected, MaintenanceOperationStatus.Completed)]
    [InlineData("È stato ripristinato il numero massimo di file consentito. Per ripristinare i file danneggiati\nrimanenti, eseguire di nuovo sfc.", DiagnosticCheckStatus.FindingsDetected, MaintenanceOperationStatus.PartiallyCompleted)]
    [InlineData("Protezione risorse di Windows: non è stato possibile ripristinare alcuni dei file danneggiati trovati.", DiagnosticCheckStatus.FindingsDetected, MaintenanceOperationStatus.PartiallyCompleted)]
    [InlineData("Windows Resource Protection did not find any integrity violations.\nWindows Resource Protection found integrity violations.", DiagnosticCheckStatus.Inconclusive, MaintenanceOperationStatus.Inconclusive)]
    [InlineData("Windows Resource Protection could not start the repair service.", DiagnosticCheckStatus.Failed, MaintenanceOperationStatus.Failed)]
    [InlineData("Protezione risorse di Windows: impossibile avviare il servizio di ripristino.", DiagnosticCheckStatus.Failed, MaintenanceOperationStatus.Failed)]
    [InlineData("Verification 80% complete", DiagnosticCheckStatus.Inconclusive, MaintenanceOperationStatus.Inconclusive)]
    public void SfcEvidenceAcrossBothOperations(string output, DiagnosticCheckStatus diagnostic, MaintenanceOperationStatus maintenance)
    {
        Assert.Equal(diagnostic, DiagnosticOutputClassifier.ClassifySfcVerifyOnly(0, output, null).Status);
        Assert.Equal(maintenance, MaintenanceOutputClassifier.ClassifySfcScanNow(0, output, null).Status);
    }

    [Fact]
    public void PrivilegedValidator_EnforcesStrictVolumeAndJobIdRules()
    {
        string SerializeSigned(string op, string reqId, string? vol = null, string? jobId = null) =>
            JsonSerializer.Serialize(
                PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, op, reqId, volumeLetter: vol, jobId: jobId),
                PrivilegedJson.SerializerOptions);

        // CHKDSK requires valid volume letter
        Assert.False(PrivilegedRequestValidator.Validate(
            SerializeSigned(PrivilegedOperations.DiagChkdskReadOnly, "r1", vol: null), ValidToken).IsValid);
        Assert.False(PrivilegedRequestValidator.Validate(
            SerializeSigned(PrivilegedOperations.DiagChkdskReadOnly, "r2", vol: "C: /f"), ValidToken).IsValid);
        Assert.True(PrivilegedRequestValidator.Validate(
            SerializeSigned(PrivilegedOperations.DiagChkdskReadOnly, "r3", vol: "C:"), ValidToken).IsValid);

        // SFC must reject unexpected VolumeLetter or JobId
        Assert.False(PrivilegedRequestValidator.Validate(
            SerializeSigned(PrivilegedOperations.DiagSfcVerifyOnly, "r4", vol: "C:"), ValidToken).IsValid);
        Assert.False(PrivilegedRequestValidator.Validate(
            SerializeSigned(PrivilegedOperations.DiagSfcVerifyOnly, "r5", jobId: "0123456789abcdef0123456789abcdef"), ValidToken).IsValid);
        Assert.True(PrivilegedRequestValidator.Validate(
            SerializeSigned(PrivilegedOperations.DiagSfcVerifyOnly, "r6"), ValidToken).IsValid);

        // Poll/Cancel require 32-hex JobId and reject VolumeLetter
        Assert.False(PrivilegedRequestValidator.Validate(
            SerializeSigned(PrivilegedOperations.DiagPollJob, "r7", jobId: "not-a-hex-job-id"), ValidToken).IsValid);
        Assert.False(PrivilegedRequestValidator.Validate(
            SerializeSigned(PrivilegedOperations.DiagCancelJob, "r8", vol: "C:", jobId: "0123456789abcdef0123456789abcdef"), ValidToken).IsValid);
        Assert.True(PrivilegedRequestValidator.Validate(
            SerializeSigned(PrivilegedOperations.DiagPollJob, "r9", jobId: "0123456789abcdef0123456789abcdef"), ValidToken).IsValid);
    }

    [Fact]
    public void PrivilegedDispatcher_RejectsUnauthorizedAndWrongPidDiagnosticRequests()
    {
        var handlers = new RecordingElevatedHandlers();
        var dispatcher = new PrivilegedRequestDispatcher(ValidToken, ExpectedPid, handlers);

        // Wrong caller PID on SFC verifyonly
        string validSfc = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, PrivilegedOperations.DiagSfcVerifyOnly, "d1"),
            PrivilegedJson.SerializerOptions);
        using (var wrongPid = JsonDocument.Parse(dispatcher.HandleRawMessage(validSfc, actualCallerPid: 9999)))
        {
            Assert.False(wrongPid.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(0, handlers.StartCalls);
        }

        // Invalid volume on CHKDSK rejected before handler runs
        string badChkdsk = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, PrivilegedOperations.DiagChkdskReadOnly, "d2", volumeLetter: "C: /f /r"),
            PrivilegedJson.SerializerOptions);
        using (var badVol = JsonDocument.Parse(dispatcher.HandleRawMessage(badChkdsk, ExpectedPid)))
        {
            Assert.False(badVol.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(0, handlers.StartCalls);
        }

        // Authorized valid request succeeds and invokes handler
        using (var okSfc = JsonDocument.Parse(dispatcher.HandleRawMessage(validSfc, ExpectedPid)))
        {
            Assert.True(okSfc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(1, handlers.StartCalls);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Output Classification (English, Italian it-IT, UTF-16LE, Ambiguous)
    // -------------------------------------------------------------------------

    [Fact]
    public void OutputClassifier_SfcVerifyOnly_HandlesEnglishItalianUtf16NulsAndAmbiguous()
    {
        // English clean with UTF-16LE NUL bytes injected between chars
        string nulPadded = string.Join('\0', "Windows Resource Protection did not find any integrity violations.".ToCharArray());
        ClassifiedDiagnosticOutput enClean = DiagnosticOutputClassifier.ClassifySfcVerifyOnly(0, nulPadded, null);
        Assert.Equal(DiagnosticCheckStatus.Passed, enClean.Status);

        // Italian (it-IT) clean
        ClassifiedDiagnosticOutput itClean = DiagnosticOutputClassifier.ClassifySfcVerifyOnly(
            0, "Protezione risorse di Windows: nessuna violazione di integrità trovata.", null);
        Assert.Equal(DiagnosticCheckStatus.Passed, itClean.Status);

        // Italian integrity violations
        ClassifiedDiagnosticOutput itViolations = DiagnosticOutputClassifier.ClassifySfcVerifyOnly(
            0, "Protezione risorse di Windows: sono state trovate violazioni di integrità. Per informazioni dettagliate...", null);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, itViolations.Status);

        // Unrecognized localized text with exit code 0 -> MUST be Inconclusive, NEVER falsely Passed!
        ClassifiedDiagnosticOutput unknownLocale = DiagnosticOutputClassifier.ClassifySfcVerifyOnly(
            0, "Unbekannter Ausgabetext ohne bekannte Bestätigungsphrase.", null);
        Assert.Equal(DiagnosticCheckStatus.Inconclusive, unknownLocale.Status);

        // Non-zero exit code -> Failed
        ClassifiedDiagnosticOutput failed = DiagnosticOutputClassifier.ClassifySfcVerifyOnly(1, "Access denied.", null);
        Assert.Equal(DiagnosticCheckStatus.Failed, failed.Status);
    }

    [Fact]
    public void OutputClassifier_DismChecks_HandleLocalizedAndAmbiguousOutput()
    {
        Assert.Equal(DiagnosticCheckStatus.Passed,
            DiagnosticOutputClassifier.ClassifyDismHealthCheck(false, 0, "No component store corruption detected.", null).Status);
        Assert.Equal(DiagnosticCheckStatus.Passed,
            DiagnosticOutputClassifier.ClassifyDismHealthCheck(false, 0, "Nessun danneggiamento dell'archivio dei componenti rilevato.", null).Status);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected,
            DiagnosticOutputClassifier.ClassifyDismHealthCheck(true, 0, "The component store is repairable.", null).Status);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected,
            DiagnosticOutputClassifier.ClassifyDismHealthCheck(true, 0, "L'archivio dei componenti è ripristinabile.", null).Status);
        Assert.Equal(DiagnosticCheckStatus.Inconclusive,
            DiagnosticOutputClassifier.ClassifyDismHealthCheck(true, 0, "Operation completed 100.0% (localized unknown message)", null).Status);

        // AnalyzeComponentStore
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected,
            DiagnosticOutputClassifier.ClassifyDismAnalyzeComponentStore(0, "Component Store Cleanup Recommended : Yes", null).Status);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected,
            DiagnosticOutputClassifier.ClassifyDismAnalyzeComponentStore(0, "Pulizia archivio componenti consigliata : Sì", null).Status);
        Assert.Equal(DiagnosticCheckStatus.Passed,
            DiagnosticOutputClassifier.ClassifyDismAnalyzeComponentStore(0, "Component Store Cleanup Recommended : No", null).Status);
        Assert.Equal(DiagnosticCheckStatus.Inconclusive,
            DiagnosticOutputClassifier.ClassifyDismAnalyzeComponentStore(0, "Actual Size of Component Store : 8.21 GB", null).Status);
    }

    [Fact]
    public void OutputClassifier_ChkdskAndDirtyBit_HandleActiveVolumeCaveatAndAmbiguousOutput()
    {
        ClassifiedDiagnosticOutput chkdskClean = DiagnosticOutputClassifier.ClassifyChkdskReadOnly(
            "C:", 0, "Windows has scanned the file system and found no problems.", null);
        Assert.Equal(DiagnosticCheckStatus.Passed, chkdskClean.Status);
        Assert.Contains(chkdskClean.Findings, f => f.Detail.Contains("active writes", StringComparison.OrdinalIgnoreCase));

        ClassifiedDiagnosticOutput chkdskItalianProblems = DiagnosticOutputClassifier.ClassifyChkdskReadOnly(
            "C:", 3, "Sono stati rilevati problemi nel file system.", null);
        Assert.Equal(DiagnosticCheckStatus.FindingsDetected, chkdskItalianProblems.Status);

        ClassifiedDiagnosticOutput chkdskAmbiguous = DiagnosticOutputClassifier.ClassifyChkdskReadOnly(
            "C:", 0, "Stage 1 complete. Stage 2 complete.", null);
        Assert.Equal(DiagnosticCheckStatus.Inconclusive, chkdskAmbiguous.Status);

        Assert.False(DiagnosticOutputClassifier.ClassifyFsutilDirtyQuery(0, "Volume - C: is NOT Dirty", null));
        Assert.False(DiagnosticOutputClassifier.ClassifyFsutilDirtyQuery(0, "Volume - C: NON è danneggiato", null));
        Assert.True(DiagnosticOutputClassifier.ClassifyFsutilDirtyQuery(0, "Volume - C: is Dirty", null));
        Assert.Null(DiagnosticOutputClassifier.ClassifyFsutilDirtyQuery(0, "Localized unrecognized fsutil line", null));
    }

    // -------------------------------------------------------------------------
    // 3. SQLite v1 -> v2 Migration & Diagnostic Result Persistence
    // -------------------------------------------------------------------------

    [Fact]
    public async Task SqlitePersistenceStore_MigratesSchemaV1ToV2_AndPersistsDiagnosticResults()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"vergil-diag-db-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "vergil.db");

        try
        {
            // Seed a real Task 005 v1 schema database first to prove safe in-place v1 -> v2 migration
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY, applied_at_utc TEXT NOT NULL, description TEXT NOT NULL);
                    INSERT INTO schema_migrations (version, applied_at_utc, description) VALUES (1, '2026-11-30T00:00:00Z', 'Initial v1');
                    CREATE TABLE telemetry_sample_ticks (timestamp_ms INTEGER PRIMARY KEY, timestamp_utc TEXT NOT NULL);
                    CREATE TABLE telemetry_samples (
                        id INTEGER PRIMARY KEY AUTOINCREMENT, timestamp_utc TEXT NOT NULL, timestamp_ms INTEGER NOT NULL,
                        hardware_id TEXT NOT NULL, hardware_name TEXT NOT NULL, hardware_role TEXT NOT NULL,
                        sensor_id TEXT NOT NULL, metric_type TEXT NOT NULL, value REAL NOT NULL,
                        unit TEXT NOT NULL, data_source TEXT NOT NULL
                    );
                    CREATE TABLE activity_events (
                        id INTEGER PRIMARY KEY AUTOINCREMENT, timestamp_utc TEXT NOT NULL, timestamp_ms INTEGER NOT NULL,
                        category TEXT NOT NULL, severity TEXT NOT NULL, event_type TEXT NOT NULL,
                        title TEXT NOT NULL, description TEXT NOT NULL, result TEXT NOT NULL, details TEXT NULL
                    );
                    """;
                cmd.ExecuteNonQuery();
            }

            DateTimeOffset t0 = new(2026, 11, 30, 18, 0, 0, TimeSpan.Zero);
            var sampleResult = new DiagnosticCheckResult(
                Id: 0,
                RunGroupId: "run123456789",
                CheckId: DiagnosticCheckIds.IntegrityDismCheckHealth,
                Domain: DiagnosticDomain.Integrity,
                DisplayName: "Windows Image Quick Check (DISM /CheckHealth)",
                Status: DiagnosticCheckStatus.Passed,
                StartedAtUtc: t0,
                CompletedAtUtc: t0.AddSeconds(2),
                DurationMs: 2015,
                UsedElevation: true,
                ExitCode: 0,
                DataSource: "Vergil.Elevated (dism.exe /Online /Cleanup-Image /CheckHealth)",
                Summary: "DISM /CheckHealth reported no component store corruption flags.",
                Findings:
                [
                    new DiagnosticFinding("Component store flag clean", "No corruption flags recorded.", "Info", "No action needed.")
                ],
                RawOutputExcerpt: "No component store corruption detected.",
                ReportFilePath: null);

            using (var store = new SqlitePersistenceStore(dbPath))
            {
                Assert.True(store.IsHealthy);
                Assert.Equal(SqlitePersistenceStore.CurrentSchemaVersion, store.GetStorageStatistics().SchemaVersion);

                store.RecordDiagnosticResult(sampleResult);
                await store.FlushAsync();
            }

            // Reopen database cleanly and verify persistence across restarts
            using (var reopened = new SqlitePersistenceStore(dbPath))
            {
                Assert.True(reopened.IsHealthy);
                IReadOnlyList<DiagnosticCheckResult> rows = reopened.QueryRecentDiagnosticResults(10);
                Assert.Single(rows);
                DiagnosticCheckResult loaded = rows[0];
                Assert.Equal(DiagnosticCheckIds.IntegrityDismCheckHealth, loaded.CheckId);
                Assert.Equal(DiagnosticCheckStatus.Passed, loaded.Status);
                Assert.True(loaded.UsedElevation);
                Assert.Equal(0, loaded.ExitCode);
                Assert.Equal(2015, loaded.DurationMs);
                Assert.Single(loaded.Findings);
                Assert.Equal("Component store flag clean", loaded.Findings[0].Title);
                Assert.Equal("No component store corruption detected.", loaded.RawOutputExcerpt);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // -------------------------------------------------------------------------
    // 4. DiagnosticsService Safe Cancellation, No-Battery, Elevation Denied, HostBridge
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DiagnosticsService_HandlesNoBatteryGracefully_AndDefersServicingCancellation()
    {
        var stubMonitoring = new StubHardwareMonitoringService(hasBattery: false);
        var fakeElevated = new FakeElevatedDiagnosticsClient(allowElevation: true, servicingCompleteAfterPolls: 3);

        using var service = new DiagnosticsService(stubMonitoring, fakeElevated);

        // 1. Desktop with no battery -> Unavailable (never fake 0%)
        DiagnosticRunStartResponse batStart = service.StartChecks(new DiagnosticRunStartRequest([DiagnosticCheckIds.PowerBatteryHealth]));
        Assert.True(batStart.Started);
        await WaitForIdleAsync(service);

        DiagnosticsStateSnapshot afterBat = service.GetStateSnapshot();
        Assert.Equal(DiagnosticCheckStatus.Unavailable, afterBat.LatestByCheckId[DiagnosticCheckIds.PowerBatteryHealth].Status);

        // 2. Servicing scan + queued second check: cancelling must defer servicing kill and skip second check!
        DiagnosticRunStartResponse sfcStart = service.StartChecks(new DiagnosticRunStartRequest([
            DiagnosticCheckIds.IntegritySfcVerifyOnly,
            DiagnosticCheckIds.SystemInfo
        ]));
        Assert.True(sfcStart.Started);

        await WaitUntilAsync(() => fakeElevated.StartCalls > 0);

        // Overlapping run must be rejected while active
        DiagnosticRunStartResponse overlap = service.StartChecks(new DiagnosticRunStartRequest([DiagnosticCheckIds.SystemInfo]));
        Assert.False(overlap.Started);

        // Cancel during servicing scan -> deferred, never force-killed
        DiagnosticCancelResponse cancelResp = service.CancelActiveRun();
        Assert.True(cancelResp.Accepted);
        Assert.True(cancelResp.DeferredForServicing);

        await WaitForIdleAsync(service);

        DiagnosticsStateSnapshot afterCancel = service.GetStateSnapshot();
        // SFC finished cleanly without being killed; queued SystemInfo was cancelled!
        Assert.Equal(DiagnosticCheckStatus.Passed, afterCancel.LatestByCheckId[DiagnosticCheckIds.IntegritySfcVerifyOnly].Status);
        Assert.Equal(DiagnosticCheckStatus.Cancelled, afterCancel.LatestByCheckId[DiagnosticCheckIds.SystemInfo].Status);
    }

    [Fact]
    public async Task DiagnosticsService_ReturnsUnavailable_WhenElevationDenied()
    {
        var stubMonitoring = new StubHardwareMonitoringService(hasBattery: false);
        var deniedElevated = new FakeElevatedDiagnosticsClient(allowElevation: false, servicingCompleteAfterPolls: 1);

        using var service = new DiagnosticsService(stubMonitoring, deniedElevated);
        DiagnosticRunStartResponse started = service.StartChecks(new DiagnosticRunStartRequest([
            DiagnosticCheckIds.IntegrityDismCheckHealth,
            DiagnosticCheckIds.IntegritySfcVerifyOnly
        ]));
        Assert.True(started.Started);
        await WaitForIdleAsync(service);

        DiagnosticsStateSnapshot state = service.GetStateSnapshot();
        Assert.Equal(DiagnosticCheckStatus.Unavailable, state.LatestByCheckId[DiagnosticCheckIds.IntegrityDismCheckHealth].Status);
        Assert.Equal(DiagnosticCheckStatus.Unavailable, state.LatestByCheckId[DiagnosticCheckIds.IntegritySfcVerifyOnly].Status);
        Assert.Equal(0, deniedElevated.StartCalls);
    }

    [Fact]
    public async Task DiagnosticsService_SafelyCancelsNonServicingCheck_WithoutDeferring()
    {
        var stubMonitoring = new StubHardwareMonitoringService(hasBattery: false);
        var cancellableElevated = new FakeCancellableChkdskClient();

        using var service = new DiagnosticsService(stubMonitoring, cancellableElevated);
        DiagnosticRunStartResponse started = service.StartChecks(
            new DiagnosticRunStartRequest([DiagnosticCheckIds.StorageChkdskReadOnly], VolumeLetter: "C:"));
        Assert.True(started.Started);

        await WaitUntilAsync(() => cancellableElevated.StartCalls > 0);

        DiagnosticCancelResponse cancel = service.CancelActiveRun();
        Assert.True(cancel.Accepted);
        Assert.False(cancel.DeferredForServicing);

        await WaitForIdleAsync(service);

        DiagnosticsStateSnapshot state = service.GetStateSnapshot();
        Assert.Equal(DiagnosticCheckStatus.Cancelled, state.LatestByCheckId[DiagnosticCheckIds.StorageChkdskReadOnly].Status);
    }

    [Fact]
    public void WebViewHostSecurity_ValidatesDiagnosticsBridgeRequests()
    {
        var stubMonitoring = new StubHardwareMonitoringService(hasBattery: false);
        var fakeElevated = new FakeElevatedDiagnosticsClient(allowElevation: true, servicingCompleteAfterPolls: 1);
        using var diagService = new DiagnosticsService(stubMonitoring, fakeElevated);

        var security = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            monitoringService: stubMonitoring,
            diagnosticsService: diagService);

        // Get state returns full catalog
        using (var stateDoc = JsonDocument.Parse(security.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"diagnostics:getState\",\"requestId\":\"g1\"}")))
        {
            Assert.True(stateDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(14, stateDoc.RootElement.GetProperty("payload").GetProperty("catalog").GetArrayLength());
        }

        // Empty check list rejected
        using (var emptyDoc = JsonDocument.Parse(security.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"diagnostics:startRun\",\"checkIds\":[]}")))
        {
            Assert.False(emptyDoc.RootElement.GetProperty("ok").GetBoolean());
        }

        // Non-allowlisted check rejected
        using (var badCheckDoc = JsonDocument.Parse(security.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"diagnostics:startRun\",\"checkIds\":[\"integrity:sfcScanNow\"]}")))
        {
            Assert.False(badCheckDoc.RootElement.GetProperty("ok").GetBoolean());
        }

        // Invalid volume rejected
        using (var badVolDoc = JsonDocument.Parse(security.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"diagnostics:startRun\",\"checkIds\":[\"storage:chkdskReadOnly\"],\"volumeLetter\":\"C: /f\"}")))
        {
            Assert.False(badVolDoc.RootElement.GetProperty("ok").GetBoolean());
        }
    }

    private static async Task WaitForIdleAsync(IDiagnosticsService service)
    {
        await WaitUntilAsync(() => !service.GetStateSnapshot().Progress.IsRunning);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Timed out waiting for diagnostic state condition.");
    }

    private sealed class RecordingElevatedHandlers : IElevatedOperationHandlers
    {
        public int StartCalls { get; private set; }
        public HelperCapabilitiesPayload GetCapabilities() => new(true, false, null, false, PrivilegedOperations.AllowedOperations.ToList());
        public AdvancedSensorSnapshotPayload SampleAdvancedSensors(bool allowActiveGpuPolling, bool includeMotherboardFans) =>
            new(DateTimeOffset.UtcNow, false, null, null, null, null, null, [], [], [], []);
        public DefenderStatus GetDefenderStatus() =>
            new(DateTimeOffset.UtcNow, DefenderProtectionState.Active, "Active", "Normal", true, true, true, true, true, null, null, null, null, [], "Fixture", true);
        public ElevatedDiagnosticJobStartPayload StartDiagnosticJob(string operation, string? volumeLetter)
        {
            StartCalls++;
            return new("0123456789abcdef0123456789abcdef", operation, true, DateTimeOffset.UtcNow);
        }
        public ElevatedDiagnosticJobStatusPayload PollDiagnosticJob(string jobId) =>
            new(jobId, PrivilegedOperations.DiagSfcVerifyOnly, true, false, true, 0,
                "Windows Resource Protection did not find any integrity violations.", null, 120, null);
        public ElevatedDiagnosticCancelPayload CancelDiagnosticJob(string jobId) =>
            new(jobId, false, true, "Deferred for servicing.");
        public void RequestShutdown() { }
    }

    private sealed class FakeElevatedDiagnosticsClient(bool allowElevation, int servicingCompleteAfterPolls) : IElevatedDiagnosticsClient
    {
        private int _polls;
        public int StartCalls { get; private set; }
        public bool IsElevatedHelperConnected => allowElevation;
        public bool EnsureElevatedForDiagnostics(out string? failureReason)
        {
            if (!allowElevation)
            {
                failureReason = "UAC elevation was declined by the user.";
                return false;
            }
            failureReason = null;
            return true;
        }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error)
        {
            StartCalls++;
            _polls = 0;
            error = null;
            payload = new("abcdef0123456789abcdef0123456789", operation, true, DateTimeOffset.UtcNow);
            return true;
        }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
        {
            _polls++;
            error = null;
            bool done = _polls >= servicingCompleteAfterPolls;
            payload = new(
                jobId,
                PrivilegedOperations.DiagSfcVerifyOnly,
                IsCompleted: done,
                WasCancelled: false,
                IsServicingOperation: true,
                ExitCode: done ? 0 : null,
                StdOut: done ? "Windows Resource Protection did not find any integrity violations." : null,
                StdErr: null,
                DurationMs: 250,
                Error: null);
            return true;
        }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
        {
            error = null;
            payload = new(jobId, false, true, "Servicing operations are never forcibly terminated.");
            return true;
        }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation) =>
            new(PrivilegedOperationStartOutcome.NotStarted, operation, "diag-fixture", DateTimeOffset.UtcNow, Error: "Diagnostics tests use read-only diagnostic jobs only.");
    }

    private sealed class FakeCancellableChkdskClient : IElevatedDiagnosticsClient
    {
        private volatile bool _cancelled;
        public int StartCalls { get; private set; }
        public bool IsElevatedHelperConnected => true;
        public bool EnsureElevatedForDiagnostics(out string? failureReason) { failureReason = null; return true; }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error)
        {
            StartCalls++;
            _cancelled = false;
            error = null;
            payload = new("11112222333344445555666677778888", operation, IsServicingOperation: false, DateTimeOffset.UtcNow);
            return true;
        }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
        {
            error = null;
            bool done = _cancelled;
            payload = new(jobId, PrivilegedOperations.DiagChkdskReadOnly, IsCompleted: done, WasCancelled: done,
                IsServicingOperation: false, ExitCode: null, StdOut: null, StdErr: null, DurationMs: 100, Error: null);
            return true;
        }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
        {
            _cancelled = true;
            error = null;
            payload = new(jobId, Cancelled: true, DeferredForServicing: false, Message: "Cancelled non-servicing CHKDSK job.");
            return true;
        }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation) =>
            new(PrivilegedOperationStartOutcome.NotStarted, operation, "chkdsk-fixture", DateTimeOffset.UtcNow, Error: "CHKDSK test uses read-only diagnostic jobs only.");
    }

    private sealed class StubHardwareMonitoringService(bool hasBattery) : IHardwareMonitoringService
    {
        public event EventHandler<TelemetrySnapshotEnvelope>? SnapshotUpdated { add { } remove { } }
        public MonitoringServiceState State => MonitoringServiceState.Running;
        public int SamplingIntervalMs => 2000;
        public bool SetSamplingIntervalSeconds(int intervalSeconds) => intervalSeconds is 2 or 5 or 10;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public ProcessTelemetry? GetLatestProcesses() => null;
        public TelemetryHistoryResponse GetHistory(string range) =>
            new(range, true, null, DateTimeOffset.UtcNow, null, null, [], new Dictionary<string, MetricSessionStats>());
        public void ClearSessionHistory() { }
        public TelemetrySnapshotEnvelope? GetLatestSnapshot()
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            TelemetryMetric Unavail(string id, string unit) =>
                TelemetryMetric.Unavailable("dev", id, id, unit, now, "Stub", MetricAvailabilityState.Unsupported);

            var inv = new HardwareInventory(
                now,
                new OsInventory("Windows 11", "10.0.26100", "X64", now.AddHours(-2)),
                new CpuInventory("cpu:0", "Stub CPU", "Stub", "X64", 8, 16, 3600, null, null, null, null, true, []),
                new MemoryInventory("mem:0", 16L * 1024 * 1024 * 1024, null, 2, []),
                [],
                new StorageInventory([], []),
                new BatteryInventory(hasBattery, null, null, null, null),
                [],
                false,
                []);

            return new TelemetrySnapshotEnvelope(
                now, 1, 10, 2000, MonitoringServiceState.Running, 7200, 0, inv,
                new CpuTelemetry("cpu:0", Unavail("cpu", "%"), Unavail("temp", "°C"), null, Unavail("freq", "MHz"), Unavail("pwr", "W"), Unavail("thr", ""), null, [], []),
                new MemoryTelemetry("mem:0", Unavail("tot", "GB"), Unavail("used", "GB"), Unavail("avail", "GB"), Unavail("pct", "%")),
                [],
                new StorageTelemetry([], []),
                new CoolingTelemetry([], [], null),
                new BatteryTelemetry(hasBattery, "AC Online", "No Battery", Unavail("chg", "%"), Unavail("des", "mWh"), Unavail("full", "mWh"), Unavail("wear", "%"), Unavail("cyc", ""), Unavail("rem", "min"), Unavail("rate", "W")),
                new NetworkTelemetry(null, []),
                0, 0, now, 0,
                new Dictionary<string, MetricSessionStats>(),
                new HistorySamplePoint(now, null, null, null, null, null));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() { }
    }
}
