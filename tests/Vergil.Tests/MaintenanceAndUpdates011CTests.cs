using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Vergil.Core.Contracts;
using Vergil.Core.Maintenance;
using Vergil.Core.Messaging;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Desktop.Services;
using Vergil.Infrastructure;
using Vergil.Infrastructure.Maintenance;
using Vergil.Infrastructure.Persistence;
using Vergil.Infrastructure.Security;
using Xunit;

namespace Vergil.Tests;

/// <summary>
/// Comprehensive Task 011C regression test suite covering:
/// - V-07: Recycle Bin operation scope, native interface hand-off, and truthful zero-deletion reporting
/// - V-10: WinGet timeout handling, inert-process & descendant tracking, PID reuse, SQLite v7 durable reconciliation
/// - V-17: WinGet OS-registered package identity, structured Microsoft publisher RDN verification, alias binding
/// - V-18: Conservative Defender state classification, product identity without substring matching, provider exceptions
/// - V-27: Conservative positive temporary-file cleanup eligibility, magic-byte inspection, root validation, partial failure
/// All tests operate strictly on isolated temporary fixtures, temporary SQLite databases, injected providers,
/// and inert processes — never modifying real user data, Recycle Bin, WinGet packages, or antivirus settings.
/// </summary>
public sealed class MaintenanceAndUpdates011CTests
{
    // =========================================================================
    // V-07 — Recycle Bin Operation Safety & Restored Live Whole-Bin Emptying (011C-R5)
    // =========================================================================

    [Fact]
    public async Task V07_RecycleBin_DirectEmptyingAvailable_NeverReportsPreviewEstimatesAsVerifiedDeletion_AndLogsUnavailableMetrics()
    {
        string dbPath = CreateTempDbPath("v07-direct-empty.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            long liveItems = 2;
            long liveBytes = 2048;
            uint? capturedFlags = null;
            string? capturedRoot = "UNSET";
            int emptyCalls = 0;

            var provider = new WindowsRecycleBinProvider(
                queryOverride: () => (0, liveItems, liveBytes),
                emptyOverride: (_, rootPath, flags) =>
                {
                    emptyCalls++;
                    capturedRoot = rootPath;
                    capturedFlags = flags;
                    liveItems = 0;
                    liveBytes = 0;
                    return WindowsRecycleBinProvider.HResultOk;
                });

            using var service = new MaintenanceService(
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                recycleBinProvider: provider);

            // Catalog confirms both Recycle Bin and Temporary Files direct execution are enabled.
            MaintenanceOperationDefinition rbDef = MaintenanceCatalog.Find(MaintenanceOperationIds.RecycleBinEmpty)!;
            Assert.False(rbDef.DirectExecutionWithheld);
            Assert.False(rbDef.DelegatesToNativeInterface);
            Assert.False(rbDef.RequiresElevation);
            Assert.True(rbDef.IsIrreversible);
            MaintenanceOperationDefinition tempDef = MaintenanceCatalog.Find(MaintenanceOperationIds.TempFilesCleanup)!;
            Assert.False(tempDef.DirectExecutionWithheld);

            MaintenancePreviewResponse preview = service.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
            Assert.True(preview.Ok);
            Assert.NotNull(preview.RecycleBinPreview);
            Assert.True(preview.RecycleBinPreview!.IsSnapshotEstimate);
            Assert.False(preview.RecycleBinPreview.DirectPurgeWithheld);
            Assert.Equal(2, preview.RecycleBinPreview.ItemCount);
            Assert.Equal(2048, preview.RecycleBinPreview.EstimatedRecoverableBytes);

            // Simulate new items arriving AFTER preview (live scope).
            liveItems = 7;
            liveBytes = 99_999;

            MaintenanceExecuteResponse exec = service.ExecuteOperation(
                new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: preview.RecycleBinPreview.PreviewId));
            Assert.True(exec.Started);
            await WaitForMaintenanceIdleAsync(service);

            // Direct native Shell operation ran with dwFlags == 0 (SHERB_NOCONFIRMATION strictly prohibited).
            Assert.Equal(1, emptyCalls);
            Assert.Null(capturedRoot);
            Assert.Equal(0u, capturedFlags);
            Assert.Equal(0u, (capturedFlags ?? 0u) & WindowsRecycleBinProvider.SherbNoConfirmationFlag);

            MaintenanceExecutionResult res = service.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty];
            Assert.Equal(MaintenanceOperationStatus.Completed, res.Status);
            Assert.False(res.UsedElevation);
            // Preview estimates (2 items / 2048 B) MUST NEVER be reported as verified deletion metrics!
            Assert.False(res.DeletionMetricsAvailable);
            Assert.Equal(0, res.DeletedFileCount);
            Assert.Equal(0, res.DeletedBytes);
            Assert.Contains("unavailable", res.Summary, StringComparison.OrdinalIgnoreCase);

            await store.FlushAsync();
            ActivityLogPageResult activity = store.QueryActivityEvents(new ActivityLogQuery(Category: "maintenance", PageSize: 10));
            Assert.Contains(activity.Items, e =>
                e.EventType == "maintenance:completed"
                && e.Details is not null
                && e.Details.Contains("DeletedFiles=unavailable", StringComparison.Ordinal)
                && e.Details.Contains("DeletedBytes=unavailable", StringComparison.Ordinal));
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public async Task V07_RecycleBin_EmptyPreviewFollowedByNewItems_ExecutesLiveScopeWithNativeConfirmation()
    {
        long liveItems = 0;
        long liveBytes = 0;
        int emptyCalls = 0;
        uint? capturedFlags = null;

        var provider = new WindowsRecycleBinProvider(
            queryOverride: () => (0, liveItems, liveBytes),
            emptyOverride: (_, _, flags) =>
            {
                emptyCalls++;
                capturedFlags = flags;
                // User confirms in native Windows Shell dialog for the newly arrived live items.
                liveItems = 0;
                liveBytes = 0;
                return WindowsRecycleBinProvider.HResultOk;
            });

        using var service = new MaintenanceService(new InertElevatedClient(), recycleBinProvider: provider);

        MaintenancePreviewResponse emptyPreview = service.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
        Assert.True(emptyPreview.Ok);
        Assert.Equal(0, emptyPreview.RecycleBinPreview!.ItemCount);

        // New items arrive AFTER the empty preview!
        liveItems = 3;
        liveBytes = 8192;

        MaintenanceExecuteResponse exec = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: emptyPreview.RecycleBinPreview.PreviewId));
        Assert.True(exec.Started);
        await WaitForMaintenanceIdleAsync(service);

        // Must NOT short-circuit to "0 deleted" based on the empty preview; must invoke native Shell with confirmation!
        Assert.Equal(1, emptyCalls);
        Assert.Equal(0u, capturedFlags);

        MaintenanceExecutionResult res = service.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty];
        Assert.Equal(MaintenanceOperationStatus.Completed, res.Status);
        Assert.False(res.DeletionMetricsAvailable);
        Assert.Equal(0, res.DeletedFileCount);
        Assert.Equal(0, res.DeletedBytes);
    }

    [Fact]
    public async Task V07_RecycleBin_ChangedContentsWithUnchangedAggregateCount_NoFalseSnapshotGuarantee()
    {
        var provider = new MutableFixtureRecycleBinProvider(itemCount: 3, bytes: 4096, itemFingerprint: "set-A");
        using var service = new MaintenanceService(new InertElevatedClient(), recycleBinProvider: provider);

        MaintenancePreviewResponse preview = service.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
        Assert.True(preview.Ok);
        Assert.Contains("NOT a fixed inventory", preview.RecycleBinPreview!.SnapshotDisclaimer ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Replace underlying items with completely different items having IDENTICAL aggregate count & size!
        provider.SetLiveContents(itemCount: 3, bytes: 4096, itemFingerprint: "set-B-different-files");

        MaintenanceExecuteResponse exec = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: preview.RecycleBinPreview.PreviewId));
        Assert.True(exec.Started);
        await WaitForMaintenanceIdleAsync(service);

        Assert.Equal(1, provider.EmptyCalls);
        Assert.Equal(0u, provider.LastShellFlags);

        MaintenanceExecutionResult res = service.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty];
        Assert.Equal(MaintenanceOperationStatus.Completed, res.Status);
        Assert.False(res.DeletionMetricsAvailable);
        Assert.Equal(0, res.DeletedFileCount);
        Assert.Equal(0, res.DeletedBytes);
        Assert.Contains(res.Details, d => d.Contains("NOT a fixed inventory", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(res.Details, d => d.Contains("native confirmation enabled", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(unchecked((int)0x800704C7))]
    [InlineData(unchecked((int)0x80270000))]
    public async Task V07_RecycleBin_NativeCancellation_NeverReportsCompleted_AndPreservesLiveItems(int cancelHResult)
    {
        long liveItems = 4;
        long liveBytes = 16_384;
        var provider = new WindowsRecycleBinProvider(
            queryOverride: () => (0, liveItems, liveBytes),
            emptyOverride: (_, _, flags) =>
            {
                Assert.Equal(0u, flags & WindowsRecycleBinProvider.SherbNoConfirmationFlag);
                return cancelHResult; // User clicked No / Cancel in native Windows Shell prompt.
            });

        using var service = new MaintenanceService(new InertElevatedClient(), recycleBinProvider: provider);
        MaintenancePreviewResponse preview = service.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
        Assert.True(preview.Ok);

        MaintenanceExecuteResponse exec = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: preview.RecycleBinPreview!.PreviewId));
        Assert.True(exec.Started);
        await WaitForMaintenanceIdleAsync(service);

        MaintenanceExecutionResult res = service.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty];
        Assert.Equal(MaintenanceOperationStatus.Cancelled, res.Status);
        Assert.NotEqual(MaintenanceOperationStatus.Completed, res.Status);
        Assert.Equal(cancelHResult, res.ExitCode);
        Assert.False(res.DeletionMetricsAvailable);
        Assert.Equal(4, liveItems);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(4L)]
    [InlineData(null)]
    public void V07_RecycleBin_SFalsePreservesObservedState(long? after)
    {
        var result = WindowsRecycleBinProvider.ClassifyShellOutcome(1, 0, after.HasValue, after, null, after.HasValue ? 0 : -1);
        Assert.Equal(RecycleBinEmptyDisposition.IndeterminateOrPartial, result.Disposition);
        Assert.Equal(after, result.PostItemCount);
        Assert.Contains(after.HasValue ? $"{after} remaining" : "unavailable", result.Message);
    }

    [Fact]
    public async Task V07_RecycleBin_IndeterminatePartialFailureAndAlreadyEmptyOutcomes_ClassifiedAccurately()
    {
        // 1. S_OK returned while live items STILL remain (e.g., Shell declined returning S_OK, partial empty, or concurrent recycle) -> Inconclusive!
        var partialProvider = new WindowsRecycleBinProvider(
            queryOverride: () => (0, 2, 1024),
            emptyOverride: (_, _, _) => WindowsRecycleBinProvider.HResultOk);
        using (var svc = new MaintenanceService(new InertElevatedClient(), recycleBinProvider: partialProvider))
        {
            MaintenancePreviewResponse prev = svc.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
            Assert.True(svc.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, true, prev.RecycleBinPreview!.PreviewId)).Started);
            await WaitForMaintenanceIdleAsync(svc);

            MaintenanceExecutionResult res = svc.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty];
            Assert.Equal(MaintenanceOperationStatus.Inconclusive, res.Status);
            Assert.NotEqual(MaintenanceOperationStatus.Completed, res.Status);
            Assert.False(res.DeletionMetricsAvailable);
        }

        // 2. S_OK returned, but post-operation SHQueryRecycleBinW fails -> Inconclusive!
        int querySeq = 0;
        var postQueryFailProvider = new WindowsRecycleBinProvider(
            queryOverride: () => ++querySeq == 1 ? (0, 2, 1024) : (unchecked((int)0x80070005), 0, 0),
            emptyOverride: (_, _, _) => WindowsRecycleBinProvider.HResultOk);
        using (var svc = new MaintenanceService(new InertElevatedClient(), recycleBinProvider: postQueryFailProvider))
        {
            MaintenancePreviewResponse prev = svc.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
            Assert.True(svc.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, true, prev.RecycleBinPreview!.PreviewId)).Started);
            await WaitForMaintenanceIdleAsync(svc);

            MaintenanceExecutionResult res = svc.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty];
            Assert.Equal(MaintenanceOperationStatus.Inconclusive, res.Status);
            Assert.False(res.DeletionMetricsAvailable);
        }

        // 3. E_ACCESSDENIED failure HRESULT -> Failed!
        var failProvider = new WindowsRecycleBinProvider(
            queryOverride: () => (0, 2, 1024),
            emptyOverride: (_, _, _) => unchecked((int)0x80070005));
        using (var svc = new MaintenanceService(new InertElevatedClient(), recycleBinProvider: failProvider))
        {
            MaintenancePreviewResponse prev = svc.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
            Assert.True(svc.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, true, prev.RecycleBinPreview!.PreviewId)).Started);
            await WaitForMaintenanceIdleAsync(svc);

            MaintenanceExecutionResult res = svc.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty];
            Assert.Equal(MaintenanceOperationStatus.Failed, res.Status);
            Assert.Equal(1, res.FailedCount);
            Assert.Equal(unchecked((int)0x80070005), res.ExitCode);
        }

        // 4. E_UNEXPECTED with live post-operation 0 items -> Inconclusive (NEVER AlreadyEmpty/Skipped or Completed)!
        int seq4 = 0;
        var unexpectedThenEmptyProvider = new WindowsRecycleBinProvider(
            queryOverride: () => ++seq4 == 1 ? (0, 3, 2048) : (0, 0, 0),
            emptyOverride: (_, _, _) => WindowsRecycleBinProvider.HResultUnexpected);
        using (var svc = new MaintenanceService(new InertElevatedClient(), recycleBinProvider: unexpectedThenEmptyProvider))
        {
            MaintenancePreviewResponse prev = svc.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
            Assert.True(svc.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, true, prev.RecycleBinPreview!.PreviewId)).Started);
            await WaitForMaintenanceIdleAsync(svc);

            MaintenanceExecutionResult res = svc.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty];
            Assert.Equal(MaintenanceOperationStatus.Inconclusive, res.Status);
            Assert.NotEqual(MaintenanceOperationStatus.Skipped, res.Status);
            Assert.NotEqual(MaintenanceOperationStatus.Completed, res.Status);
            Assert.Equal(WindowsRecycleBinProvider.HResultUnexpected, res.ExitCode);
            Assert.False(res.DeletionMetricsAvailable);
            Assert.Equal(0, res.DeletedFileCount);
            Assert.Equal(0, res.DeletedBytes);
        }

        // 5. Preview query error HRESULT -> preview unavailable, execution blocked.
        var hrErrorProvider = new WindowsRecycleBinProvider(
            queryOverride: () => (unchecked((int)0x80070005), 0, 0));
        using (var errService = new MaintenanceService(new InertElevatedClient(), recycleBinProvider: hrErrorProvider))
        {
            MaintenancePreviewResponse errPreview = errService.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
            Assert.False(errPreview.Ok);
            Assert.False(errPreview.RecycleBinPreview!.IsAvailable);
            Assert.False(errService.ExecuteOperation(
                new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: errPreview.RecycleBinPreview.PreviewId)).Started);
        }

        // 6. Provider throws on QueryPreview -> preview fails gracefully.
        var throwingProvider = new MutableFixtureRecycleBinProvider(1, 100) { ThrowOnQuery = true };
        using (var throwService = new MaintenanceService(new InertElevatedClient(), recycleBinProvider: throwingProvider))
        {
            Assert.False(throwService.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty).Ok);
        }
    }

    [Fact]
    public async Task Task011F_RecycleBin_EUnexpectedWithVerifiedEmptyPostObservation_IsInconclusiveAndNeverAlreadyEmpty()
    {
        string dbPath = CreateTempDbPath("011f-eunexpected-empty.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            int querySeq = 0;
            var provider = new WindowsRecycleBinProvider(
                queryOverride: () => ++querySeq == 1 ? (0, 4, 4096) : (0, 0, 0),
                emptyOverride: (_, _, flags) =>
                {
                    Assert.Equal(0u, flags & WindowsRecycleBinProvider.SherbNoConfirmationFlag);
                    return WindowsRecycleBinProvider.HResultUnexpected;
                });

            // Direct provider classification check
            RecycleBinEmptyResult direct = WindowsRecycleBinProvider.ClassifyShellOutcome(
                emptyHr: WindowsRecycleBinProvider.HResultUnexpected,
                flagsUsed: WindowsRecycleBinProvider.RequiredNativeConfirmationFlags,
                postQuerySucceeded: true,
                postItemCount: 0,
                postSizeBytes: 0,
                postQueryHr: WindowsRecycleBinProvider.HResultOk);

            Assert.Equal(RecycleBinEmptyDisposition.IndeterminateOrPartial, direct.Disposition);
            Assert.NotEqual(RecycleBinEmptyDisposition.AlreadyEmpty, direct.Disposition);
            Assert.NotEqual(RecycleBinEmptyDisposition.Completed, direct.Disposition);
            Assert.NotEqual(RecycleBinEmptyDisposition.Cancelled, direct.Disposition);
            Assert.Equal(WindowsRecycleBinProvider.HResultUnexpected, direct.HResult);
            Assert.True(direct.PostQuerySucceeded);
            Assert.Equal(0, direct.PostItemCount);
            Assert.Equal(0, direct.PostSizeBytes);
            Assert.Equal(WindowsRecycleBinProvider.HResultOk, direct.PostQueryHResult);
            Assert.Contains("0x8000FFFF", direct.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("does not prove", direct.Message, StringComparison.OrdinalIgnoreCase);

            // End-to-end MaintenanceService & activity log check
            using var svc = new MaintenanceService(
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                recycleBinProvider: provider);

            MaintenancePreviewResponse prev = svc.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
            Assert.True(prev.Ok);
            Assert.True(svc.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: prev.RecycleBinPreview!.PreviewId)).Started);
            await WaitForMaintenanceIdleAsync(svc);

            MaintenanceExecutionResult res = svc.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty];
            Assert.Equal(MaintenanceOperationStatus.Inconclusive, res.Status);
            Assert.Equal(WindowsRecycleBinProvider.HResultUnexpected, res.ExitCode);
            Assert.False(res.DeletionMetricsAvailable);
            Assert.Equal(0, res.DeletedFileCount);
            Assert.Equal(0, res.DeletedBytes);
            Assert.Equal(0, res.FailedCount);
            Assert.Contains("0x8000FFFF", res.Summary, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(res.Details, d => d.Contains("Live post-operation observation: 0 item(s) remaining", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(res.Details, d => d.Contains("0x8000FFFF", StringComparison.OrdinalIgnoreCase));

            await store.FlushAsync();
            ActivityLogPageResult activity = store.QueryActivityEvents(new ActivityLogQuery(Category: "maintenance", PageSize: 10));
            Assert.Contains(activity.Items, e =>
                e.EventType == "maintenance:finished"
                && e.Result == ActivityResult.Warning
                && e.Details is not null
                && e.Details.Contains("DeletedFiles=unavailable", StringComparison.Ordinal)
                && e.Details.Contains("DeletedBytes=unavailable", StringComparison.Ordinal));
            Assert.DoesNotContain(activity.Items, e => e.EventType is "maintenance:completed" or "maintenance:skipped");
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public async Task Task011F_RecycleBin_EUnexpectedWithNonEmptyPostObservation_IsFailedAndPreservesEvidence()
    {
        int querySeq = 0;
        var provider = new WindowsRecycleBinProvider(
            queryOverride: () => ++querySeq == 1 ? (0, 5, 8192) : (0, 5, 8192),
            emptyOverride: (_, _, _) => WindowsRecycleBinProvider.HResultUnexpected);

        RecycleBinEmptyResult direct = WindowsRecycleBinProvider.ClassifyShellOutcome(
            emptyHr: WindowsRecycleBinProvider.HResultUnexpected,
            flagsUsed: WindowsRecycleBinProvider.RequiredNativeConfirmationFlags,
            postQuerySucceeded: true,
            postItemCount: 5,
            postSizeBytes: 8192,
            postQueryHr: WindowsRecycleBinProvider.HResultOk);

        Assert.Equal(RecycleBinEmptyDisposition.Failed, direct.Disposition);
        Assert.Equal(WindowsRecycleBinProvider.HResultUnexpected, direct.HResult);
        Assert.True(direct.PostQuerySucceeded);
        Assert.Equal(5, direct.PostItemCount);
        Assert.Equal(8192, direct.PostSizeBytes);
        Assert.Contains("0x8000FFFF", direct.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("5", direct.Message, StringComparison.Ordinal);

        using var svc = new MaintenanceService(new InertElevatedClient(), recycleBinProvider: provider);
        MaintenancePreviewResponse prev = svc.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
        Assert.True(prev.Ok);
        Assert.True(svc.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: prev.RecycleBinPreview!.PreviewId)).Started);
        await WaitForMaintenanceIdleAsync(svc);

        MaintenanceExecutionResult res = svc.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty];
        Assert.Equal(MaintenanceOperationStatus.Failed, res.Status);
        Assert.Equal(1, res.FailedCount);
        Assert.Equal(WindowsRecycleBinProvider.HResultUnexpected, res.ExitCode);
        Assert.False(res.DeletionMetricsAvailable);
        Assert.Equal(0, res.DeletedFileCount);
        Assert.Equal(0, res.DeletedBytes);
        Assert.Contains("0x8000FFFF", res.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(res.Details, d => d.Contains("Live post-operation observation: 5 item(s) remaining", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Task011F_RecycleBin_EUnexpectedWithUnavailablePostObservation_IsFailedAndPreservesBothHResults()
    {
        const int postQueryAccessDenied = unchecked((int)0x80070005);
        int querySeq = 0;
        var provider = new WindowsRecycleBinProvider(
            queryOverride: () => ++querySeq == 1 ? (0, 2, 1024) : (postQueryAccessDenied, 0, 0),
            emptyOverride: (_, _, _) => WindowsRecycleBinProvider.HResultUnexpected);

        RecycleBinEmptyResult direct = WindowsRecycleBinProvider.ClassifyShellOutcome(
            emptyHr: WindowsRecycleBinProvider.HResultUnexpected,
            flagsUsed: WindowsRecycleBinProvider.RequiredNativeConfirmationFlags,
            postQuerySucceeded: false,
            postItemCount: null,
            postSizeBytes: null,
            postQueryHr: postQueryAccessDenied);

        Assert.Equal(RecycleBinEmptyDisposition.Failed, direct.Disposition);
        Assert.Equal(WindowsRecycleBinProvider.HResultUnexpected, direct.HResult);
        Assert.False(direct.PostQuerySucceeded);
        Assert.Null(direct.PostItemCount);
        Assert.Null(direct.PostSizeBytes);
        Assert.Equal(postQueryAccessDenied, direct.PostQueryHResult);
        Assert.Contains("0x8000FFFF", direct.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("0x80070005", direct.Message, StringComparison.OrdinalIgnoreCase);

        using var svc = new MaintenanceService(new InertElevatedClient(), recycleBinProvider: provider);
        MaintenancePreviewResponse prev = svc.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
        Assert.True(prev.Ok);
        Assert.True(svc.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: prev.RecycleBinPreview!.PreviewId)).Started);
        await WaitForMaintenanceIdleAsync(svc);

        MaintenanceExecutionResult res = svc.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty];
        Assert.Equal(MaintenanceOperationStatus.Failed, res.Status);
        Assert.Equal(1, res.FailedCount);
        Assert.Equal(WindowsRecycleBinProvider.HResultUnexpected, res.ExitCode);
        Assert.False(res.DeletionMetricsAvailable);
        Assert.Equal(0, res.DeletedFileCount);
        Assert.Equal(0, res.DeletedBytes);
        Assert.Contains("0x8000FFFF", res.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("0x80070005", res.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(res.Details, d => d.Contains("0x80070005", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Task011F_RecycleBin_UnsupportedAlreadyEmptyDisposition_IsClassifiedConservativelyWithoutVerifiedMetrics()
    {
        // 1. AlreadyEmpty + S_OK + 0-item post-operation observation only establishes Shell S_OK and final state,
        // NOT an already-empty initial state -> MUST classify conservatively as Inconclusive with unavailable deletion metrics (NEVER Skipped or Completed).
        var alreadyEmptyWithOkProvider = new FixedDispositionRecycleBinProvider(
            previewItems: 0,
            previewBytes: 0,
            emptyResult: new RecycleBinEmptyResult(
                Disposition: RecycleBinEmptyDisposition.AlreadyEmpty,
                HResult: WindowsRecycleBinProvider.HResultOk,
                NativeConfirmationRequired: true,
                ShellFlagsUsed: WindowsRecycleBinProvider.RequiredNativeConfirmationFlags,
                PostQuerySucceeded: true,
                PostItemCount: 0,
                PostSizeBytes: 0,
                PostQueryHResult: WindowsRecycleBinProvider.HResultOk,
                Message: "Unsupported already-empty claim with S_OK."));

        using (var svc = new MaintenanceService(new InertElevatedClient(), recycleBinProvider: alreadyEmptyWithOkProvider))
        {
            MaintenancePreviewResponse prev = svc.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
            Assert.True(prev.Ok);
            Assert.True(svc.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: prev.RecycleBinPreview!.PreviewId)).Started);
            await WaitForMaintenanceIdleAsync(svc);

            MaintenanceExecutionResult res = svc.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty];
            Assert.Equal(MaintenanceOperationStatus.Inconclusive, res.Status);
            Assert.NotEqual(MaintenanceOperationStatus.Skipped, res.Status);
            Assert.NotEqual(MaintenanceOperationStatus.Completed, res.Status);
            Assert.Equal(WindowsRecycleBinProvider.HResultOk, res.ExitCode);
            Assert.False(res.DeletionMetricsAvailable);
            Assert.Equal(0, res.DeletedFileCount);
            Assert.Equal(0, res.DeletedBytes);
            Assert.Equal(0, res.FailedCount);
            Assert.Contains("does not establish", res.Summary, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("0x00000000", res.Summary, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(res.Details, d => d.Contains("does not establish", StringComparison.OrdinalIgnoreCase) || d.Contains("not supported by independent initial-state evidence", StringComparison.OrdinalIgnoreCase));
        }

        // 2. AlreadyEmpty + E_UNEXPECTED + 0-item post-operation observation -> Inconclusive with unavailable deletion metrics.
        var alreadyEmptyWithUnexpectedProvider = new FixedDispositionRecycleBinProvider(
            previewItems: 2,
            previewBytes: 1024,
            emptyResult: new RecycleBinEmptyResult(
                Disposition: RecycleBinEmptyDisposition.AlreadyEmpty,
                HResult: WindowsRecycleBinProvider.HResultUnexpected,
                NativeConfirmationRequired: true,
                ShellFlagsUsed: WindowsRecycleBinProvider.RequiredNativeConfirmationFlags,
                PostQuerySucceeded: true,
                PostItemCount: 0,
                PostSizeBytes: 0,
                PostQueryHResult: WindowsRecycleBinProvider.HResultOk,
                Message: "Unsupported already-empty claim from E_UNEXPECTED."));

        using (var svc = new MaintenanceService(new InertElevatedClient(), recycleBinProvider: alreadyEmptyWithUnexpectedProvider))
        {
            MaintenancePreviewResponse prev = svc.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
            Assert.True(prev.Ok);
            Assert.True(svc.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: prev.RecycleBinPreview!.PreviewId)).Started);
            await WaitForMaintenanceIdleAsync(svc);

            MaintenanceExecutionResult res = svc.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty];
            Assert.Equal(MaintenanceOperationStatus.Inconclusive, res.Status);
            Assert.NotEqual(MaintenanceOperationStatus.Skipped, res.Status);
            Assert.False(res.DeletionMetricsAvailable);
            Assert.Equal(WindowsRecycleBinProvider.HResultUnexpected, res.ExitCode);
            Assert.Contains("0x8000FFFF", res.Summary, StringComparison.OrdinalIgnoreCase);
        }

        // 3. AlreadyEmpty contradicted by nonempty post-operation observation -> Failed with unavailable deletion metrics.
        var alreadyEmptyWithRemainingItemsProvider = new FixedDispositionRecycleBinProvider(
            previewItems: 2,
            previewBytes: 1024,
            emptyResult: new RecycleBinEmptyResult(
                Disposition: RecycleBinEmptyDisposition.AlreadyEmpty,
                HResult: WindowsRecycleBinProvider.HResultOk,
                NativeConfirmationRequired: true,
                ShellFlagsUsed: WindowsRecycleBinProvider.RequiredNativeConfirmationFlags,
                PostQuerySucceeded: true,
                PostItemCount: 3,
                PostSizeBytes: 2048,
                PostQueryHResult: WindowsRecycleBinProvider.HResultOk,
                Message: "Contradicted already-empty claim."));

        using (var svc = new MaintenanceService(new InertElevatedClient(), recycleBinProvider: alreadyEmptyWithRemainingItemsProvider))
        {
            MaintenancePreviewResponse prev = svc.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
            Assert.True(prev.Ok);
            Assert.True(svc.ExecuteOperation(new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: prev.RecycleBinPreview!.PreviewId)).Started);
            await WaitForMaintenanceIdleAsync(svc);

            MaintenanceExecutionResult res = svc.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty];
            Assert.Equal(MaintenanceOperationStatus.Failed, res.Status);
            Assert.Equal(1, res.FailedCount);
            Assert.False(res.DeletionMetricsAvailable);
            Assert.Equal(0, res.DeletedFileCount);
            Assert.Equal(0, res.DeletedBytes);
        }
    }

    [Fact]
    public void V07_RecycleBin_ConfirmationCannotBeSuppressed_AndNativeOpenAlternativeRemainsFunctional()
    {
        // Structural check: EmptyRecycleBin accepts zero parameters so callers cannot pass SHERB_NOCONFIRMATION.
        MethodInfo emptyMethod = typeof(WindowsRecycleBinProvider).GetMethod(nameof(WindowsRecycleBinProvider.EmptyRecycleBin))!;
        Assert.Empty(emptyMethod.GetParameters());
        Assert.Equal(0u, WindowsRecycleBinProvider.RequiredNativeConfirmationFlags & WindowsRecycleBinProvider.SherbNoConfirmationFlag);

        // Optional OpenNativeRecycleBin() alternative remains functional on WindowsRecycleBinProvider.
        string? providerExplorer = null;
        IReadOnlyList<string>? providerArgs = null;
        var rbProvider = new WindowsRecycleBinProvider(
            launchNativeExplorerOverride: (exe, args) =>
            {
                providerExplorer = exe;
                providerArgs = args;
                return true;
            });
        RecycleBinNativeOpenResult openRes = rbProvider.OpenNativeRecycleBin();
        Assert.True(openRes.Opened);
        Assert.EndsWith(@"\explorer.exe", providerExplorer!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["shell:RecycleBinFolder"], providerArgs);

        // Host bridge allows fixed native tool 'recycleBin' and rejects arbitrary or unallowlisted actions.
        string? launchedExe = null;
        IReadOnlyList<string>? launchedArgs = null;
        var nativeLauncher = new WindowsNativeToolLauncher(
            launchProcessOverride: (exe, args) =>
            {
                launchedExe = exe;
                launchedArgs = args;
                return true;
            });

        var host = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            nativeToolLauncher: nativeLauncher);

        foreach (string badAction in new[] { "maintenance:emptyRecycleBin", "cleanup:recycleBinDirectPurge", "shell:emptyRecycleBin" })
        {
            using var doc = JsonDocument.Parse(host.HandleWebMessage(
                WebViewHostSecurity.EntryPointUrl,
                $"{{\"action\":\"{badAction}\",\"confirmed\":true}}"));
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        }

        using (var openDoc = JsonDocument.Parse(host.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"system:openNativeTool\",\"toolTarget\":\"recycleBin\"}")))
        {
            Assert.True(openDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(openDoc.RootElement.GetProperty("payload").GetProperty("opened").GetBoolean());
            Assert.Contains("did not delete", openDoc.RootElement.GetProperty("payload").GetProperty("message").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        Assert.NotNull(launchedExe);
        Assert.EndsWith(@"\explorer.exe", launchedExe!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["shell:RecycleBinFolder"], launchedArgs);

        using (var badTool = JsonDocument.Parse(host.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"system:openNativeTool\",\"toolTarget\":\"cmd.exe /c rd /s /q\"}")))
        {
            Assert.False(badTool.RootElement.GetProperty("ok").GetBoolean());
        }
    }

    // =========================================================================
    // V-10 — WinGet Timeout & Durable Update Reconciliation
    // =========================================================================

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedTracking_IsDurableBeforeRunnerReturns(bool incomplete)
    {
        string dbPath = CreateTempDbPath("incremental.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            var child = new TrackedUpdateProcessIdentity(41002, 133000000000001000L, "fixture.exe");
            DurableSoftwareUpdateOperationRecord? duringRun = null;
            bool recoveryEligible = true;
            var runner = new ConfigurableWinGetRunner
            {
                NextUpgradeOutcome = _ => new(true, 0, "Successfully installed", "", ProcessId: 41001,
                    ProcessCreationTime100ns: 133000000000000000L, ActiveDescendants: [child]),
                DuringTracking = observe =>
                {
                    observe([child], incomplete);
                    using var reopened = new SqlitePersistenceStore(dbPath);
                    duringRun = reopened.QueryUnresolvedSoftwareUpdateOperations().Single();
                    // Simulate reopening the interrupted row independently of the active desktop.
                    using var recovered = new SecurityUpdateService(new ActiveDefenderStub(), new InertElevatedClient(),
                        persistenceStore: reopened, commandRunner: new ConfigurableWinGetRunner(),
                        processInspector: new StubProcessInspector());
                    recoveryEligible = recovered.GetUnresolvedSoftwareUpdateOperations().Single().RecoveryEligible;
                }
            };
            using var service = new SecurityUpdateService(new ActiveDefenderStub(), new InertElevatedClient(),
                persistenceStore: store, commandRunner: runner);
            Assert.True(service.DiscoverWinGetUpdates().Succeeded);
            Assert.True(service.StartWinGetUpdates([new("Contoso.AppA", "winget", "2.0.0"), new("Contoso.AppB", "winget", "3.0.0")], true).Started);
            await WaitForSecurityIdleAsync(service);
            Assert.NotNull(duringRun);
            Assert.Equal(SoftwareUpdateReconciliationState.Running, duringRun.ReconciliationState);
            Assert.Equal(child, Assert.Single(duringRun.DescendantProcesses));
            Assert.Equal(incomplete, duringRun.ProcessTreeObservationIncomplete);
            Assert.False(recoveryEligible);
            Assert.Equal(1, runner.UpgradeInvocationCount);
        }
        finally { CleanupDbPath(dbPath); }
    }

    [Fact]
    public async Task V10_WinGet_ConfirmedLaunchFailure_AndSuccessfulExecution_WithFreshVersionObservation()
    {
        string dbPath = CreateTempDbPath("v10-launch-and-ok.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            var runner = new ConfigurableWinGetRunner();
            var versionProvider = new StubPackageVersionProvider();
            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: runner,
                packageVersionProvider: versionProvider);

            Assert.True(service.DiscoverWinGetUpdates().Succeeded);

            // 1. Confirmed launch failure (Started = false, no process created)
            runner.NextUpgradeOutcome = _ => new CommandExecutionOutput(false, -1, string.Empty, string.Empty, "CreateProcess failed (file missing).");
            Assert.True(service.StartWinGetUpdates([new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0")], confirmed: true).Started);
            await WaitForSecurityIdleAsync(service);

            var launchFail = service.GetStateSnapshot().RecentResults[0];
            Assert.Equal(SecurityOperationStatus.Failed, launchFail.Status);
            Assert.Equal(SoftwareUpdateReconciliationState.ConfirmedLaunchFailure, launchFail.ReconciliationState);
            Assert.Null(launchFail.InstalledVersionAfter);
            Assert.Empty(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Empty(store.QueryUnresolvedSoftwareUpdateOperations());

            // 2. Successful terminal execution with fresh version observation matching TargetVersion
            runner.NextUpgradeOutcome = _ => new CommandExecutionOutput(true, 0, "Successfully installed", string.Empty, ProcessId: 12345, ProcessCreationTime100ns: 133000000000000000L);
            versionProvider.NextObservation = (_, _, _) => new InstalledPackageVersionObservation(true, true, "2.0.0");

            Assert.True(service.StartWinGetUpdates([new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0")], confirmed: true).Started);
            await WaitForSecurityIdleAsync(service);

            var okRes = service.GetStateSnapshot().RecentResults[0];
            Assert.Equal(SecurityOperationStatus.Completed, okRes.Status);
            Assert.Equal(SoftwareUpdateReconciliationState.Completed, okRes.ReconciliationState);
            Assert.Equal("2.0.0", okRes.InstalledVersionAfter);

            runner.NextUpgradeOutcome = _ => new CommandExecutionOutput(true, unchecked((int)0x8A15010A),
                "Restart required", "", ProcessId: 12345, ProcessCreationTime100ns: 133000000000000000L);
            Assert.True(service.StartWinGetUpdates([new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0")], confirmed: true).Started);
            await WaitForSecurityIdleAsync(service);
            var blocked = store.QueryRecentSoftwareUpdateOperations().First();
            Assert.True(blocked.RestartRequired);
            Assert.Equal(SoftwareUpdateReconciliationState.Failed, blocked.ReconciliationState);
            Assert.Contains("0 succeeded", service.GetStateSnapshot().Progress.StatusMessage);
            Assert.Contains("1 failed", service.GetStateSnapshot().Progress.StatusMessage);
            Assert.Empty(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Empty(store.QueryUnresolvedSoftwareUpdateOperations());
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public async Task V10_WinGet_InertProcessTimeout_DoesNotTerminateProcess_StopsBatch_AndBlocksSubsequentUpdates()
    {
        string dbPath = CreateTempDbPath("v10-inert-timeout.db");
        int? spawnedPid = null;
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");
            Assert.True(File.Exists(pingExe));

            var realInspector = new WindowsUpdateProcessInspector();
            var realRunner = new WindowsSecurityCommandRunner(
                identityResolver: new FixedIdentityResolver(pingExe),
                processInspector: realInspector,
                allowInertTestExecutable: true);

            // Wrapper runner: returns discovery table for discovery, and runs REAL inert ping.exe -n 15 127.0.0.1 for upgrade!
            var hybridRunner = new InertProcessWinGetRunner(realRunner, pingExe, ["-n", "15", "127.0.0.1"]);

            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: hybridRunner,
                processInspector: realInspector,
                winGetOperationTimeout: TimeSpan.FromMilliseconds(350));

            Assert.True(service.DiscoverWinGetUpdates().Succeeded);

            // Start 2-package batch -> 1st package spawns inert ping.exe and times out at 350ms!
            SecurityActionStartResponse started = service.StartWinGetUpdates(
            [
                new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0"),
                new WinGetSelectedPackageRequest("Contoso.AppB", "winget", "3.0.0")
            ], confirmed: true);
            Assert.True(started.Started);

            await WaitForSecurityIdleAsync(service);

            // 1. Batch MUST have stopped immediately after package 1 timed out — package 2 NEVER started!
            Assert.Equal(1, hybridRunner.UpgradeInvocationCount);

            // 2. Unresolved durable record persisted with real PID + 100ns creation time!
            var unresolved = Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Equal("Contoso.AppA", unresolved.PackageId);
            Assert.Equal(SoftwareUpdateReconciliationState.TimedOutPendingReconciliation, unresolved.ReconciliationState);
            Assert.NotNull(unresolved.ProcessId);
            Assert.NotNull(unresolved.ProcessCreationTime100ns);
            spawnedPid = unresolved.ProcessId;

            // 3. Real inert process MUST STILL BE RUNNING (VERGIL never forcibly terminates processes!).
            using Process liveProc = Process.GetProcessById(spawnedPid.Value);
            Assert.False(liveProc.HasExited, "Timed-out inert process must NOT be forcibly terminated by VERGIL!");

            // 4. Subsequent incompatible update request MUST be blocked while unresolved!
            SecurityActionStartResponse blocked = service.StartWinGetUpdates(
                [new WinGetSelectedPackageRequest("Contoso.AppB", "winget", "3.0.0")], confirmed: true);
            Assert.False(blocked.Started);
            Assert.Contains("unresolved", blocked.Message, StringComparison.OrdinalIgnoreCase);

            // 5. Explicit read-only reconciliation while inert process is STILL running MUST preserve protection!
            SoftwareUpdateReconcileResponse reconWhileRunning = service.ReconcileSoftwareUpdates();
            Assert.True(reconWhileRunning.Attempted);
            Assert.Equal(1, reconWhileRunning.RemainingUnresolvedCount);
            Assert.Equal(0, reconWhileRunning.ResolvedCount);
            Assert.False(liveProc.HasExited);
        }
        finally
        {
            // Test harness cleanup ONLY (never inside production code).
            if (spawnedPid.HasValue)
            {
                try
                {
                    using var p = Process.GetProcessById(spawnedPid.Value);
                    if (!p.HasExited) p.Kill();
                }
                catch { }
            }
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public async Task V10_WinGet_LostAcknowledgement_DisappearanceWithoutEvidence_AndNoAutoRetry()
    {
        string dbPath = CreateTempDbPath("v10-lost-ack.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            var runner = new ConfigurableWinGetRunner
            {
                NextUpgradeOutcome = _ => new CommandExecutionOutput(
                    Started: true,
                    ExitCode: -1,
                    StdOut: string.Empty,
                    StdErr: string.Empty,
                    LaunchError: "Lost pipe/process acknowledgement.",
                    CommunicationFailed: true,
                    ProcessId: 44444,
                    ProcessCreationTime100ns: 133111111111111111L)
            };
            var inspector = new StubProcessInspector
            {
                NextResult = new UpdateProcessInspectionResult(UpdateProcessInspectionStatus.ProcessNotFound, 44444, Detail: "PID 44444 disappeared.")
            };
            var versionProvider = new StubPackageVersionProvider
            {
                NextObservation = (_, _, _) => new InstalledPackageVersionObservation(false, false, null, "WinGet list unavailable.")
            };

            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: runner,
                processInspector: inspector,
                packageVersionProvider: versionProvider);

            Assert.True(service.DiscoverWinGetUpdates().Succeeded);
            Assert.True(service.StartWinGetUpdates(
            [
                new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0"),
                new WinGetSelectedPackageRequest("Contoso.AppB", "winget", "3.0.0")
            ], confirmed: true).Started);
            await WaitForSecurityIdleAsync(service);

            // Exactly 1 invocation (no auto-retry and package 2 never started!)
            Assert.Equal(1, runner.UpgradeInvocationCount);
            var unresolved = Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Equal(SoftwareUpdateReconciliationState.CommunicationOrObservationFailed, unresolved.ReconciliationState);
            Assert.Equal(SecurityOperationStatus.PendingReconciliation, service.GetStateSnapshot().RecentResults[0].Status);

            // Reconciliation sees process disappeared, but version probe fails -> MUST NOT infer completion from PID disappearance!
            SoftwareUpdateReconcileResponse recon = service.ReconcileSoftwareUpdates();
            Assert.Equal(1, recon.RemainingUnresolvedCount);
            Assert.Equal(0, recon.ResolvedCount);
            Assert.Equal(1, runner.UpgradeInvocationCount); // Still zero auto-retries!
            Assert.Single(store.QueryUnresolvedSoftwareUpdateOperations());
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    private static async Task AssertNativePidReuseDetectionAsync(WindowsUpdateProcessInspector inspector)
    {
        // Parallel tests start and stop children of the test host during native snapshots.
        // Disable AutoRun and use only built-ins to signal readiness and wait for EOF.
        const string image = "cmd.exe";
        const string arguments = "/d /q /e:on /c \"echo ready&set /p fixture=\"";
        using var root = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, image), arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException("Failed to start cmd.exe for native PID reuse checks.");

        try
        {
            using (root.StandardInput)
            {
                int pid = root.Id;
                // Process.Start can return before Windows has created the console host.
                string? ready = await root.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("ready", ready);
                Assert.True(WindowsUpdateProcessInspector.TryReadProcessCreationTimeByPid(pid, out long creation100ns, out _),
                    $"Could not read the native creation time of {image} PID {pid}.");

                // Change only the creation time so an image mismatch cannot satisfy this check.
                UpdateProcessInspectionResult reusedByCtime = inspector.InspectProcessTree(
                    pid, expectedCreationTime100ns: creation100ns - 50_000_000L, expectedExecutableName: image);
                Assert.Equal(UpdateProcessInspectionStatus.PidReusedByDifferentProcess, reusedByCtime.RootStatus);
                Assert.False(reusedByCtime.HasAnyActiveOrUnverifiableProcess,
                    $"Unexpected process activity or uncertainty for {image} PID {pid} (creation {creation100ns}). " +
                    $"Root={reusedByCtime.RootStatus}, active descendants={reusedByCtime.ActiveDescendants?.Count}, " +
                    $"unverifiable={reusedByCtime.HasUnverifiableDescendant}, incomplete={reusedByCtime.ProcessTreeObservationIncomplete}. " +
                    reusedByCtime.Detail);

                // Keep the native creation time and change only the expected image.
                UpdateProcessInspectionResult reusedByImage = inspector.InspectProcessTree(
                    pid, expectedCreationTime100ns: creation100ns, expectedExecutableName: "winget.exe");
                Assert.Equal(UpdateProcessInspectionStatus.PidReusedByDifferentProcess, reusedByImage.RootStatus);
                Assert.Equal(image, Path.GetFileName(reusedByImage.ObservedImagePath), ignoreCase: true);
                Assert.False(root.HasExited, $"{image} PID {pid} exited during native PID reuse checks.");
            }
        }
        finally
        {
            if (!root.WaitForExit(3000))
            {
                root.Kill();
                Assert.True(root.WaitForExit(3000), $"Failed to stop {image} PID {root.Id} after closing stdin.");
            }
        }
    }

    [Fact]
    public async Task V10_WinGet_InstallerDescendantOutlivesLauncher_AndPidReuseDetection()
    {
        // Part A: Verify PID reuse against a live, isolated Windows process.
        var realInspector = new WindowsUpdateProcessInspector();
        await AssertNativePidReuseDetectionAsync(realInspector);

        // Part B: Real inert parent spawns an inert child (ping.exe) and exits while child remains alive!
        string dbPath = CreateTempDbPath("v10-descendant.db");
        int? childPidToCleanup = null;
        try
        {
            using var store = new SqlitePersistenceStore(dbPath);
            string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");
            using var inertChild = Process.Start(new ProcessStartInfo
            {
                FileName = pingExe,
                Arguments = "-n 20 127.0.0.1",
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            childPidToCleanup = inertChild.Id;
            Assert.True(WindowsUpdateProcessInspector.TryReadProcessCreationTime(inertChild.Handle, out long childCreation100ns, out _));

            var childIdentity = new TrackedUpdateProcessIdentity(inertChild.Id, childCreation100ns, "ping.exe", pingExe);

            var runner = new ConfigurableWinGetRunner
            {
                // Launcher itself exited with code 0, BUT reported an active installer descendant!
                NextUpgradeOutcome = _ => new CommandExecutionOutput(
                    Started: true,
                    ExitCode: 0,
                    StdOut: "Successfully installed",
                    StdErr: string.Empty,
                    ProcessId: 999_999,
                    ProcessCreationTime100ns: childCreation100ns - 10_000L,
                    ActiveDescendants: [childIdentity])
            };
            var versionProvider = new StubPackageVersionProvider
            {
                NextObservation = (_, _, _) => new InstalledPackageVersionObservation(true, true, "2.0.0")
            };

            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(),
                new InertElevatedClient(),
                persistenceStore: store,
                activitySink: store,
                commandRunner: runner,
                processInspector: realInspector,
                packageVersionProvider: versionProvider);

            Assert.True(service.DiscoverWinGetUpdates().Succeeded);
            Assert.True(service.StartWinGetUpdates(
            [
                new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0"),
                new WinGetSelectedPackageRequest("Contoso.AppB", "winget", "3.0.0")
            ], confirmed: true).Started);
            await WaitForSecurityIdleAsync(service);

            // Launcher exited, yet descendant is STILL alive -> batch stopped, PendingReconciliation!
            Assert.Equal(1, runner.UpgradeInvocationCount);
            var unresolved = Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Equal(SoftwareUpdateReconciliationState.IndeterminatePendingReconciliation, unresolved.ReconciliationState);
            Assert.Single(unresolved.DescendantProcesses);

            // Reconcile while real inert child is STILL alive -> MUST stay blocked!
            SoftwareUpdateReconcileResponse whileChildAlive = service.ReconcileSoftwareUpdates();
            Assert.Equal(1, whileChildAlive.RemainingUnresolvedCount);
            Assert.False(inertChild.HasExited); // Never force-killed!

            // End the inert child in the test harness and reconcile -> R-011C-02: matching target version alone
            // after an outliving-descendant interruption MUST record observed version truthfully while STILL
            // preserving PendingReconciliation protection (cannot rule out out-of-tree installer work)!
            inertChild.Kill();
            inertChild.WaitForExit(3000);
            childPidToCleanup = null;

            SoftwareUpdateReconcileResponse afterChildExit = service.ReconcileSoftwareUpdates();
            Assert.Equal(1, afterChildExit.RemainingUnresolvedCount);
            Assert.Equal(0, afterChildExit.ResolvedCount);
            DurableSoftwareUpdateOperationRecord preserved = Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Equal("2.0.0", preserved.ObservedInstalledVersionAfter);
            Assert.Contains(preserved.DescendantProcesses, d => d.ProcessId == childIdentity.ProcessId && d.CreationTime100ns == childIdentity.CreationTime100ns); // Known descendant identity preserved (alongside any Windows child such as conhost.exe)!
        }
        finally
        {
            if (childPidToCleanup.HasValue)
            {
                try
                {
                    using var p = Process.GetProcessById(childPidToCleanup.Value);
                    if (!p.HasExited) p.Kill();
                }
                catch { }
            }
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public async Task V10_WinGet_RestartWithUnresolvedRecord_RestoresProtection_AndReconcilesOnTrustworthyEvidence()
    {
        string dbPath = CreateTempDbPath("v10-restart-reconcile.db");
        try
        {
            // Session 1: Timeout leaves durable unresolved record in SQLite.
            using (var store1 = new SqlitePersistenceStore(dbPath))
            {
                var runner1 = new ConfigurableWinGetRunner
                {
                    NextUpgradeOutcome = _ => new CommandExecutionOutput(
                        Started: true, ExitCode: -1, StdOut: string.Empty, StdErr: string.Empty,
                        LaunchError: "Timed out", TimedOut: true, ProcessId: 77777, ProcessCreationTime100ns: 133222222222222222L)
                };
                using var service1 = new SecurityUpdateService(
                    new ActiveDefenderStub(), new InertElevatedClient(),
                    persistenceStore: store1, activitySink: store1, commandRunner: runner1);

                Assert.True(service1.DiscoverWinGetUpdates().Succeeded);
                Assert.True(service1.StartWinGetUpdates([new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0")], confirmed: true).Started);
                await WaitForSecurityIdleAsync(service1);
                Assert.Single(store1.QueryUnresolvedSoftwareUpdateOperations());
            }

            // Session 2 (simulated application restart): Protection MUST be restored immediately on startup!
            using (var store2 = new SqlitePersistenceStore(dbPath))
            {
                var runner2 = new ConfigurableWinGetRunner();
                var inspector2 = new StubProcessInspector
                {
                    NextResult = new UpdateProcessInspectionResult(UpdateProcessInspectionStatus.ProcessNotFound, 77777, Detail: "Process exited.")
                };
                var versionProvider2 = new StubPackageVersionProvider
                {
                    // First try: observed version differs from target ("1.5.0" != "2.0.0") -> MUST preserve uncertainty!
                    NextObservation = (_, _, _) => new InstalledPackageVersionObservation(true, true, "1.5.0")
                };

                using var service2 = new SecurityUpdateService(
                    new ActiveDefenderStub(), new InertElevatedClient(),
                    persistenceStore: store2, activitySink: store2, commandRunner: runner2,
                    processInspector: inspector2, packageVersionProvider: versionProvider2);

                Assert.True(service2.DiscoverWinGetUpdates().Succeeded);
                Assert.Single(service2.GetUnresolvedSoftwareUpdateOperations());

                // Blocked after restart!
                SecurityActionStartResponse blocked = service2.StartWinGetUpdates(
                    [new WinGetSelectedPackageRequest("Contoso.AppB", "winget", "3.0.0")], confirmed: true);
                Assert.False(blocked.Started);
                Assert.Equal(0, runner2.UpgradeInvocationCount);

                // Reconcile when observed version differs from target -> MUST stay unresolved and NOT substitute target!
                SoftwareUpdateReconcileResponse mismatchRecon = service2.ReconcileSoftwareUpdates();
                Assert.Equal(1, mismatchRecon.RemainingUnresolvedCount);
                Assert.Equal("1.5.0", service2.GetUnresolvedSoftwareUpdateOperations()[0].ObservedInstalledVersionAfter);

                // R-011C-02: Even when fresh read-only observation reports target version "2.0.0" after a timeout + restart,
                // matching target version alone does NOT prove out-of-tree Windows installer tasks finished -> protection MUST remain active!
                versionProvider2.NextObservation = (_, _, _) => new InstalledPackageVersionObservation(true, true, "2.0.0");
                SoftwareUpdateReconcileResponse targetMatchedRecon = service2.ReconcileSoftwareUpdates();
                Assert.Equal(1, targetMatchedRecon.RemainingUnresolvedCount);
                Assert.Equal(0, targetMatchedRecon.ResolvedCount);
                Assert.Single(store2.QueryUnresolvedSoftwareUpdateOperations());
                Assert.Equal("2.0.0", service2.GetUnresolvedSoftwareUpdateOperations()[0].ObservedInstalledVersionAfter);

                // Subsequent incompatible update MUST STILL be blocked!
                Assert.False(service2.StartWinGetUpdates([new WinGetSelectedPackageRequest("Contoso.AppB", "winget", "3.0.0")], confirmed: true).Started);
                Assert.Equal(0, runner2.UpgradeInvocationCount);
            }
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    [Fact]
    public async Task V10_WinGet_InitialAndTerminalPersistenceFailures_AndVersionDiscoveryAndMismatch_AndConcurrency()
    {
        // 1. Initial durable persistence failure prevents dispatch completely!
        string dbInitFail = CreateTempDbPath("v10-init-persist-fail.db");
        try
        {
            using var failingStore = new SqlitePersistenceStore(
                dbInitFail, 7, 90, 16, 64, 32,
                beforeOperationHook: op =>
                {
                    if (op == "write:softwareUpdate") throw new IOException("Simulated disk full before dispatch.");
                });
            var runner = new ConfigurableWinGetRunner();
            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(), new InertElevatedClient(),
                persistenceStore: failingStore, commandRunner: runner);

            Assert.True(service.DiscoverWinGetUpdates().Succeeded);
            Assert.True(service.StartWinGetUpdates([new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0")], confirmed: true).Started);
            await WaitForSecurityIdleAsync(service);

            Assert.Equal(0, runner.UpgradeInvocationCount); // WinGet was NEVER launched!
            Assert.Equal(SecurityOperationStatus.Failed, service.GetStateSnapshot().RecentResults[0].Status);
        }
        finally
        {
            CleanupDbPath(dbInitFail);
        }

        // 2. Terminal persistence failure preserves incompatible-operation protection and stops batch!
        string dbTermFail = CreateTempDbPath("v10-term-persist-fail.db");
        try
        {
            int writeCount = 0;
            using var termFailStore = new SqlitePersistenceStore(
                dbTermFail, 7, 90, 16, 64, 32,
                beforeOperationHook: op =>
                {
                    if (op == "write:softwareUpdate" && Interlocked.Increment(ref writeCount) >= 3)
                    {
                        // Writes 1 (IntentPersisted) and 2 (Dispatching) succeed; terminal commit #3 fails!
                        throw new IOException("Simulated SQLite failure during terminal commit.");
                    }
                });
            var runner = new ConfigurableWinGetRunner
            {
                NextUpgradeOutcome = _ => new CommandExecutionOutput(true, 0, "Successfully installed", string.Empty)
            };
            var verProvider = new StubPackageVersionProvider
            {
                NextObservation = (_, _, _) => new InstalledPackageVersionObservation(true, true, "2.0.0")
            };
            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(), new InertElevatedClient(),
                persistenceStore: termFailStore, commandRunner: runner, packageVersionProvider: verProvider);

            Assert.True(service.DiscoverWinGetUpdates().Succeeded);
            Assert.True(service.StartWinGetUpdates(
            [
                new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0"),
                new WinGetSelectedPackageRequest("Contoso.AppB", "winget", "3.0.0")
            ], confirmed: true).Started);
            await WaitForSecurityIdleAsync(service);

            Assert.Equal(1, runner.UpgradeInvocationCount); // Package 2 never started!
            Assert.Single(service.GetUnresolvedSoftwareUpdateOperations());
            Assert.Equal(SecurityOperationStatus.PendingReconciliation, service.GetStateSnapshot().RecentResults[0].Status);

            // Protection remains active!
            Assert.False(service.StartWinGetUpdates([new WinGetSelectedPackageRequest("Contoso.AppB", "winget", "3.0.0")], confirmed: true).Started);
        }
        finally
        {
            CleanupDbPath(dbTermFail);
        }

        // 3. Version discovery failure & observed version differs from target -> NEVER substitute TargetVersion!
        string dbVerCheck = CreateTempDbPath("v10-ver-check.db");
        try
        {
            using var store = new SqlitePersistenceStore(dbVerCheck);
            var runner = new ConfigurableWinGetRunner
            {
                NextUpgradeOutcome = _ => new CommandExecutionOutput(true, 0, "Successfully installed", string.Empty)
            };
            var verProvider = new StubPackageVersionProvider
            {
                NextObservation = (_, _, _) => new InstalledPackageVersionObservation(false, false, null, "Discovery timed out")
            };
            using var service = new SecurityUpdateService(
                new ActiveDefenderStub(), new InertElevatedClient(),
                persistenceStore: store, commandRunner: runner, packageVersionProvider: verProvider);

            Assert.True(service.DiscoverWinGetUpdates().Succeeded);

            // 3a. Discovery failure -> InstalledVersionAfter is null (NOT "2.0.0"!), status Inconclusive
            Assert.True(service.StartWinGetUpdates([new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0")], confirmed: true).Started);
            await WaitForSecurityIdleAsync(service);
            var discFailRes = service.GetStateSnapshot().RecentResults[0];
            Assert.Equal(SecurityOperationStatus.Inconclusive, discFailRes.Status);
            Assert.Null(discFailRes.InstalledVersionAfter);

            // 3b. Observed version differs ("1.9.5" != "2.0.0") -> reports "1.9.5" (NOT "2.0.0"!), status Inconclusive
            verProvider.NextObservation = (_, _, _) => new InstalledPackageVersionObservation(true, true, "1.9.5");
            Assert.True(service.StartWinGetUpdates([new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0")], confirmed: true).Started);
            await WaitForSecurityIdleAsync(service);
            var diffRes = service.GetStateSnapshot().RecentResults[0];
            Assert.Equal(SecurityOperationStatus.Inconclusive, diffRes.Status);
            Assert.Equal("1.9.5", diffRes.InstalledVersionAfter);

            // 4. Concurrent incompatible update requests -> exactly 1 starts, all others rejected!
            using var gate = new ManualResetEventSlim(false);
            runner.NextUpgradeOutcome = _ =>
            {
                gate.Wait(TimeSpan.FromSeconds(5));
                return new CommandExecutionOutput(true, 0, "Successfully installed", string.Empty);
            };
            verProvider.NextObservation = (_, _, _) => new InstalledPackageVersionObservation(true, true, "2.0.0");

            Task<SecurityActionStartResponse>[] concurrent = Enumerable.Range(0, 6)
                .Select(_ => Task.Run(() => service.StartWinGetUpdates([new WinGetSelectedPackageRequest("Contoso.AppA", "winget", "2.0.0")], confirmed: true)))
                .ToArray();
            SecurityActionStartResponse[] responses = await Task.WhenAll(concurrent);
            Assert.Equal(1, responses.Count(r => r.Started));
            Assert.Equal(5, responses.Count(r => !r.Started));

            gate.Set();
            await WaitForSecurityIdleAsync(service);
        }
        finally
        {
            CleanupDbPath(dbVerCheck);
        }
    }

    [Fact]
    public async Task V10_SqliteV6ToV8Migration_IsNonDestructive_AndClearActivityAndRetentionPreserveUnresolvedUpdates()
    {
        string dbPath = CreateTempDbPath("v10-v6-to-v7.db");
        try
        {
            // Seed a real SQLite schema v6 database with existing activity & servicing rows.
            DateTimeOffset oldTime = DateTimeOffset.UtcNow.AddDays(-120);
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY, applied_at_utc TEXT NOT NULL, description TEXT NOT NULL);
                    INSERT INTO schema_migrations VALUES (1, '2026-01-01T00:00:00Z', 'v1');
                    INSERT INTO schema_migrations VALUES (2, '2026-01-01T00:00:00Z', 'v2');
                    INSERT INTO schema_migrations VALUES (3, '2026-01-01T00:00:00Z', 'v3');
                    INSERT INTO schema_migrations VALUES (4, '2026-01-01T00:00:00Z', 'v4');
                    INSERT INTO schema_migrations VALUES (5, '2026-01-01T00:00:00Z', 'v5');
                    INSERT INTO schema_migrations VALUES (6, '2026-01-01T00:00:00Z', 'v6');
                    CREATE TABLE telemetry_sample_ticks (timestamp_ms INTEGER PRIMARY KEY, timestamp_utc TEXT NOT NULL);
                    CREATE TABLE telemetry_samples (id INTEGER PRIMARY KEY AUTOINCREMENT, timestamp_utc TEXT NOT NULL, timestamp_ms INTEGER NOT NULL, hardware_id TEXT NOT NULL, hardware_name TEXT NOT NULL, hardware_role TEXT NOT NULL, sensor_id TEXT NOT NULL, metric_type TEXT NOT NULL, value REAL NOT NULL, unit TEXT NOT NULL, data_source TEXT NOT NULL);
                    CREATE TABLE activity_events (id INTEGER PRIMARY KEY AUTOINCREMENT, timestamp_utc TEXT NOT NULL, timestamp_ms INTEGER NOT NULL, category TEXT NOT NULL, severity TEXT NOT NULL, event_type TEXT NOT NULL, title TEXT NOT NULL, description TEXT NOT NULL, result TEXT NOT NULL, details TEXT NULL);
                    CREATE TABLE diagnostic_runs (id INTEGER PRIMARY KEY AUTOINCREMENT, run_group_id TEXT NOT NULL, check_id TEXT NOT NULL, domain TEXT NOT NULL, display_name TEXT NOT NULL, status TEXT NOT NULL, started_at_utc TEXT NOT NULL, completed_at_utc TEXT NOT NULL, completed_at_ms INTEGER NOT NULL, duration_ms INTEGER NOT NULL, used_elevation INTEGER NOT NULL, exit_code INTEGER NULL, data_source TEXT NOT NULL, summary TEXT NOT NULL, findings_json TEXT NOT NULL, raw_output_excerpt TEXT NULL, report_file_path TEXT NULL);
                    CREATE TABLE maintenance_runs (id INTEGER PRIMARY KEY AUTOINCREMENT, operation_id TEXT NOT NULL, category TEXT NOT NULL, display_name TEXT NOT NULL, status TEXT NOT NULL, started_at_utc TEXT NOT NULL, completed_at_utc TEXT NOT NULL, completed_at_ms INTEGER NOT NULL, duration_ms INTEGER NOT NULL, used_elevation INTEGER NOT NULL, exit_code INTEGER NULL, deleted_file_count INTEGER NOT NULL, deleted_bytes INTEGER NOT NULL, skipped_count INTEGER NOT NULL, failed_count INTEGER NOT NULL, restart_recommended INTEGER NOT NULL, data_source TEXT NOT NULL, summary TEXT NOT NULL, details_json TEXT NOT NULL, raw_output_excerpt TEXT NULL);
                    CREATE TABLE security_update_runs (id INTEGER PRIMARY KEY AUTOINCREMENT, operation_kind TEXT NOT NULL, target_id TEXT NOT NULL, display_name TEXT NOT NULL, status TEXT NOT NULL, started_at_utc TEXT NOT NULL, completed_at_utc TEXT NOT NULL, completed_at_ms INTEGER NOT NULL, duration_ms INTEGER NOT NULL, used_elevation INTEGER NOT NULL, exit_code INTEGER NULL, installed_version_before TEXT NULL, target_version TEXT NULL, installed_version_after TEXT NULL, restart_required INTEGER NOT NULL, data_source TEXT NOT NULL, summary TEXT NOT NULL, details_json TEXT NOT NULL, raw_output_excerpt TEXT NULL);
                    CREATE TABLE notifications (id INTEGER PRIMARY KEY AUTOINCREMENT, notification_key TEXT NOT NULL, title_key TEXT NOT NULL, message_key TEXT NOT NULL, parameters_json TEXT NOT NULL, category TEXT NOT NULL, severity TEXT NOT NULL, title TEXT NOT NULL, message TEXT NOT NULL, created_at_utc TEXT NOT NULL, created_at_ms INTEGER NOT NULL, is_read INTEGER NOT NULL DEFAULT 0, is_dismissed INTEGER NOT NULL DEFAULT 0);
                    CREATE TABLE servicing_operations (operation_instance_id TEXT PRIMARY KEY, request_id TEXT NOT NULL UNIQUE, operation_id TEXT NOT NULL, privileged_operation TEXT NOT NULL, display_name TEXT NOT NULL, created_at_utc TEXT NOT NULL, created_at_ms INTEGER NOT NULL, dispatched_at_utc TEXT NULL, updated_at_utc TEXT NOT NULL, updated_at_ms INTEGER NOT NULL, job_id TEXT NULL, process_id INTEGER NULL, process_creation_time_100ns INTEGER NULL, process_creation_time_utc TEXT NULL, expected_executable_name TEXT NULL, capture_file_reference TEXT NULL, capture_volume_serial INTEGER NULL, capture_file_index INTEGER NULL, reconciliation_state TEXT NOT NULL, is_resolved INTEGER NOT NULL, terminal_status TEXT NULL, exit_code INTEGER NULL, terminal_evidence TEXT NULL, reason TEXT NULL);
                    """;
                cmd.ExecuteNonQuery();

                using var ins = conn.CreateCommand();
                DateTimeOffset now = DateTimeOffset.UtcNow;
                ins.CommandText = "INSERT INTO activity_events (timestamp_utc, timestamp_ms, category, severity, event_type, title, description, result) VALUES (@ts, @ms, 'System', 'Info', 'legacy:v6', 'Legacy V6 Event', 'Survives migration', 'Success');";
                ins.Parameters.AddWithValue("@ts", now.ToString("O"));
                ins.Parameters.AddWithValue("@ms", now.ToUnixTimeMilliseconds());
                ins.ExecuteNonQuery();
            }

            // Migrate through both the recovery and maintenance-metric schemas.
            using var store = new SqlitePersistenceStore(dbPath);
            Assert.True(store.IsHealthy, store.LastError);
            Assert.Equal(9, store.GetStorageStatistics().SchemaVersion);
            Assert.Equal(1, store.QueryActivityEvents(new ActivityLogQuery(Keyword: "Legacy V6 Event", Range: "24h")).TotalCount);

            // Persist an old UNRESOLVED update safety record AND an old RESOLVED update record.
            var unresolvedOld = new DurableSoftwareUpdateOperationRecord(
                "op-unresolved-old", "batch-1", "Contoso.AppA", "Contoso App A", "winget",
                "1.0.0", "2.0.0", null, oldTime, oldTime, oldTime,
                55555, 133000000000000000L, oldTime, @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.0.0.0_x64__8wekyb3d8bbwe\winget.exe",
                Array.Empty<TrackedUpdateProcessIdentity>(),
                SoftwareUpdateReconciliationState.TimedOutPendingReconciliation,
                IsResolved: false, null, null, false, null, "Old unresolved timeout");

            var resolvedOld = unresolvedOld with
            {
                OperationInstanceId = "op-resolved-old",
                ReconciliationState = SoftwareUpdateReconciliationState.Completed,
                IsResolved = true,
                TerminalStatus = SecurityOperationStatus.Completed,
                ObservedInstalledVersionAfter = "2.0.0"
            };

            Assert.True(store.SaveSoftwareUpdateOperationDurable(unresolvedOld).Succeeded);
            Assert.True(store.SaveSoftwareUpdateOperationDurable(resolvedOld).Succeeded);

            // Normal ClearActivityLog() MUST preserve unresolved software update safety records!
            ClearDataResult cleared = store.ClearActivityLog();
            Assert.True(cleared.Cleared);
            Assert.Single(store.QueryUnresolvedSoftwareUpdateOperations());

            // Retention cleanup MUST prune old resolved rows while PRESERVING unresolved safety records!
            store.EnforceRetention(DateTimeOffset.UtcNow);
            var remainingUnresolved = Assert.Single(store.QueryUnresolvedSoftwareUpdateOperations());
            Assert.Equal("op-unresolved-old", remainingUnresolved.OperationInstanceId);
            var recent = store.QueryRecentSoftwareUpdateOperations(10);
            Assert.Single(recent); // resolvedOld pruned, unresolvedOld preserved!
            Assert.Equal("op-unresolved-old", recent[0].OperationInstanceId);
            await store.FlushAsync();
        }
        finally
        {
            CleanupDbPath(dbPath);
        }
    }

    // =========================================================================
    // V-17 — WinGet Identity and Trusted Execution
    // =========================================================================

    [Fact]
    public void V17_WinGetIdentity_VerifiesTrustedPackage_AndRejectsInvalidSig_UnexpectedPkg_SimilarPublisher_AliasMismatch_Unavailable_Ambiguous()
    {
        const string pf = @"C:\Program Files";
        const string validFullName = "Microsoft.DesktopAppInstaller_1.29.380.0_x64__8wekyb3d8bbwe";
        const string validInstallDir = @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.29.380.0_x64__8wekyb3d8bbwe";
        const string validExe = @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.29.380.0_x64__8wekyb3d8bbwe\winget.exe";

        var validPkg = new WinGetRegisteredPackageInfo(validFullName, WinGetIdentityResolver.ExpectedPackageFamilyName, validInstallDir, "v1.29.380.0");
        var validSig = new WinGetSignatureInspectionResult(
            WinGetSignatureValidationStatus.ValidOfflineOnly, true,
            "Microsoft Corporation", "Microsoft Corporation", "US",
            "Microsoft Code Signing PCA 2024", "Microsoft Corporation",
            RevocationCheckedOnline: false, Detail: "Valid offline");
        var matchingAlias = new WinGetAliasInspectionResult(
            Exists: true, IsValidAppExecLink: true,
            WinGetIdentityResolver.ExpectedPackageFamilyName,
            WinGetIdentityResolver.ExpectedAppUserModelId,
            validExe, null);

        // 1. Correct trusted identity -> resolves to EXACT protected Program Files\WindowsApps binary (NOT alias!)
        var okResolver = new WinGetIdentityResolver(
            new FakeWinGetPackageSource([validPkg], pf, matchingAlias, exeExists: true),
            new FakeSignatureVerifier(validSig));
        WinGetTrustedIdentityResult okRes = okResolver.ResolveAndVerify();
        Assert.True(okRes.IsTrusted);
        Assert.Equal(validExe, okRes.VerifiedExecutablePath);
        Assert.False(okRes.RevocationCheckedOnline);
        Assert.Contains("offline", okRes.TrustSummary, StringComparison.OrdinalIgnoreCase);

        // 2. Invalid Authenticode signature -> REJECTED
        var badSigResolver = new WinGetIdentityResolver(
            new FakeWinGetPackageSource([validPkg], pf, matchingAlias, exeExists: true),
            new FakeSignatureVerifier(validSig with { Status = WinGetSignatureValidationStatus.InvalidOrUntrusted, Detail = "TRUST_E_NOSIGNATURE" }));
        Assert.False(badSigResolver.ResolveAndVerify().IsTrusted);

        // 3. Revoked signature -> REJECTED
        var revokedResolver = new WinGetIdentityResolver(
            new FakeWinGetPackageSource([validPkg], pf, matchingAlias, exeExists: true),
            new FakeSignatureVerifier(validSig with { Status = WinGetSignatureValidationStatus.Revoked, Detail = "CERT_E_REVOKED" }));
        Assert.False(revokedResolver.ResolveAndVerify().IsTrusted);

        // 4. Unexpected package family / unexpected location -> REJECTED
        var wrongFamilyPkg = validPkg with { PackageFamilyName = "Evil.DesktopAppInstaller_12345" };
        Assert.False(new WinGetIdentityResolver(
            new FakeWinGetPackageSource([wrongFamilyPkg], pf, matchingAlias, exeExists: true),
            new FakeSignatureVerifier(validSig)).ResolveAndVerify().IsTrusted);

        var wrongLocPkg = validPkg with { InstallLocation = @"C:\Users\demo\AppData\Local\Temp\Microsoft.DesktopAppInstaller_1.29.380.0_x64__8wekyb3d8bbwe" };
        Assert.False(new WinGetIdentityResolver(
            new FakeWinGetPackageSource([wrongLocPkg], pf, matchingAlias, exeExists: true),
            new FakeSignatureVerifier(validSig)).ResolveAndVerify().IsTrusted);

        // 5. Similar publisher names MUST NOT pass structured X.500 RDN verification!
        var validSubjectDn = new X500DistinguishedName("CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US");
        var validIssuerDn = new X500DistinguishedName("CN=Microsoft Code Signing PCA 2024, O=Microsoft Corporation, C=US");
        Assert.True(WinGetIdentityResolver.TryVerifyStructuredMicrosoftPublisher(validSubjectDn, validIssuerDn, out _, out _, out _, out _, out _, out _));

        string[] spoofedSubjects =
        [
            "CN=Microsoft Corporation Fake, O=Microsoft Corporation, C=US",
            "CN=Not Microsoft Corporation, O=Microsoft Corporation, C=US",
            "OU=CN=Microsoft Corporation, CN=Evil Signer, O=Evil Corp, C=US",
            "CN=Microsoft Corporation, O=Unofficial Publisher, C=US",
            "CN=Microsoft Corporation, O=Microsoft Corporation, C=RU"
        ];
        foreach (string spoof in spoofedSubjects)
        {
            Assert.False(
                WinGetIdentityResolver.TryVerifyStructuredMicrosoftPublisher(new X500DistinguishedName(spoof), validIssuerDn, out _, out _, out _, out _, out _, out _),
                $"Spoofed subject DN '{spoof}' must NOT pass Microsoft publisher verification!");
        }

        // 6. Alias target differs from the OS-registered verified target -> REJECTED!
        var mismatchedAlias = matchingAlias with
        {
            TargetExecutablePath = @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.28.0.0_x64__8wekyb3d8bbwe\winget.exe"
        };
        WinGetTrustedIdentityResult aliasMismatchRes = new WinGetIdentityResolver(
            new FakeWinGetPackageSource([validPkg], pf, mismatchedAlias, exeExists: true),
            new FakeSignatureVerifier(validSig)).ResolveAndVerify();
        Assert.False(aliasMismatchRes.IsTrusted);
        Assert.Contains("differs", aliasMismatchRes.RejectionReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 7. Unavailable App Installer (0 registered packages) -> unavailable cleanly
        WinGetTrustedIdentityResult missingRes = new WinGetIdentityResolver(
            new FakeWinGetPackageSource(Array.Empty<WinGetRegisteredPackageInfo>(), pf, new WinGetAliasInspectionResult(false, false, null, null, null, null), exeExists: false),
            new FakeSignatureVerifier(validSig)).ResolveAndVerify();
        Assert.False(missingRes.IsTrusted);

        // 8. Ambiguous executable resolution (2 distinct installations) -> REJECTED!
        var secondPkg = new WinGetRegisteredPackageInfo(
            "Microsoft.DesktopAppInstaller_1.30.0.0_x64__8wekyb3d8bbwe",
            WinGetIdentityResolver.ExpectedPackageFamilyName,
            @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.30.0.0_x64__8wekyb3d8bbwe",
            "v1.30.0.0");
        WinGetTrustedIdentityResult ambigRes = new WinGetIdentityResolver(
            new FakeWinGetPackageSource([validPkg, secondPkg], pf, matchingAlias, exeExists: true),
            new FakeSignatureVerifier(validSig)).ResolveAndVerify();
        Assert.False(ambigRes.IsTrusted);
        Assert.Contains("ambiguous", ambigRes.RejectionReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 9. No fallback to an untrusted executable in WindowsSecurityCommandRunner!
        string tempUntrusted = Path.Combine(Path.GetTempPath(), $"vergil-untrusted-wg-{Guid.NewGuid():N}.exe");
        try
        {
            File.WriteAllText(tempUntrusted, "not-winget");
            var runnerWithUntrusted = new WindowsSecurityCommandRunner(identityResolver: missingRes.IsTrusted ? okResolver : new FixedRejectedIdentityResolver("App Installer missing."));
            Assert.Null(runnerWithUntrusted.ResolveWinGetExecutable());
            CommandExecutionOutput blocked = runnerWithUntrusted.RunProcess(tempUntrusted, ["--version"], TimeSpan.FromSeconds(5));
            Assert.False(blocked.Started);
            Assert.Contains("blocked", blocked.LaunchError ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { File.Delete(tempUntrusted); } catch { }
        }
    }

    [Fact]
    public void V17_WinGetIdentity_LiveWindowsAppInstallerVerification_WhenInstalledOnHost()
    {
        var realResolver = new WinGetIdentityResolver();
        var pkgSource = new WindowsAppInstallerPackageSource();
        if (pkgSource.GetRegisteredAppInstallerPackages().Count == 0)
        {
            return; // Host does not have App Installer installed.
        }

        WinGetTrustedIdentityResult live = realResolver.ResolveAndVerify();
        Assert.True(live.IsTrusted, $"Expected live Microsoft App Installer to verify cleanly, got: {live.RejectionReason}");
        Assert.NotNull(live.VerifiedExecutablePath);
        Assert.Contains(@"Program Files\WindowsApps\Microsoft.DesktopAppInstaller_", live.VerifiedExecutablePath!, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(@"\winget.exe", live.VerifiedExecutablePath!, StringComparison.OrdinalIgnoreCase);
        Assert.False(live.RevocationCheckedOnline);
    }

    // =========================================================================
    // V-18 — Conservative Defender State Classification
    // =========================================================================

    [Fact]
    public void V18_DefenderClassification_HandlesAllStates_Contradictions_MisleadingNames_AndProviderExceptions()
    {
        var verifiedDefenderProduct = new RegisteredAntivirusProduct(
            "Windows Defender", true, true, true,
            SecurityProductIdentityKind.MicrosoftDefender,
            DefenderStatus.MicrosoftDefenderSecurityCenterGuid,
            "windowsdefender://",
            @"%ProgramFiles%\Windows Defender\MsMpeng.exe");

        var thirdPartyProduct = new RegisteredAntivirusProduct(
            "Bitdefender Total Security", true, true, false,
            SecurityProductIdentityKind.ThirdPartyAntivirus,
            "{11111111-2222-3333-4444-555555555555}",
            @"C:\Program Files\Bitdefender\Bitdefender Security\bdagent.exe",
            @"C:\Program Files\Bitdefender\Bitdefender Security\bdwtxag.exe");

        // 1. Misleading display name ("Bitdefender" / "Super Defender Pro") MUST NOT be classified as Microsoft Defender!
        var (bitDefIsDef, bitDefKind) = DefenderStatus.IdentifySecurityCenterProduct(
            "Bitdefender Antivirus Free",
            "{11111111-2222-3333-4444-555555555555}",
            @"C:\Program Files\Bitdefender\bdagent.exe",
            null);
        Assert.False(bitDefIsDef);
        Assert.Equal(SecurityProductIdentityKind.ThirdPartyAntivirus, bitDefKind);

        var (spoofNameOnlyIsDef, spoofNameOnlyKind) = DefenderStatus.IdentifySecurityCenterProduct(
            "Super Defender Pro", null, null, null);
        Assert.False(spoofNameOnlyIsDef);
        Assert.Equal(SecurityProductIdentityKind.Unknown, spoofNameOnlyKind);

        // Contradictory GUID + non-Defender binary path -> Unknown!
        var (contradictIdIsDef, contradictIdKind) = DefenderStatus.IdentifySecurityCenterProduct(
            "Windows Defender",
            DefenderStatus.MicrosoftDefenderSecurityCenterGuid,
            @"C:\Program Files\ThirdPartyAV\av.exe",
            null);
        Assert.False(contradictIdIsDef);
        Assert.Equal(SecurityProductIdentityKind.Unknown, contradictIdKind);

        // 2. Defender active with consistent evidence -> Active and actions enabled.
        var (sActive, _) = DefenderStatus.ClassifyState(true, true, true, "Normal", [verifiedDefenderProduct], securityCenterQuerySucceeded: true);
        Assert.Equal(DefenderProtectionState.Active, sActive);

        // 3. Defender passive -> Passive & actions disabled
        var (sPassive, _) = DefenderStatus.ClassifyState(true, true, false, "Passive mode", [verifiedDefenderProduct with { IsEnabled = false }, thirdPartyProduct], securityCenterQuerySucceeded: true);
        Assert.Equal(DefenderProtectionState.Passive, sPassive);

        // 4. Active third-party antivirus (Defender inactive) -> ReplacedByThirdParty
        var (missing, missingSummary) = DefenderStatus.ClassifyState(null, null, null, null, [thirdPartyProduct],
            securityCenterQuerySucceeded: true, defenderProviderQuerySucceeded: false);
        Assert.Equal(DefenderProtectionState.UnknownOrContradictory, missing);
        Assert.Contains("third-party", missingSummary);
        Assert.Equal(DefenderProtectionState.UnknownOrContradictory,
            DefenderStatus.ClassifyState(false, false, false, "Not running", [verifiedDefenderProduct]).State);
        Assert.Equal(DefenderProtectionState.UnknownOrContradictory,
            DefenderStatus.ClassifyState(true, true, true, "Normal",
                [verifiedDefenderProduct, verifiedDefenderProduct with { IsEnabled = false }]).State);
        var (sThirdParty, _) = DefenderStatus.ClassifyState(false, false, false, "Not running", [verifiedDefenderProduct with { IsEnabled = false }, thirdPartyProduct], securityCenterQuerySucceeded: true);
        Assert.Equal(DefenderProtectionState.ReplacedByThirdParty, sThirdParty);

        // 5. Contradictory Defender (realTimeEnabled=true) AND active third-party AV -> UnknownOrContradictory!
        var (sContradict, _) = DefenderStatus.ClassifyState(true, true, true, "Normal", [verifiedDefenderProduct, thirdPartyProduct], securityCenterQuerySucceeded: true);
        Assert.Equal(DefenderProtectionState.UnknownOrContradictory, sContradict);

        // 6. Contradictory internal Defender flags (realTimeEnabled=true while serviceEnabled=false) -> UnknownOrContradictory!
        var (sInternalContradict, _) = DefenderStatus.ClassifyState(false, true, true, "Normal", [verifiedDefenderProduct], securityCenterQuerySucceeded: true);
        Assert.Equal(DefenderProtectionState.UnknownOrContradictory, sInternalContradict);

        // 7. Incomplete Defender flags (realTimeEnabled=true while serviceEnabled=null) -> UnknownOrContradictory (NEVER Active!)
        var (sIncomplete, _) = DefenderStatus.ClassifyState(null, true, true, "Normal", [verifiedDefenderProduct], securityCenterQuerySucceeded: true);
        Assert.Equal(DefenderProtectionState.UnknownOrContradictory, sIncomplete);

        // 8. Missing SecurityCenter2 data while Defender claims active -> UnknownOrContradictory (cannot rule out 3rd-party AV!)
        var (sMissingSc2, _) = DefenderStatus.ClassifyState(true, true, true, "Normal", Array.Empty<RegisteredAntivirusProduct>(), securityCenterQuerySucceeded: false);
        Assert.Equal(DefenderProtectionState.UnknownOrContradictory, sMissingSc2);

        // 9. Unknown active product identity -> UnknownOrContradictory!
        var unknownActive = new RegisteredAntivirusProduct("Mystery Security Suite", true, true, false, SecurityProductIdentityKind.Unknown);
        var (sUnknownProd, _) = DefenderStatus.ClassifyState(true, true, true, "Normal", [unknownActive], securityCenterQuerySucceeded: true);
        Assert.Equal(DefenderProtectionState.UnknownOrContradictory, sUnknownProd);

        // 10. Missing provider data -> Unavailable (NEVER Active!)
        var (sMissingAll, _) = DefenderStatus.ClassifyState(null, null, null, null, Array.Empty<RegisteredAntivirusProduct>(), securityCenterQuerySucceeded: false, defenderProviderQuerySucceeded: false);
        Assert.Equal(DefenderProtectionState.Unavailable, sMissingAll);

        // 11. WindowsDefenderMonitor with injected provider exceptions & contradictory data -> blocks all Defender actions!
        var throwingSource = new FakeDefenderWmiSource
        {
            ThrowOnDefender = true,
            ThrowOnSecurityCenter = true
        };
        var monitor = new WindowsDefenderMonitor(dataSource: throwingSource);
        DefenderStatus exStatus = monitor.GetDefenderStatus();
        Assert.Equal(DefenderProtectionState.Unavailable, exStatus.ProtectionState);
        DefenderActionAvailability exAvail = SecurityUpdateValidator.EvaluateDefenderAvailability(exStatus);
        Assert.False(exAvail.CanUpdateSignatures);
        Assert.False(exAvail.CanRunQuickScan);
        Assert.False(exAvail.ElevatedFallbackAvailable);

        throwingSource.ThrowOnSecurityCenter = false;
        throwingSource.ThrowOnDefender = false;
        throwingSource.SecurityCenterOutcome = new(true, [thirdPartyProduct]);
        var missingWithRegistration = monitor.GetDefenderStatus();
        Assert.Equal(DefenderProtectionState.UnknownOrContradictory, missingWithRegistration.ProtectionState);
        Assert.Null(missingWithRegistration.RealTimeProtectionEnabled);
        Assert.False(missingWithRegistration.DefenderProviderQuerySucceeded);
        Assert.Equal(thirdPartyProduct, Assert.Single(missingWithRegistration.RegisteredProducts));
        throwingSource.SecurityCenterOutcome = new(true, [verifiedDefenderProduct]);
        throwingSource.DefenderOutcome = new(true, false, new(true, true, true, true, true, "Normal", "1.0", null, null, null));
        Assert.True(SecurityUpdateValidator.EvaluateDefenderAvailability(monitor.GetDefenderStatus()).CanRunQuickScan);

        // Contradictory live monitor via SecurityUpdateService -> refuses StartDefenderAction!
        var contradictSource = new FakeDefenderWmiSource
        {
            DefenderOutcome = new DefenderWmiQueryOutcome(true, false, new DefenderWmiComputerStatusSnapshot(
                true, true, true, true, true, "Normal", "1.425.0.0", DateTimeOffset.UtcNow, null, null)),
            SecurityCenterOutcome = new SecurityCenterQueryOutcome(true, [verifiedDefenderProduct, thirdPartyProduct])
        };
        var contradictMonitor = new WindowsDefenderMonitor(dataSource: contradictSource);
        var elevatedStub = new InertElevatedClient();
        using var secService = new SecurityUpdateService(contradictMonitor, elevatedStub, commandRunner: new ConfigurableWinGetRunner());
        DefenderStatus refreshed = secService.RefreshDefenderStatus();
        Assert.Equal(DefenderProtectionState.UnknownOrContradictory, refreshed.ProtectionState);
        Assert.False(secService.StartDefenderAction(SecurityActionIds.DefenderQuickScan, confirmed: true).Started);
        Assert.False(secService.StartDefenderAction(SecurityActionIds.DefenderUpdateSignatures, confirmed: true).Started);
        Assert.Equal(0, elevatedStub.StartCalls);

        // Native Windows Security tool remains available in the fixed allowlist as the safe manual alternative.
        string? openedExe = null;
        IReadOnlyList<string>? openedArgs = null;
        var toolLauncher = new WindowsNativeToolLauncher(launchProcessOverride: (exe, args) => { openedExe = exe; openedArgs = args; return true; });
        NativeWindowsToolOpenResult winSec = toolLauncher.OpenTool(NativeWindowsToolTargets.WindowsSecurity);
        Assert.True(winSec.Opened);
        Assert.EndsWith(@"\explorer.exe", openedExe!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["windowsdefender:"], openedArgs);
    }

    // =========================================================================
    // V-27 — Safe Temporary-File Cleanup Eligibility
    // =========================================================================

    [Fact]
    public void V27_SafeTempCleanup_PositiveEligibility_PreservesPersonalDocsImagesArchivesDisguisedUnknown_AndHandlesReplacementAndPartialFailure()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), $"vergil-v27-test-{Guid.NewGuid():N}");
        string fakeProfile = Path.Combine(sandbox, "UserProfile");
        string fakeLocalAppData = Path.Combine(fakeProfile, "AppData", "Local");
        string verifiedTempRoot = Path.Combine(fakeLocalAppData, "Temp");
        string redirectedTempDir = Path.Combine(fakeProfile, "Projects", "Temp");
        string arbitraryTmpDir = Path.Combine(fakeProfile, "Tmp");
        string outsideDir = Path.Combine(sandbox, "OutsideSensitive");

        Directory.CreateDirectory(verifiedTempRoot);
        Directory.CreateDirectory(Path.Combine(verifiedTempRoot, "WinGet"));
        Directory.CreateDirectory(redirectedTempDir);
        Directory.CreateDirectory(arbitraryTmpDir);
        Directory.CreateDirectory(outsideDir);

        DateTime oldUtc = DateTime.UtcNow.AddHours(-3);
        DateTime recentUtc = DateTime.UtcNow.AddMinutes(-2);
        string junctionPath = Path.Combine(verifiedTempRoot, "junction-dir");

        try
        {
            // --- 1. Root location verification (reject %TEMP% override & arbitrary Temp/Tmp directories) ---
            var rootPolicyEngine = new SafeTempCleanupEngine(
                explicitTestRoots: null,
                minFileAge: TimeSpan.FromMinutes(15),
                clock: null,
                localAppDataOverride: () => fakeLocalAppData,
                userProfileOverride: () => fakeProfile,
                envTempOverride: () => redirectedTempDir);

            List<string> resolvedRoots = rootPolicyEngine.ResolveValidatedAllowlistedRoots(out List<string> rootNotes);
            Assert.Single(resolvedRoots);
            Assert.Equal(Path.GetFullPath(verifiedTempRoot), resolvedRoots[0], ignoreCase: true);
            Assert.Contains(rootNotes, n => n.Contains("Ignored %TEMP%", StringComparison.OrdinalIgnoreCase));

            // Arbitrary directory merely named "Temp" or "Tmp" MUST be rejected when enforcing verified LocalAppData\Temp!
            Assert.False(SafeTempCleanupEngine.TryValidateRootDirectory(redirectedTempDir, true, fakeLocalAppData, fakeProfile, out _, out _));
            Assert.False(SafeTempCleanupEngine.TryValidateRootDirectory(arbitraryTmpDir, true, fakeLocalAppData, fakeProfile, out _, out _));
            Assert.True(SafeTempCleanupEngine.TryValidateRootDirectory(verifiedTempRoot, true, fakeLocalAppData, fakeProfile, out _, out _));

            // --- 2. Create eligible temporary artifacts (all 4 explicit positive classes) ---
            string eligAttr = Path.Combine(verifiedTempRoot, "os-marked-scratch.tmp");
            File.WriteAllText(eligAttr, new string('X', 1024));
            File.SetAttributes(eligAttr, FileAttributes.Temporary);
            File.SetLastWriteTimeUtc(eligAttr, oldUtc);

            string eligLog = Path.Combine(verifiedTempRoot, "MSI1a2b3c.log");
            File.WriteAllText(eligLog, "=== Verbose logging started: 2026-12-01 ===\nAction completed.\n");
            File.SetLastWriteTimeUtc(eligLog, oldUtc);

            string eligCacheSubdir = Path.Combine(verifiedTempRoot, "WinGet", "catalog-01.cache");
            File.WriteAllText(eligCacheSubdir, "winget-cache-entry-payload");
            File.SetLastWriteTimeUtc(eligCacheSubdir, oldUtc);

            string eligEmptyStub = Path.Combine(verifiedTempRoot, "orphaned-empty.tmp");
            File.WriteAllBytes(eligEmptyStub, Array.Empty<byte>());
            File.SetLastWriteTimeUtc(eligEmptyStub, oldUtc);

            string eligWillBeReplaced = Path.Combine(verifiedTempRoot, "replaced-after-preview.tmp");
            File.WriteAllText(eligWillBeReplaced, "original-scratch-512");
            File.SetAttributes(eligWillBeReplaced, FileAttributes.Temporary);
            File.SetLastWriteTimeUtc(eligWillBeReplaced, oldUtc);

            // --- 3. Create files that MUST BE PRESERVED ---
            // Personal documents inside Temp
            string personalDocx = CreateOldFile(verifiedTempRoot, "contract.docx", "doc-content", oldUtc);
            string personalPdf = CreateOldFile(verifiedTempRoot, "tax-2026.pdf", "%PDF-1.7\n1 0 obj", oldUtc);
            string personalTxt = CreateOldFile(verifiedTempRoot, "personal-notes.txt", "My private notes", oldUtc);
            string recoveryFile = CreateOldFile(verifiedTempRoot, "AutoRecovery save.asd", "recovery-data", oldUtc);

            // Images & archives inside Temp
            string photoJpg = CreateOldBytes(verifiedTempRoot, "vacation.jpg", [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10], oldUtc);
            string archiveZip = CreateOldBytes(verifiedTempRoot, "backup.zip", [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00], oldUtc);

            // Misleading temporary extensions (real PDF / JPEG / ZIP / SQLite / PE headers renamed to .tmp, EVEN with Temporary attr!)
            string disguisedPdf = CreateOldBytes(verifiedTempRoot, "disguised-pdf.tmp", Encoding.ASCII.GetBytes("%PDF-1.7\nsecret"), oldUtc, FileAttributes.Temporary);
            string disguisedJpg = CreateOldBytes(Path.Combine(verifiedTempRoot, "WinGet"), "disguised-photo.tmp", [0xFF, 0xD8, 0xFF, 0xE1, 0x01, 0x02], oldUtc);
            string disguisedZip = CreateOldBytes(verifiedTempRoot, "disguised-archive.temp", [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00], oldUtc, FileAttributes.Temporary);
            string disguisedSqlite = CreateOldBytes(verifiedTempRoot, "disguised-db.cache", Encoding.ASCII.GetBytes("SQLite format 3\0data"), oldUtc, FileAttributes.Temporary);
            string disguisedPe = CreateOldBytes(verifiedTempRoot, "disguised-bin.tmp", [0x4D, 0x5A, 0x90, 0x00], oldUtc, FileAttributes.Temporary);

            // Unknown file classes (arbitrary .tmp without Temporary attr, unknown .xyz, generic user.log)
            string arbitraryTmp = CreateOldFile(verifiedTempRoot, "unmarked-mystery.tmp", "Possibly important user draft", oldUtc);
            string unknownExt = CreateOldFile(verifiedTempRoot, "unknown-format.xyz", "custom-data", oldUtc);
            string genericLog = CreateOldFile(verifiedTempRoot, "my-journal.log", "Personal journal entry", oldUtc);

            // Recent & locked eligible files
            string recentEligible = CreateOldFile(verifiedTempRoot, "recent-scratch.tmp", "recent", recentUtc, FileAttributes.Temporary);
            string lockedEligible = CreateOldFile(verifiedTempRoot, "locked-scratch.tmp", "locked", oldUtc, FileAttributes.Temporary);

            // Hard link & directory junction
            string outsideTarget = CreateOldFile(outsideDir, "important-outside.tmp", "KEEP", oldUtc, FileAttributes.Temporary);
            string hardLinkPath = Path.Combine(verifiedTempRoot, "hardlinked.tmp");
            Assert.True(CreateHardLinkW(hardLinkPath, outsideTarget, IntPtr.Zero));
            CreateDirectoryJunction(junctionPath, outsideDir);

            // --- 4. Build Preview using production SafeTempCleanupEngine (no test eligibility override!) ---
            var engine = new SafeTempCleanupEngine(
                explicitTestRoots: null,
                minFileAge: TimeSpan.FromMinutes(15),
                clock: null,
                localAppDataOverride: () => fakeLocalAppData,
                userProfileOverride: () => fakeProfile,
                envTempOverride: () => redirectedTempDir,
                deleteDispositionOverride: (cand, handle) =>
                {
                    // Simulate partial deletion failure on eligLog only!
                    if (cand.RelativeName.Equals("MSI1a2b3c.log", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                    // Perform genuine file delete for the other candidates on the test fixture.
                    var disp = new TestFileDispositionInfo { DeleteFile = true };
                    return SetFileInformationByHandle(handle, 4, ref disp, Marshal.SizeOf<TestFileDispositionInfo>());
                });

            TempCleanupPreview preview;
            IReadOnlyList<TempFileCandidate> approved;
            IReadOnlyList<string> canonicalRoots;
            using (var lockStream = new FileStream(lockedEligible, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                (preview, approved, canonicalRoots) = engine.BuildPreview();
            }

            Assert.False(preview.DirectDeletionWithheld);
            Assert.Equal(5, preview.EligibleFileCount);
            Assert.Equal(5, preview.SampleCandidates.Count);
            Assert.Equal(5, approved.Count);
            Assert.False(preview.IsTruncated);
            Assert.All(approved, c => Assert.False(c.DefaultSelected));
            Assert.Contains(approved, c => c.RelativeName.Equals("os-marked-scratch.tmp", StringComparison.OrdinalIgnoreCase) && c.EligibilityClass == SafeTempCleanupEngine.ClassOsTemporaryAttribute);
            Assert.Contains(approved, c => c.RelativeName.Equals("MSI1a2b3c.log", StringComparison.OrdinalIgnoreCase) && c.EligibilityClass == SafeTempCleanupEngine.ClassKnownMachineLog);
            Assert.Contains(approved, c => c.RelativeName.Equals(@"WinGet\catalog-01.cache", StringComparison.OrdinalIgnoreCase) && c.EligibilityClass == SafeTempCleanupEngine.ClassVerifiedTempCacheSubdir);
            Assert.Contains(approved, c => c.RelativeName.Equals("orphaned-empty.tmp", StringComparison.OrdinalIgnoreCase) && c.EligibilityClass == SafeTempCleanupEngine.ClassEmptyOrphanedTempStub);

            // --- 5. Mutate 1 candidate after preview AND create a brand-new eligible file AFTER preview! ---
            File.Delete(eligWillBeReplaced);
            File.WriteAllText(eligWillBeReplaced, "BRAND-NEW-IMPORTANT-CONTENT");
            File.SetAttributes(eligWillBeReplaced, FileAttributes.Temporary);
            File.SetLastWriteTimeUtc(eligWillBeReplaced, oldUtc);

            string newlyCreatedAfterPreview = CreateOldFile(verifiedTempRoot, "created-after-preview.tmp", "new-file", oldUtc, FileAttributes.Temporary);

            // --- 6. Execute approved candidate set ---
            TempCleanupDeletionOutcome outcome = engine.DeleteApprovedCandidates(approved, canonicalRoots);

            // Expected: 3 deleted (eligAttr, eligCacheSubdir, eligEmptyStub), 1 skipped (eligWillBeReplaced), 1 failed (eligLog)!
            long expectedDeletedBytes = 1024 + Encoding.UTF8.GetByteCount("winget-cache-entry-payload") + 0;
            Assert.Equal(3, outcome.DeletedFileCount);
            Assert.Equal(expectedDeletedBytes, outcome.DeletedBytes);
            Assert.Equal(1, outcome.SkippedCount);
            Assert.Equal(1, outcome.FailedCount);

            // Verified deletions
            Assert.False(File.Exists(eligAttr));
            Assert.False(File.Exists(eligCacheSubdir));
            Assert.False(File.Exists(eligEmptyStub));

            // Replaced, failed, newly-created, personal, image, archive, disguised, unknown, recent, locked, hardlink, outside MUST ALL SURVIVE!
            foreach (string mustExist in new[]
            {
                eligLog, eligWillBeReplaced, newlyCreatedAfterPreview,
                personalDocx, personalPdf, personalTxt, recoveryFile,
                photoJpg, archiveZip,
                disguisedPdf, disguisedJpg, disguisedZip, disguisedSqlite, disguisedPe,
                arbitraryTmp, unknownExt, genericLog,
                recentEligible, lockedEligible, hardLinkPath, outsideTarget
            })
            {
                Assert.True(File.Exists(mustExist), $"Expected protected/excluded file to remain untouched: {mustExist}");
            }
            Assert.True(Directory.Exists(verifiedTempRoot));
        }
        finally
        {
            try
            {
                if (Directory.Exists(junctionPath)) Directory.Delete(junctionPath, recursive: false);
            }
            catch { }
            try { Directory.Delete(sandbox, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // Helpers & Test Doubles
    // =========================================================================

    private static string CreateTempDbPath(string fileName)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"vergil-011c-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, fileName);
    }

    private static void CleanupDbPath(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        try
        {
            string? dir = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch { }
    }

    private static string CreateOldFile(string dir, string name, string content, DateTime utcTime, FileAttributes attrs = FileAttributes.Normal)
    {
        string path = Path.Combine(dir, name);
        File.WriteAllText(path, content);
        if (attrs != FileAttributes.Normal) File.SetAttributes(path, attrs);
        File.SetLastWriteTimeUtc(path, utcTime);
        return path;
    }

    private static string CreateOldBytes(string dir, string name, byte[] bytes, DateTime utcTime, FileAttributes attrs = FileAttributes.Normal)
    {
        string path = Path.Combine(dir, name);
        File.WriteAllBytes(path, bytes);
        if (attrs != FileAttributes.Normal) File.SetAttributes(path, attrs);
        File.SetLastWriteTimeUtc(path, utcTime);
        return path;
    }

    private static async Task WaitForMaintenanceIdleAsync(IMaintenanceService service)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!service.GetStateSnapshot().Progress.IsRunning) return;
            await Task.Delay(30);
        }
        throw new TimeoutException("Timed out waiting for maintenance service.");
    }

    private static async Task WaitForSecurityIdleAsync(ISecurityUpdateService service)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!service.GetStateSnapshot().Progress.IsRunning) return;
            await Task.Delay(30);
        }
        throw new TimeoutException("Timed out waiting for security/update service.");
    }

    private static void CreateDirectoryJunction(string junctionPath, string targetDir)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetDir}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        proc.WaitForExit(5000);
        Assert.Equal(0, proc.ExitCode);
    }

    private sealed class MutableFixtureRecycleBinProvider : IRecycleBinProvider
    {
        public long LiveItemCount { get; private set; }
        public long LiveBytes { get; private set; }
        public string LiveFingerprint { get; private set; }
        public int OpenNativeCalls { get; private set; }
        public int EmptyCalls { get; private set; }
        public uint LastShellFlags { get; private set; }
        public bool ThrowOnQuery { get; set; }

        public MutableFixtureRecycleBinProvider(long itemCount, long bytes, string itemFingerprint = "initial")
        {
            LiveItemCount = itemCount;
            LiveBytes = bytes;
            LiveFingerprint = itemFingerprint;
        }

        public void SetLiveContents(long itemCount, long bytes, string? itemFingerprint = null)
        {
            LiveItemCount = itemCount;
            LiveBytes = bytes;
            if (itemFingerprint is not null) LiveFingerprint = itemFingerprint;
        }

        public RecycleBinPreview QueryPreview()
        {
            if (ThrowOnQuery) throw new InvalidOperationException("Simulated Recycle Bin provider failure.");
            return new RecycleBinPreview(
                Guid.NewGuid().ToString("N")[..12],
                DateTimeOffset.UtcNow,
                LiveItemCount,
                LiveBytes,
                IsAvailable: true,
                UnavailableReason: null,
                IsSnapshotEstimate: true,
                DirectPurgeWithheld: false,
                SnapshotDisclaimer: WindowsRecycleBinProvider.DefaultSnapshotDisclaimer);
        }

        public RecycleBinEmptyResult EmptyRecycleBin()
        {
            EmptyCalls++;
            LastShellFlags = WindowsRecycleBinProvider.RequiredNativeConfirmationFlags;
            LiveItemCount = 0;
            LiveBytes = 0;
            LiveFingerprint = "emptied";
            return new RecycleBinEmptyResult(
                Disposition: RecycleBinEmptyDisposition.Completed,
                HResult: WindowsRecycleBinProvider.HResultOk,
                NativeConfirmationRequired: true,
                ShellFlagsUsed: LastShellFlags,
                PostQuerySucceeded: true,
                PostItemCount: 0,
                PostSizeBytes: 0,
                PostQueryHResult: WindowsRecycleBinProvider.HResultOk,
                Message: "Emptied the live Windows Recycle Bin after native Windows confirmation (exact deleted item count and freed space are unavailable from Windows Shell).");
        }

        public RecycleBinNativeOpenResult OpenNativeRecycleBin()
        {
            OpenNativeCalls++;
            return new RecycleBinNativeOpenResult(
                Opened: true,
                Message: "Opened the native Windows Recycle Bin interface. VERGIL did not delete or empty any items.",
                FollowUpInstructions: "Review live items in Windows Recycle Bin directly.");
        }
    }

    private sealed class FixedDispositionRecycleBinProvider(
        long previewItems,
        long previewBytes,
        RecycleBinEmptyResult emptyResult) : IRecycleBinProvider
    {
        public RecycleBinPreview QueryPreview() =>
            new(
                Guid.NewGuid().ToString("N")[..12],
                DateTimeOffset.UtcNow,
                previewItems,
                previewBytes,
                IsAvailable: true,
                UnavailableReason: null,
                IsSnapshotEstimate: true,
                DirectPurgeWithheld: false,
                SnapshotDisclaimer: WindowsRecycleBinProvider.DefaultSnapshotDisclaimer);

        public RecycleBinEmptyResult EmptyRecycleBin() => emptyResult;

        public RecycleBinNativeOpenResult OpenNativeRecycleBin() =>
            new(true, "Opened the native Windows Recycle Bin interface. VERGIL did not delete or empty any items.");
    }

    private sealed class InertElevatedClient : IElevatedDiagnosticsClient
    {
        public int StartCalls { get; private set; }
        public bool IsElevatedHelperConnected => false;
        public bool EnsureElevatedForDiagnostics(out string? failureReason) { failureReason = "Inert"; return false; }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error)
        {
            StartCalls++;
            payload = null;
            error = "Inert";
            return false;
        }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
        { payload = null; error = "Inert"; return false; }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
        { payload = null; error = "Inert"; return false; }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation)
        {
            StartCalls++;
            return new(PrivilegedOperationStartOutcome.NotStarted, operation, "inert-req", DateTimeOffset.UtcNow, Error: "Inert");
        }
    }

    private sealed class ActiveDefenderStub : IDefenderStatusProvider
    {
        public DefenderStatus GetDefenderStatus() => new(
            DateTimeOffset.UtcNow, DefenderProtectionState.Active, "Active", "Normal",
            true, true, true, true, true, "1.425.0.0", DateTimeOffset.UtcNow, null, null,
            [new RegisteredAntivirusProduct("Windows Defender", true, true, true, SecurityProductIdentityKind.MicrosoftDefender, DefenderStatus.MicrosoftDefenderSecurityCenterGuid)],
            "Stub", false);
    }

    private sealed class ConfigurableWinGetRunner : ISecurityCommandRunner
    {
        private int _upgradeCalls;
        public int UpgradeInvocationCount => Volatile.Read(ref _upgradeCalls);
        public Action<Action<IReadOnlyList<TrackedUpdateProcessIdentity>, bool>>? DuringTracking { get; set; }
        public Func<IReadOnlyList<string>, CommandExecutionOutput>? NextUpgradeOutcome { get; set; }

        public string? ResolveWinGetExecutable() => @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.29.380.0_x64__8wekyb3d8bbwe\winget.exe";
        public string? TryReadInstalledWinGetPackageVersion() => "v1.29.380.0";

        public CommandExecutionOutput RunProcess(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout) =>
            RunProcessWithTracking(executablePath, arguments, timeout, null);

        public CommandExecutionOutput RunProcessWithTracking(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            Action<int, long, DateTimeOffset>? onProcessStarted = null) =>
            RunProcessWithTracking(executablePath, arguments, timeout, onProcessStarted, null);

        public CommandExecutionOutput RunProcessWithTracking(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout,
            Action<int, long, DateTimeOffset>? onProcessStarted, Action<IReadOnlyList<TrackedUpdateProcessIdentity>, bool>? onProcessObservation)
        {
            if (arguments.Count >= 2 && arguments[0] == "upgrade" && arguments[1] == "--disable-interactivity")
            {
                const string table =
                    "Name            Id            Version  Available  Source\n" +
                    "--------------------------------------------------------\n" +
                    "Contoso App A   Contoso.AppA  1.0.0    2.0.0      winget\n" +
                    "Contoso App B   Contoso.AppB  2.0.0    3.0.0      winget\n" +
                    "2 upgrades available.\n";
                return new CommandExecutionOutput(true, 0, table, string.Empty);
            }

            if (arguments.Count >= 2 && arguments[0] == "upgrade" && arguments[1] == "--id")
            {
                Interlocked.Increment(ref _upgradeCalls);
                CommandExecutionOutput res = NextUpgradeOutcome is not null
                    ? NextUpgradeOutcome(arguments)
                    : new CommandExecutionOutput(true, 0, "Successfully installed", string.Empty);
                if (res.Started && res.ProcessId.HasValue && res.ProcessCreationTime100ns.HasValue)
                {
                    onProcessStarted?.Invoke(res.ProcessId.Value, res.ProcessCreationTime100ns.Value, DateTimeOffset.UtcNow);
                    if (onProcessObservation != null) DuringTracking?.Invoke(onProcessObservation);
                }
                return res;
            }

            return new CommandExecutionOutput(true, 0, "v1.29.380.0", string.Empty);
        }
    }

    private sealed class InertProcessWinGetRunner(
        WindowsSecurityCommandRunner realRunner,
        string inertExe,
        string[] inertArgs) : ISecurityCommandRunner
    {
        private int _upgradeCalls;
        public int UpgradeInvocationCount => Volatile.Read(ref _upgradeCalls);

        public string? ResolveWinGetExecutable() => inertExe;
        public string? TryReadInstalledWinGetPackageVersion() => "v1.29.380.0";

        public CommandExecutionOutput RunProcess(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout) =>
            RunProcessWithTracking(executablePath, arguments, timeout, null);

        public CommandExecutionOutput RunProcessWithTracking(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            Action<int, long, DateTimeOffset>? onProcessStarted = null)
        {
            if (arguments.Count >= 2 && arguments[0] == "upgrade" && arguments[1] == "--disable-interactivity")
            {
                const string table =
                    "Name            Id            Version  Available  Source\n" +
                    "--------------------------------------------------------\n" +
                    "Contoso App A   Contoso.AppA  1.0.0    2.0.0      winget\n" +
                    "Contoso App B   Contoso.AppB  2.0.0    3.0.0      winget\n" +
                    "2 upgrades available.\n";
                return new CommandExecutionOutput(true, 0, table, string.Empty);
            }

            if (arguments.Count >= 2 && arguments[0] == "upgrade" && arguments[1] == "--id")
            {
                Interlocked.Increment(ref _upgradeCalls);
                return realRunner.RunProcessWithTracking(inertExe, inertArgs, timeout, onProcessStarted);
            }

            return new CommandExecutionOutput(true, 0, "v1.29.380.0", string.Empty);
        }
    }

    private sealed class StubPackageVersionProvider : IWinGetPackageVersionProvider
    {
        public Func<string, string, string, InstalledPackageVersionObservation>? NextObservation { get; set; }

        public InstalledPackageVersionObservation QueryInstalledVersion(string winGetExecutablePath, string packageId, string source) =>
            NextObservation is not null
                ? NextObservation(winGetExecutablePath, packageId, source)
                : new InstalledPackageVersionObservation(true, true, "1.0.0");
    }

    private sealed class StubProcessInspector : IUpdateProcessInspector
    {
        public UpdateProcessInspectionResult NextResult { get; set; } =
            new(UpdateProcessInspectionStatus.ProcessNotFound, 0);

        public UpdateProcessInspectionResult InspectProcessTree(
            int processId,
            long expectedCreationTime100ns,
            string? expectedExecutableName,
            IReadOnlyList<TrackedUpdateProcessIdentity>? knownDescendants = null) => NextResult;

        public DescendantDiscoveryResult DiscoverActiveDescendants(int rootProcessId, long rootCreationTime100ns) =>
            new(Array.Empty<TrackedUpdateProcessIdentity>());
    }

    private sealed class FixedIdentityResolver(string exePath) : IWinGetIdentityResolver
    {
        public WinGetTrustedIdentityResult ResolveAndVerify() => new(
            true, exePath, "Fixture.AppInstaller_1.0.0.0_x64__8wekyb3d8bbwe",
            WinGetIdentityResolver.ExpectedPackageFamilyName, "v1.0.0.0",
            WinGetSignatureValidationStatus.ValidOfflineOnly, false, "Fixture");
    }

    private sealed class FixedRejectedIdentityResolver(string reason) : IWinGetIdentityResolver
    {
        public WinGetTrustedIdentityResult ResolveAndVerify() => new(
            false, null, null, null, null,
            WinGetSignatureValidationStatus.InvalidOrUntrusted, false, "Rejected", reason);
    }

    private sealed class FakeWinGetPackageSource(
        IReadOnlyList<WinGetRegisteredPackageInfo> packages,
        string programFiles,
        WinGetAliasInspectionResult aliasResult,
        bool exeExists) : IWinGetPackageIdentitySource
    {
        public IReadOnlyList<WinGetRegisteredPackageInfo> GetRegisteredAppInstallerPackages() => packages;
        public string GetProgramFilesDirectory() => programFiles;
        public WinGetAliasInspectionResult InspectUserExecutionAlias() => aliasResult;
        public bool ExecutableExistsWithoutReparsePoint(string path) => exeExists;
    }

    private sealed class FakeSignatureVerifier(WinGetSignatureInspectionResult result) : IWinGetSignatureVerifier
    {
        public WinGetSignatureInspectionResult VerifyExecutableSignature(string executablePath) => result;
    }

    private sealed class FakeDefenderWmiSource : IDefenderWmiDataSource
    {
        public bool ThrowOnDefender { get; set; }
        public bool ThrowOnSecurityCenter { get; set; }
        public DefenderWmiQueryOutcome DefenderOutcome { get; set; } = new(false, false, null, "Unavailable");
        public SecurityCenterQueryOutcome SecurityCenterOutcome { get; set; } = new(true, Array.Empty<RegisteredAntivirusProduct>());

        public SecurityCenterQueryOutcome QuerySecurityCenterProducts()
        {
            if (ThrowOnSecurityCenter) throw new InvalidOperationException("Simulated SecurityCenter2 WMI exception.");
            return SecurityCenterOutcome;
        }

        public DefenderWmiQueryOutcome QueryDefenderComputerStatus()
        {
            if (ThrowOnDefender) throw new InvalidOperationException("Simulated Defender WMI exception.");
            return DefenderOutcome;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestFileDispositionInfo
    {
        [MarshalAs(UnmanagedType.U1)]
        public bool DeleteFile;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle hFile,
        int fileInformationClass,
        ref TestFileDispositionInfo lpFileInformation,
        int dwBufferSize);
}
