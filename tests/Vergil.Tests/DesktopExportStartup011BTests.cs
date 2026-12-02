using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Vergil.Core.Contracts;
using Vergil.Core.Maintenance;
using Vergil.Core.Messaging;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Core.Settings;
using Vergil.Core.Telemetry;
using Vergil.Desktop.Services;
using Vergil.Infrastructure;
using Vergil.Infrastructure.Maintenance;
using Vergil.Infrastructure.Persistence;
using Vergil.Infrastructure.Settings;
using Xunit;

namespace Vergil.Tests;

/// <summary>
/// Reproducible regression suite for Task 011B P2 findings:
/// - V-24: Nonblocking desktop/WebView request handling, typed routing, bounded concurrency,
///         mutation serialization/deduplication, UI dispatcher isolation, and safe shutdown/disposal.
///         (Automated dispatcher tests — distinct from live interactive WPF responsiveness measurements.)
/// - V-26: Truthful and transactional activity log exports (empty, query failure, destination write failure,
///         atomic replacement, temp cleanup, 10,001-row truncation disclosure, and escaping retention).
/// - V-29: Startup registration ownership verification, safe compensation on settings failure,
///         concurrent modification protection, and post-restart discrepancy detection.
///         (Uses injected in-memory registry backends — never touches real Windows HKCU Run.)
/// </summary>
public sealed class DesktopExportStartup011BTests : IDisposable
{
    private const string TrustedOrigin = "https://app.vergil.local/index.html";
    private readonly string _tempDir;

    public DesktopExportStartup011BTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"vergil-011b-des-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    // =========================================================================
    // V-24 — Nonblocking Desktop & WebView Request Handling (Automated Dispatcher Tests)
    // =========================================================================

    [Fact]
    public async Task V24_SlowProvider_DoesNotBlockUnrelatedUiDispatchWork()
    {
        using var slowRelease = new ManualResetEventSlim(false);
        using var slowEntered = new ManualResetEventSlim(false);
        var uiDispatcher = new TestUiThreadDispatcher();
        var delivered = new ConcurrentQueue<string>();

        var slowDefender = new DelayedDefenderProvider(() =>
        {
            slowEntered.Set();
            slowRelease.Wait(TimeSpan.FromSeconds(5));
            return new DefenderStatus(DateTimeOffset.UtcNow, DefenderProtectionState.Active, "OK", null, true, true, true, true, true, null, null, null, null, [], "Test", false);
        });

        var security = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            defenderProvider: slowDefender,
            uiDispatcher: uiDispatcher);

        using var bridge = new WebViewBridgeDispatcher(security, uiDispatcher, json => delivered.Enqueue(json));

        // Dispatch slow Defender query from simulated UI thread -> must return immediately without blocking!
        Task slowTask = uiDispatcher.RunOnUi(() => bridge.DispatchAsync(
            TrustedOrigin,
            """{"action":"security:getDefenderStatus","requestId":"slow-1"}"""));

        Assert.True(slowEntered.Wait(TimeSpan.FromSeconds(5)));

        // While slow provider is still blocked on background thread, unrelated UI metadata request completes immediately!
        Task fastTask = uiDispatcher.RunOnUi(() => bridge.DispatchAsync(
            TrustedOrigin,
            """{"action":"app:getMetadata","requestId":"fast-1"}"""));

        await fastTask.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(delivered.TryDequeue(out string? fastResp));
        using (var doc = JsonDocument.Parse(fastResp!))
        {
            Assert.Equal("fast-1", doc.RootElement.GetProperty("requestId").GetString());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        }

        // Release slow provider and confirm its response arrives cleanly on UI dispatcher.
        slowRelease.Set();
        await slowTask.WaitAsync(TimeSpan.FromSeconds(5));
        uiDispatcher.DrainPosted();

        Assert.True(delivered.TryDequeue(out string? slowResp));
        using (var doc = JsonDocument.Parse(slowResp!))
        {
            Assert.Equal("slow-1", doc.RootElement.GetProperty("requestId").GetString());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        }
    }

    [Fact]
    public async Task V24_InvalidRequests_NeverReachBackgroundHandlers()
    {
        int defenderCalls = 0;
        var uiDispatcher = new TestUiThreadDispatcher();
        var delivered = new ConcurrentQueue<string>();
        var defender = new DelayedDefenderProvider(() =>
        {
            Interlocked.Increment(ref defenderCalls);
            return new DefenderStatus(DateTimeOffset.UtcNow, DefenderProtectionState.Active, "OK", null, true, true, true, true, true, null, null, null, null, [], "Test", false);
        });

        var security = new WebViewHostSecurity(new FoundationMetadataProvider(), defenderProvider: defender, uiDispatcher: uiDispatcher);
        using var bridge = new WebViewBridgeDispatcher(security, uiDispatcher, json => delivered.Enqueue(json));

        // 1. Untrusted origin
        await bridge.DispatchAsync("https://evil.example/", """{"action":"security:getDefenderStatus","requestId":"bad-1"}""");
        // 2. Malformed JSON
        await bridge.DispatchAsync(TrustedOrigin, "{ not-json");
        // 3. Disallowed action
        await bridge.DispatchAsync(TrustedOrigin, """{"action":"shell:exec","requestId":"bad-3"}""");
        // 4. Oversized payload
        string oversized = "{\"action\":\"security:getDefenderStatus\",\"keyword\":\"" + new string('A', 5000) + "\"}";
        await bridge.DispatchAsync(TrustedOrigin, oversized);

        uiDispatcher.DrainPosted();
        Assert.Equal(0, defenderCalls);
        Assert.Equal(4, delivered.Count);
        foreach (string msg in delivered)
        {
            using var doc = JsonDocument.Parse(msg);
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        }
    }

    [Fact]
    public async Task V24_TypedRouting_DoesNotRelyOnSubstringMatching()
    {
        string dbPath = Path.Combine(_tempDir, "v24-typed.db");
        using var store = new SqlitePersistenceStore(dbPath);
        store.RecordEvent(new ActivityEventCreateRequest(
            ActivityCategory.System, ActivitySeverity.Info, "test:sub", "\"updates:discover\"", "Contains action substring", ActivityResult.Info));
        await store.FlushAsync();

        var uiDispatcher = new TestUiThreadDispatcher();
        var delivered = new ConcurrentQueue<string>();
        var security = new WebViewHostSecurity(new FoundationMetadataProvider(), persistenceStore: store, uiDispatcher: uiDispatcher);
        using var bridge = new WebViewBridgeDispatcher(security, uiDispatcher, json => delivered.Enqueue(json));

        // Raw JSON contains "\"updates:discover\"" inside the keyword field, NOT as the action!
        string payload = """{"action":"activity:query","keyword":"\"updates:discover\"","range":"24h","requestId":"typed-1"}""";
        ValidatedWebMessage parsed = security.ValidateAndParseWebMessage(TrustedOrigin, payload);
        Assert.True(parsed.IsValid);
        Assert.Equal(HostBridgeActionKind.QueryActivityEvents, parsed.ActionKind);
        Assert.Equal(BridgeExecutionLane.BackgroundRead, WebViewBridgeDispatcher.ClassifyExecutionLane(parsed.ActionKind));

        // InlineFast action with unrelated field containing "\"updates:discover\"" stays InlineFast.
        ValidatedWebMessage metaParsed = security.ValidateAndParseWebMessage(
            TrustedOrigin,
            """{"action":"app:getMetadata","keyword":"\"updates:discover\"","requestId":"typed-2"}""");
        Assert.True(metaParsed.IsValid);
        Assert.Equal(HostBridgeActionKind.GetMetadata, metaParsed.ActionKind);
        Assert.Equal(BridgeExecutionLane.InlineFast, WebViewBridgeDispatcher.ClassifyExecutionLane(metaParsed.ActionKind));

        await bridge.DispatchAsync(TrustedOrigin, payload);
        uiDispatcher.DrainPosted();
        Assert.True(delivered.TryDequeue(out string? resp));
        using var doc = JsonDocument.Parse(resp!);
        Assert.Equal(HostBridgeActions.QueryActivityEvents, doc.RootElement.GetProperty("action").GetString());
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task V24_NativeConfirmationAndExportDialog_UseUiDispatcher_WhileBackgroundWorkRunsOffUiThread()
    {
        string dbPath = Path.Combine(_tempDir, "v24-ui-dialog.db");
        string exportDest = Path.Combine(_tempDir, "v24-export.csv");
        using var store = new SqlitePersistenceStore(dbPath);
        store.RecordEvent(new ActivityEventCreateRequest(ActivityCategory.System, ActivitySeverity.Info, "test:exp", "Export row", "Desc", ActivityResult.Success));
        await store.FlushAsync();

        var uiDispatcher = new TestUiThreadDispatcher();
        bool dialogRanOnUiThread = false;
        bool nativeAuthRanOnUiThread = false;
        bool allPostsRanOnUiThread = true;

        var authorizer = new DispatcherCheckingAuthorizer(uiDispatcher, () =>
        {
            nativeAuthRanOnUiThread = uiDispatcher.CheckAccess();
            return false; // User cancels native dialog -> safe, no elevation triggered
        });

        using var maint = new MaintenanceService(
            new NeverCalledElevatedClient(),
            persistenceStore: store,
            mutationAuthorizer: authorizer);

        var security = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            persistenceStore: store,
            maintenanceService: maint,
            selectExportDestination: (_, _) =>
            {
                dialogRanOnUiThread = uiDispatcher.CheckAccess();
                return exportDest;
            },
            uiDispatcher: uiDispatcher);

        var delivered = new ConcurrentQueue<string>();
        using var bridge = new WebViewBridgeDispatcher(security, uiDispatcher, json =>
        {
            if (!uiDispatcher.CheckAccess())
            {
                allPostsRanOnUiThread = false;
            }
            delivered.Enqueue(json);
        });

        // 1. Export invokes SaveFileDialog on UI dispatcher while writing file off UI thread.
        Task expTask = uiDispatcher.RunOnUi(() => bridge.DispatchAsync(
            TrustedOrigin,
            """{"action":"activity:export","format":"csv","range":"24h","requestId":"dlg-1"}"""));

        // Pump UI dispatcher while background task invokes UI dialog.
        await PumpUntilCompletedAsync(uiDispatcher, expTask, TimeSpan.FromSeconds(5));
        uiDispatcher.DrainPosted();

        Assert.True(dialogRanOnUiThread);
        Assert.True(File.Exists(exportDest));

        // 2. Privileged maintenance confirmation invokes authorizer on UI dispatcher.
        Task maintTask = uiDispatcher.RunOnUi(() => bridge.DispatchAsync(
            TrustedOrigin,
            """{"action":"maintenance:execute","operationId":"servicing:sfcScanNow","confirmed":true,"requestId":"auth-1"}"""));

        await PumpUntilCompletedAsync(uiDispatcher, maintTask, TimeSpan.FromSeconds(5));
        uiDispatcher.DrainPosted();

        Assert.True(nativeAuthRanOnUiThread);
        Assert.True(allPostsRanOnUiThread);
        Assert.Equal(2, delivered.Count);
    }

    [Fact]
    public async Task V24_ConcurrentMutatingRequests_AreSafelySerializedOrRejected()
    {
        var uiDispatcher = new TestUiThreadDispatcher();
        var delivered = new ConcurrentQueue<string>();
        using var gate = new ManualResetEventSlim(false);
        using var firstEntered = new ManualResetEventSlim(false);
        int activeOverlap = 0;
        int maxOverlap = 0;
        var settingsOrder = new ConcurrentQueue<string>();

        var slowStore = new InterceptingSettingsStore(Path.Combine(_tempDir, "v24-settings.json"), settings =>
        {
            int nowActive = Interlocked.Increment(ref activeOverlap);
            maxOverlap = Math.Max(maxOverlap, nowActive);
            settingsOrder.Enqueue(settings.Language);
            if (settings.Language == "it")
            {
                firstEntered.Set();
                gate.Wait(TimeSpan.FromSeconds(5));
            }
            Interlocked.Decrement(ref activeOverlap);
        });

        var security = new WebViewHostSecurity(new FoundationMetadataProvider(), settingsStore: slowStore, uiDispatcher: uiDispatcher);
        using var bridge = new WebViewBridgeDispatcher(security, uiDispatcher, json => delivered.Enqueue(json));

        // Part A: Sequential settings updates are strictly serialized without overlap.
        Task s1 = bridge.DispatchAsync(TrustedOrigin, """{"action":"settings:update","settings":{"language":"it"},"requestId":"m1"}""");
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(5)));
        Task s2 = bridge.DispatchAsync(TrustedOrigin, """{"action":"settings:update","settings":{"language":"en"},"requestId":"m2"}""");

        // Part B: Duplicate concurrent non-idempotent mutating action (storage:clearData) is rejected!
        using var clearGate = new ManualResetEventSlim(false);
        using var clearEntered = new ManualResetEventSlim(false);
        string dbPath = Path.Combine(_tempDir, "v24-dup.db");
        using var dbStore = new SqlitePersistenceStore(dbPath, 7, 90, 16, 64, 32, op =>
        {
            if (op == "clear:activity")
            {
                clearEntered.Set();
                clearGate.Wait(TimeSpan.FromSeconds(5));
            }
        });

        var dupDelivered = new ConcurrentQueue<string>();
        var dupSecurity = new WebViewHostSecurity(new FoundationMetadataProvider(), persistenceStore: dbStore, uiDispatcher: uiDispatcher);
        using var dupBridge = new WebViewBridgeDispatcher(dupSecurity, uiDispatcher, json => dupDelivered.Enqueue(json));

        Task c1 = dupBridge.DispatchAsync(TrustedOrigin, """{"action":"storage:clearData","target":"activity","confirmed":true,"requestId":"c1"}""");
        Assert.True(clearEntered.Wait(TimeSpan.FromSeconds(5)));
        Task c2 = dupBridge.DispatchAsync(TrustedOrigin, """{"action":"storage:clearData","target":"activity","confirmed":true,"requestId":"c2"}""");
        await c2.WaitAsync(TimeSpan.FromSeconds(2));

        clearGate.Set();
        await c1.WaitAsync(TimeSpan.FromSeconds(5));

        gate.Set();
        await Task.WhenAll(s1, s2).WaitAsync(TimeSpan.FromSeconds(5));
        uiDispatcher.DrainPosted();

        Assert.Equal(1, maxOverlap);
        Assert.Equal(["it", "en"], settingsOrder.ToArray());

        string[] dupMsgs = dupDelivered.ToArray();
        Assert.Equal(2, dupMsgs.Length);
        Assert.Contains(dupMsgs, m => m.Contains("\"requestId\":\"c2\"", StringComparison.Ordinal) && m.Contains("\"ok\":false", StringComparison.Ordinal) && m.Contains("already in progress", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task V24_ShutdownAndDisposal_CancelsPendingWork_AndSuppressesLateResponses()
    {
        using var releaseSlow = new ManualResetEventSlim(false);
        using var enteredSlow = new ManualResetEventSlim(false);
        var uiDispatcher = new TestUiThreadDispatcher();
        int sinkDeliveriesAfterDispose = 0;
        int isUiDisposed = 0;

        var slowDefender = new DelayedDefenderProvider(() =>
        {
            enteredSlow.Set();
            releaseSlow.Wait(TimeSpan.FromSeconds(5));
            return new DefenderStatus(DateTimeOffset.UtcNow, DefenderProtectionState.Active, "Late", null, true, true, true, true, true, null, null, null, null, [], "Test", false);
        });

        var security = new WebViewHostSecurity(new FoundationMetadataProvider(), defenderProvider: slowDefender, uiDispatcher: uiDispatcher);
        var bridge = new WebViewBridgeDispatcher(security, uiDispatcher, _ =>
        {
            if (Volatile.Read(ref isUiDisposed) != 0)
            {
                Interlocked.Increment(ref sinkDeliveriesAfterDispose);
            }
        });

        Task slowReq = bridge.DispatchAsync(TrustedOrigin, """{"action":"security:getDefenderStatus","requestId":"late-1"}""");
        Assert.True(enteredSlow.Wait(TimeSpan.FromSeconds(5)));

        // Shut down with short timeout while slow provider is still running, then mark UI disposed!
        bool drained = await bridge.ShutdownAsync(TimeSpan.FromMilliseconds(150));
        Interlocked.Exchange(ref isUiDisposed, 1);
        Assert.False(drained);
        Assert.True(bridge.IsDisposed);

        // Now let slow provider finish late -> late response MUST NOT reach the disposed UI sink!
        releaseSlow.Set();
        await slowReq.WaitAsync(TimeSpan.FromSeconds(5));
        uiDispatcher.DrainPosted();

        Assert.Equal(0, sinkDeliveriesAfterDispose);
    }

    // =========================================================================
    // V-26 — Truthful & Transactional Data Exports
    // =========================================================================

    [Fact]
    public async Task V26_SuccessfulEmptyExport_SucceedsTruthfullyWithZeroCount()
    {
        string dbPath = Path.Combine(_tempDir, "v26-empty.db");
        string dest = Path.Combine(_tempDir, "empty-export.csv");
        using var store = new SqlitePersistenceStore(dbPath);
        await store.FlushAsync();

        var security = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            persistenceStore: store,
            selectExportDestination: (_, _) => dest);

        using var doc = JsonDocument.Parse(security.HandleWebMessage(
            TrustedOrigin,
            """{"action":"activity:export","format":"csv","range":"24h","requestId":"exp-empty"}"""));

        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        JsonElement payload = doc.RootElement.GetProperty("payload");
        Assert.True(payload.GetProperty("exported").GetBoolean());
        Assert.False(payload.GetProperty("failed").GetBoolean());
        Assert.False(payload.GetProperty("isTruncated").GetBoolean());
        Assert.Equal(0, payload.GetProperty("exportedCount").GetInt32());
        Assert.Equal(0, payload.GetProperty("totalMatchingCount").GetInt32());
        Assert.True(File.Exists(dest));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.vergil.tmp"));
    }

    [Fact]
    public void V26_DatabaseQueryFailure_ReportsFailure_AndPreservesExistingDestination()
    {
        string dbPath = Path.Combine(_tempDir, "v26-qfail.db");
        string dest = Path.Combine(_tempDir, "existing-report.csv");
        const string originalContent = "PRE-EXISTING IMPORTANT EXPORT CONTENT\n";
        File.WriteAllText(dest, originalContent);

        using var failingStore = new SqlitePersistenceStore(
            dbPath, 7, 90, 16, 64, 32,
            beforeOperationHook: op =>
            {
                if (op == "query:export") throw new SqliteException("Simulated SQLite read corruption", 11);
            });

        var security = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            persistenceStore: failingStore,
            selectExportDestination: (_, _) => dest);

        using var doc = JsonDocument.Parse(security.HandleWebMessage(
            TrustedOrigin,
            """{"action":"activity:export","format":"csv","range":"24h","requestId":"exp-fail"}"""));

        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        JsonElement payload = doc.RootElement.GetProperty("payload");
        Assert.False(payload.GetProperty("exported").GetBoolean());
        Assert.True(payload.GetProperty("failed").GetBoolean());
        Assert.Contains("Simulated SQLite read corruption", doc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);

        // Existing destination file MUST be completely preserved byte-for-byte!
        Assert.Equal(originalContent, File.ReadAllText(dest));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.vergil.tmp"));
    }

    [Fact]
    public async Task V26_DestinationWriteFailure_CleansUpTempFiles_AndPreservesExistingDestination()
    {
        string dbPath = Path.Combine(_tempDir, "v26-wfail.db");
        string dest = Path.Combine(_tempDir, "locked-export.txt");
        const string originalContent = "ORIGINAL LOCKED CONTENT";
        File.WriteAllText(dest, originalContent);

        using var store = new SqlitePersistenceStore(dbPath);
        store.RecordEvent(new ActivityEventCreateRequest(ActivityCategory.System, ActivitySeverity.Info, "t:1", "Row 1", "Desc", ActivityResult.Success));
        await store.FlushAsync();

        var security = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            persistenceStore: store,
            selectExportDestination: (_, _) => dest);

        // Hold an exclusive lock on the destination file so atomic replacement fails!
        using (var lockStream = new FileStream(dest, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using var doc = JsonDocument.Parse(security.HandleWebMessage(
                TrustedOrigin,
                """{"action":"activity:export","format":"txt","range":"24h","requestId":"exp-lock"}"""));

            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("payload").GetProperty("failed").GetBoolean());
        }

        // Original destination preserved AND zero leftover temp files!
        Assert.Equal(originalContent, File.ReadAllText(dest));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.vergil.tmp"));
    }

    [Fact]
    public async Task V26_SuccessfulReplacement_Truncated10001Rows_AndEscapingRetained()
    {
        string dbPath = Path.Combine(_tempDir, "v26-trunc.db");
        string csvDest = Path.Combine(_tempDir, "export.csv");
        string htmlDest = Path.Combine(_tempDir, "export.html");
        string txtDest = Path.Combine(_tempDir, "export.txt");
        File.WriteAllText(csvDest, "OLD STALE CSV");

        using var store = new SqlitePersistenceStore(dbPath);
        await store.FlushAsync();

        // Bulk insert 10,001 rows directly into SQLite (including malicious CSV/HTML payloads in newest row) for fast real-SQLite 10,001-row test!
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=false"))
        {
            conn.Open();
            using SqliteTransaction tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO activity_events (timestamp_utc, timestamp_ms, category, severity, event_type, title, description, result, details)
                VALUES (@tsUtc, @tsMs, 'System', 'Info', 'bulk:row', @title, @desc, 'Success', @details);
                """;
            var pTsUtc = cmd.Parameters.Add("@tsUtc", SqliteType.Text);
            var pTsMs = cmd.Parameters.Add("@tsMs", SqliteType.Integer);
            var pTitle = cmd.Parameters.Add("@title", SqliteType.Text);
            var pDesc = cmd.Parameters.Add("@desc", SqliteType.Text);
            var pDet = cmd.Parameters.Add("@details", SqliteType.Text);
            cmd.Prepare();

            for (int i = 0; i < 10_001; i++)
            {
                DateTimeOffset rowTs = now.AddSeconds(-10_005 + i);
                pTsUtc.Value = rowTs.ToString("O");
                pTsMs.Value = rowTs.ToUnixTimeMilliseconds();
                pTitle.Value = i == 10_000 ? "=CMD|' /C calc'!A0" : $"Row {i}";
                pDesc.Value = i == 10_000 ? "<script>alert(1)</script>" : "Normal";
                pDet.Value = i == 10_000 ? "+SUM(A1:A5)" : "OK";
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        string currentDest = csvDest;
        var security = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            persistenceStore: store,
            selectExportDestination: (_, _) => currentDest);

        // 1. CSV export replaces existing file, discloses truncation (10,000 of 10,001), and preserves formula escaping!
        using (var csvDoc = JsonDocument.Parse(security.HandleWebMessage(
            TrustedOrigin,
            """{"action":"activity:export","format":"csv","range":"all","requestId":"t-csv"}""")))
        {
            Assert.True(csvDoc.RootElement.GetProperty("ok").GetBoolean());
            JsonElement p = csvDoc.RootElement.GetProperty("payload");
            Assert.True(p.GetProperty("exported").GetBoolean());
            Assert.True(p.GetProperty("isTruncated").GetBoolean());
            Assert.Equal(10_000, p.GetProperty("exportedCount").GetInt32());
            Assert.Equal(10_001, p.GetProperty("totalMatchingCount").GetInt32());
            Assert.Equal(10_000, p.GetProperty("appliedLimit").GetInt32());
            Assert.Contains("truncated", p.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
        }

        string csvText = File.ReadAllText(csvDest);
        Assert.DoesNotContain("OLD STALE CSV", csvText, StringComparison.Ordinal);
        Assert.Contains("\"'=CMD|' /C calc'!A0\"", csvText, StringComparison.Ordinal);
        Assert.Contains("\"'+SUM(A1:A5)\"", csvText, StringComparison.Ordinal);

        // 2. HTML export discloses truncation in header and preserves HTML entity escaping!
        currentDest = htmlDest;
        using (var htmlDoc = JsonDocument.Parse(security.HandleWebMessage(
            TrustedOrigin,
            """{"action":"activity:export","format":"html","range":"all","requestId":"t-html"}""")))
        {
            Assert.True(htmlDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(htmlDoc.RootElement.GetProperty("payload").GetProperty("isTruncated").GetBoolean());
        }

        string htmlText = File.ReadAllText(htmlDest);
        Assert.Contains("Truncated export", htmlText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script>alert(1)</script>", htmlText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", htmlText, StringComparison.Ordinal);

        // 3. TXT export discloses truncation!
        currentDest = txtDest;
        using (var txtDoc = JsonDocument.Parse(security.HandleWebMessage(
            TrustedOrigin,
            """{"action":"activity:export","format":"txt","range":"all","requestId":"t-txt"}""")))
        {
            Assert.True(txtDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(txtDoc.RootElement.GetProperty("payload").GetProperty("isTruncated").GetBoolean());
        }
        Assert.Contains("Truncation Notice:", File.ReadAllText(txtDest), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.vergil.tmp"));
    }

    // =========================================================================
    // V-29 — Startup Registration & Settings Consistency (Mocked HKCU Backend Only)
    // =========================================================================

    [Fact]
    public void V29_EnableDisableAndExistingOwnedEntry_WorkConsistently()
    {
        string settingsPath = Path.Combine(_tempDir, "v29-ok-settings.json");
        var regBackend = new ScriptedRunKeyBackend();
        string stableExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VERGIL", "Vergil.Desktop.exe");

        var settingsStore = new JsonAppSettingsStore(settingsPath);
        var registrar = new WindowsStartupRegistrar(
            currentExecutablePath: stableExe,
            registryBackend: regBackend,
            fileExists: _ => true,
            containsReparsePoint: _ => false);

        var security = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            settingsStore: settingsStore,
            startupRegistrar: registrar);

        // Enable startup + minimized
        using (var enableDoc = JsonDocument.Parse(security.HandleWebMessage(
            TrustedOrigin,
            """{"action":"settings:update","settings":{"startWithWindows":true,"startMinimized":true},"requestId":"u1"}""")))
        {
            Assert.True(enableDoc.RootElement.GetProperty("ok").GetBoolean());
            JsonElement st = enableDoc.RootElement.GetProperty("payload").GetProperty("startupStatus");
            Assert.True(st.GetProperty("isRegistered").GetBoolean());
            Assert.False(st.GetProperty("hasStateDiscrepancy").GetBoolean());
            Assert.Equal($"\"{stableExe}\" --minimized", regBackend.GetValue("VERGIL"));
        }

        // Re-applying enable when existing correctly owned entry is already present succeeds idempotently.
        StartupRegistrationUpdateResult idempotent = registrar.Apply(enable: true, startMinimized: true);
        Assert.True(idempotent.Succeeded);
        Assert.False(idempotent.RegistryModified);
        Assert.Equal(StartupEntryOwnership.OwnedByCurrentVergil, idempotent.Status.EntryOwnership);

        // Disable removes ONLY owned entry and updates settings cleanly.
        using (var disableDoc = JsonDocument.Parse(security.HandleWebMessage(
            TrustedOrigin,
            """{"action":"settings:update","settings":{"startWithWindows":false},"requestId":"u2"}""")))
        {
            Assert.True(disableDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Null(regBackend.GetValue("VERGIL"));
            Assert.False(settingsStore.GetCurrent().StartWithWindows);
        }
    }

    [Fact]
    public void V29_RegistryRegistrationFailure_DoesNotReportSuccessOrEnableSetting()
    {
        string settingsPath = Path.Combine(_tempDir, "v29-reg-fail.json");
        var regBackend = new ScriptedRunKeyBackend { ThrowOnSet = () => new UnauthorizedAccessException("Simulated HKCU write denied") };
        string stableExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VERGIL", "Vergil.Desktop.exe");

        var settingsStore = new JsonAppSettingsStore(settingsPath);
        var registrar = new WindowsStartupRegistrar(stableExe, regBackend, fileExists: _ => true, containsReparsePoint: _ => false);
        var security = new WebViewHostSecurity(new FoundationMetadataProvider(), settingsStore: settingsStore, startupRegistrar: registrar);

        using var doc = JsonDocument.Parse(security.HandleWebMessage(
            TrustedOrigin,
            """{"action":"settings:update","settings":{"startWithWindows":true},"requestId":"rf1"}"""));

        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(settingsStore.GetCurrent().StartWithWindows);
        Assert.Null(regBackend.GetValue("VERGIL"));
        Assert.Contains("HKCU write denied", doc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void V29_SettingsPersistenceFailure_SafelyCompensatesRegistry_AndSurfacesCompensationFailure()
    {
        string stableExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VERGIL", "Vergil.Desktop.exe");

        // Case A: Registry enable succeeds, settings save throws -> safe compensation deletes newly added VERGIL entry!
        var regA = new ScriptedRunKeyBackend();
        var registrarA = new WindowsStartupRegistrar(stableExe, regA, fileExists: _ => true, containsReparsePoint: _ => false);
        var failingStoreA = new FailingSaveSettingsStore(AppSettings.Default, "Disk full saving settings.json");
        var securityA = new WebViewHostSecurity(new FoundationMetadataProvider(), settingsStore: failingStoreA, startupRegistrar: registrarA);

        using (var docA = JsonDocument.Parse(securityA.HandleWebMessage(
            TrustedOrigin,
            """{"action":"settings:update","settings":{"startWithWindows":true},"requestId":"comp-ok"}""")))
        {
            Assert.False(docA.RootElement.GetProperty("ok").GetBoolean());
            Assert.Null(regA.GetValue("VERGIL")); // Rolled back cleanly!
            Assert.Contains("rolled back", docA.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
            Assert.False(docA.RootElement.GetProperty("payload").GetProperty("startupStatus").GetProperty("isRegistered").GetBoolean());
        }

        // Case B: Registry enable succeeds, settings save throws, AND rollback DeleteValue ALSO throws -> surfaces unresolved failure!
        var regB = new ScriptedRunKeyBackend { ThrowOnDelete = () => new IOException("Simulated rollback registry failure") };
        var registrarB = new WindowsStartupRegistrar(stableExe, regB, fileExists: _ => true, containsReparsePoint: _ => false);
        var failingStoreB = new FailingSaveSettingsStore(AppSettings.Default, "Disk full saving settings.json");
        var securityB = new WebViewHostSecurity(new FoundationMetadataProvider(), settingsStore: failingStoreB, startupRegistrar: registrarB);

        using (var docB = JsonDocument.Parse(securityB.HandleWebMessage(
            TrustedOrigin,
            """{"action":"settings:update","settings":{"startWithWindows":true},"requestId":"comp-fail"}""")))
        {
            Assert.False(docB.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("failed to roll back", docB.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
            Assert.True(docB.RootElement.GetProperty("payload").GetProperty("startupStatus").GetProperty("hasStateDiscrepancy").GetBoolean());
        }
    }

    [Fact]
    public void V29_ExistingUnrelatedValueWithSameName_IsNeverOverwrittenOrDeleted()
    {
        string stableExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VERGIL", "Vergil.Desktop.exe");
        string[] unrelatedValues =
        [
            "\"C:\\Program Files\\OtherVendor\\OtherTool.exe\" --tray",
            $"\"{stableExe}\" --unexpected-custom-flag",
            "<non-string:Int32>"
        ];

        foreach (string unrelated in unrelatedValues)
        {
            var reg = new ScriptedRunKeyBackend();
            reg.SetValue("VERGIL", unrelated);

            var registrar = new WindowsStartupRegistrar(stableExe, reg, fileExists: _ => true, containsReparsePoint: _ => false);

            StartupRegistrationStatus status = registrar.GetStatus();
            Assert.False(status.IsRegistered);
            Assert.True(status.HasUnrelatedEntry);
            Assert.Equal(StartupEntryOwnership.UnrelatedEntry, status.EntryOwnership);

            // Enable MUST NOT overwrite unrelated entry!
            StartupRegistrationUpdateResult enableRes = registrar.Apply(enable: true, startMinimized: false);
            Assert.False(enableRes.Succeeded);
            Assert.Equal(unrelated, reg.GetValue("VERGIL"));

            // Disable MUST NOT delete unrelated entry!
            StartupRegistrationUpdateResult disableRes = registrar.Apply(enable: false, startMinimized: false);
            Assert.False(disableRes.Succeeded);
            Assert.Equal(unrelated, reg.GetValue("VERGIL"));
        }
    }

    [Fact]
    public void V29_UnexpectedRegistryModificationDuringCompensation_SkipsBlindOverwrite()
    {
        string stableExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VERGIL", "Vergil.Desktop.exe");
        const string externalReplacement = "\"C:\\ExternalApp\\App.exe\"";
        var reg = new ScriptedRunKeyBackend();
        var registrar = new WindowsStartupRegistrar(stableExe, reg, fileExists: _ => true, containsReparsePoint: _ => false);

        // Simulate external process modifying HKCU\...\Run\VERGIL right when settings.Save() is attempted and fails!
        var storeWithConcurrentRegEdit = new FailingSaveSettingsStore(AppSettings.Default, "Simulated settings failure", onSaveAttempt: () =>
        {
            reg.SetValue("VERGIL", externalReplacement);
        });

        var security = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            settingsStore: storeWithConcurrentRegEdit,
            startupRegistrar: registrar);

        using var doc = JsonDocument.Parse(security.HandleWebMessage(
            TrustedOrigin,
            """{"action":"settings:update","settings":{"startWithWindows":true},"requestId":"conc-comp"}"""));

        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        // External modification MUST be preserved untouched (never blindly deleted/restored)!
        Assert.Equal(externalReplacement, reg.GetValue("VERGIL"));
        Assert.Contains("changed independently", doc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(doc.RootElement.GetProperty("payload").GetProperty("startupStatus").GetProperty("hasStateDiscrepancy").GetBoolean());
    }

    [Fact]
    public void V29_RestartWithMismatchedRegistryAndSettingsState_DetectsAndReportsDiscrepancies()
    {
        string stableExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VERGIL", "Vergil.Desktop.exe");

        // Mismatch 1: settings.StartWithWindows=true, but registry entry was removed externally before restart.
        {
            string path = Path.Combine(_tempDir, "v29-m1.json");
            var store = new JsonAppSettingsStore(path);
            store.Save(AppSettings.Default with { StartWithWindows = true });
            var reg = new ScriptedRunKeyBackend(); // Empty
            var registrar = new WindowsStartupRegistrar(stableExe, reg, fileExists: _ => true, containsReparsePoint: _ => false);
            var security = new WebViewHostSecurity(new FoundationMetadataProvider(), settingsStore: store, startupRegistrar: registrar);

            using var doc = JsonDocument.Parse(security.HandleWebMessage(TrustedOrigin, """{"action":"settings:get","requestId":"g1"}"""));
            JsonElement payload = doc.RootElement.GetProperty("payload");
            JsonElement st = payload.GetProperty("startupStatus");
            Assert.False(st.GetProperty("isRegistered").GetBoolean());
            Assert.True(st.GetProperty("hasStateDiscrepancy").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("warningMessage").GetString()));
        }

        // Mismatch 2: settings.StartWithWindows=false, but owned VERGIL registry entry is present!
        {
            string path = Path.Combine(_tempDir, "v29-m2.json");
            var store = new JsonAppSettingsStore(path);
            store.Save(AppSettings.Default with { StartWithWindows = false });
            var reg = new ScriptedRunKeyBackend();
            reg.SetValue("VERGIL", $"\"{stableExe}\"");
            var registrar = new WindowsStartupRegistrar(stableExe, reg, fileExists: _ => true, containsReparsePoint: _ => false);
            var security = new WebViewHostSecurity(new FoundationMetadataProvider(), settingsStore: store, startupRegistrar: registrar);

            using var doc = JsonDocument.Parse(security.HandleWebMessage(TrustedOrigin, """{"action":"settings:get","requestId":"g2"}"""));
            JsonElement st = doc.RootElement.GetProperty("payload").GetProperty("startupStatus");
            Assert.True(st.GetProperty("isRegistered").GetBoolean());
            Assert.True(st.GetProperty("hasStateDiscrepancy").GetBoolean());
        }

        // Mismatch 3: Both enabled, but settings.StartMinimized=true while registry lacks --minimized!
        {
            string path = Path.Combine(_tempDir, "v29-m3.json");
            var store = new JsonAppSettingsStore(path);
            store.Save(AppSettings.Default with { StartWithWindows = true, StartMinimized = true });
            var reg = new ScriptedRunKeyBackend();
            reg.SetValue("VERGIL", $"\"{stableExe}\""); // Missing --minimized!
            var registrar = new WindowsStartupRegistrar(stableExe, reg, fileExists: _ => true, containsReparsePoint: _ => false);
            var security = new WebViewHostSecurity(new FoundationMetadataProvider(), settingsStore: store, startupRegistrar: registrar);

            using var doc = JsonDocument.Parse(security.HandleWebMessage(TrustedOrigin, """{"action":"settings:get","requestId":"g3"}"""));
            JsonElement st = doc.RootElement.GetProperty("payload").GetProperty("startupStatus");
            Assert.True(st.GetProperty("isRegistered").GetBoolean());
            Assert.True(st.GetProperty("hasStateDiscrepancy").GetBoolean());
            Assert.Contains("--minimized", st.GetProperty("discrepancyMessage").GetString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    // =========================================================================
    // Test Helpers
    // =========================================================================

    private static async Task PumpUntilCompletedAsync(TestUiThreadDispatcher dispatcher, Task task, TimeSpan timeout)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted && sw.Elapsed < timeout)
        {
            dispatcher.DrainPosted();
            await Task.Delay(10);
        }
        dispatcher.DrainPosted();
        await task.WaitAsync(timeout);
    }

    private sealed class TestUiThreadDispatcher : IUiThreadDispatcher
    {
        private readonly AsyncLocal<bool> _onUi = new();
        private readonly ConcurrentQueue<Action> _posted = new();

        public bool CheckAccess() => _onUi.Value;

        public T RunOnUi<T>(Func<T> fn)
        {
            bool prev = _onUi.Value;
            _onUi.Value = true;
            try { return fn(); }
            finally { _onUi.Value = prev; }
        }

        public Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<T>(cancellationToken);
            }

            if (CheckAccess())
            {
                return Task.FromResult(action());
            }

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _posted.Enqueue(() =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellationToken);
                    return;
                }
                try
                {
                    tcs.TrySetResult(RunOnUi(action));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return tcs.Task;
        }

        public void Post(Action action) => _posted.Enqueue(() => RunOnUi(() => { action(); return true; }));

        public void DrainPosted()
        {
            while (_posted.TryDequeue(out Action? act))
            {
                act();
            }
        }
    }

    private sealed class DelayedDefenderProvider(Func<DefenderStatus> factory) : IDefenderStatusProvider
    {
        public DefenderStatus GetDefenderStatus() => factory();
    }

    private sealed class DispatcherCheckingAuthorizer(TestUiThreadDispatcher dispatcher, Func<bool> callback) : IPrivilegedMutationAuthorizer
    {
        public bool ConfirmPrivilegedMutation(string operationId, string displayName, string exactCommandOrScope, string consequences) =>
            dispatcher.InvokeAsync(callback).GetAwaiter().GetResult();
    }

    private sealed class NeverCalledElevatedClient : IElevatedDiagnosticsClient
    {
        public bool IsElevatedHelperConnected => false;
        public bool EnsureElevatedForDiagnostics(out string? failureReason) { failureReason = "Never called"; return false; }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error) { payload = null; error = "Never called"; return false; }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error) { payload = null; error = "Never called"; return false; }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error) { payload = null; error = "Never called"; return false; }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation) => throw new InvalidOperationException("Must not be called.");
    }

    private sealed class InterceptingSettingsStore(string path, Action<AppSettings> onSave) : IAppSettingsStore
    {
        private readonly JsonAppSettingsStore _inner = new(path);
        public string SettingsPath => _inner.SettingsPath;
        public bool RecoveredFromCorruption => _inner.RecoveredFromCorruption;
        public string? RecoveryWarning => _inner.RecoveryWarning;
        public AppSettings GetCurrent() => _inner.GetCurrent();
        public AppSettings Save(AppSettings settings)
        {
            onSave(settings);
            return _inner.Save(settings);
        }
    }

    private sealed class FailingSaveSettingsStore(AppSettings current, string errorMessage, Action? onSaveAttempt = null) : IAppSettingsStore
    {
        public string SettingsPath => "memory://settings.json";
        public bool RecoveredFromCorruption => false;
        public string? RecoveryWarning => null;
        public AppSettings GetCurrent() => current;
        public AppSettings Save(AppSettings settings)
        {
            onSaveAttempt?.Invoke();
            throw new IOException(errorMessage);
        }
    }

    private sealed class ScriptedRunKeyBackend : IStartupRunKeyBackend
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
        public Func<Exception>? ThrowOnSet { get; set; }
        public Func<Exception>? ThrowOnDelete { get; set; }

        public string? GetValue(string valueName) =>
            _values.TryGetValue(valueName, out string? v) ? v : null;

        public void SetValue(string valueName, string commandLine)
        {
            if (ThrowOnSet is not null) throw ThrowOnSet();
            _values[valueName] = commandLine;
        }

        public void DeleteValue(string valueName)
        {
            if (ThrowOnDelete is not null) throw ThrowOnDelete();
            _values.Remove(valueName);
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }
}
