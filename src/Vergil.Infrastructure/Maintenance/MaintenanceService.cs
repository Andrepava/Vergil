using System.Diagnostics;
using System.Globalization;
using Vergil.Core.Contracts;
using Vergil.Core.Diagnostics;
using Vergil.Core.Maintenance;
using Vergil.Core.Notifications;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;

namespace Vergil.Infrastructure.Maintenance;

/// <summary>
/// Coordinates strictly allowlisted, previewed, explicitly confirmed Windows maintenance operations:
/// - Standard-user temporary file cleanup (SafeTempCleanupEngine)
/// - Standard-user Recycle Bin preview & emptying (WindowsRecycleBinProvider)
/// - Elevated Windows servicing (DISM /StartComponentCleanup, DISM /RestoreHealth, SFC /scannow)
///   via the authenticated Vergil.Elevated helper with safe Job Object breakaway lifecycle.
/// </summary>
public sealed class MaintenanceService : IMaintenanceService
{
    private const int MaxStoredRecentResults = 50;
    private const int MaxRawOutputExcerptChars = 12_000;

    private readonly IElevatedDiagnosticsClient _elevatedClient;
    private readonly IDiagnosticsService? _diagnosticsService;
    private readonly IPersistenceStore? _persistenceStore;
    private readonly IActivityEventSink? _activitySink;
    private readonly INotificationService? _notificationService;
    private readonly SafeTempCleanupEngine _tempCleanupEngine;
    private readonly IRecycleBinProvider _recycleBinProvider;
    private readonly IPrivilegedMutationAuthorizer? _mutationAuthorizer;

    private readonly object _stateLock = new();
    private readonly Dictionary<string, MaintenanceExecutionResult> _latestByOp = new(StringComparer.Ordinal);
    private readonly List<MaintenanceExecutionResult> _recentResults = new();
    private readonly List<DetachedServicingReconciliationRecord> _unresolvedDetachedOperations = new();

    private MaintenanceProgress _progress = IdleProgress();
    private TempCleanupPreview? _latestTempPreview;
    private IReadOnlyList<TempFileCandidate>? _approvedTempCandidates;
    private IReadOnlyList<string>? _approvedTempRoots;
    private RecycleBinPreview? _latestRecycleBinPreview;
    private bool _disposed;

    public IReadOnlyList<DetachedServicingReconciliationRecord> GetUnresolvedDetachedOperations()
    {
        lock (_stateLock)
        {
            return _unresolvedDetachedOperations.ToList();
        }
    }

    public MaintenanceService(
        IElevatedDiagnosticsClient elevatedClient,
        IDiagnosticsService? diagnosticsService = null,
        IPersistenceStore? persistenceStore = null,
        IActivityEventSink? activitySink = null,
        SafeTempCleanupEngine? tempCleanupEngine = null,
        IRecycleBinProvider? recycleBinProvider = null,
        INotificationService? notificationService = null,
        IPrivilegedMutationAuthorizer? mutationAuthorizer = null)
    {
        _elevatedClient = elevatedClient ?? throw new ArgumentNullException(nameof(elevatedClient));
        _diagnosticsService = diagnosticsService;
        _persistenceStore = persistenceStore;
        _activitySink = activitySink;
        _notificationService = notificationService;
        _tempCleanupEngine = tempCleanupEngine ?? new SafeTempCleanupEngine();
        _recycleBinProvider = recycleBinProvider ?? new WindowsRecycleBinProvider();
        _mutationAuthorizer = mutationAuthorizer;

        HydrateFromPersistence();
    }

    public MaintenanceStateSnapshot GetStateSnapshot()
    {
        IReadOnlyList<MaintenanceRecommendation> recommendations = BuildRecommendationsFromDiagnostics();
        lock (_stateLock)
        {
            return new MaintenanceStateSnapshot(
                Catalog: MaintenanceCatalog.Definitions,
                Progress: _progress,
                LatestTempPreview: _latestTempPreview,
                LatestRecycleBinPreview: _latestRecycleBinPreview,
                Recommendations: recommendations,
                LatestByOperationId: new Dictionary<string, MaintenanceExecutionResult>(_latestByOp, StringComparer.Ordinal),
                RecentResults: _recentResults.ToList());
        }
    }

    public MaintenancePreviewResponse GeneratePreview(string operationId)
    {
        if (string.IsNullOrWhiteSpace(operationId) || !MaintenanceOperationIds.PreviewableOperations.Contains(operationId))
        {
            return new MaintenancePreviewResponse(false, operationId ?? string.Empty, "Preview is only supported for temporary files and Recycle Bin cleanup.");
        }

        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_progress.IsRunning)
            {
                return new MaintenancePreviewResponse(false, operationId, "Wait for the active maintenance operation to finish before refreshing previews.");
            }
        }

        if (operationId == MaintenanceOperationIds.TempFilesCleanup)
        {
            try
            {
                var (preview, candidates, roots) = _tempCleanupEngine.BuildPreview();
                lock (_stateLock)
                {
                    _latestTempPreview = preview;
                    _approvedTempCandidates = candidates;
                    _approvedTempRoots = roots;
                }

                string msg = preview.EligibleFileCount > 0
                    ? $"Preview ready: {preview.EligibleFileCount:N0} eligible file(s) ({FormatBytes(preview.EstimatedRecoverableBytes)} estimated recoverable)."
                    : "Preview complete: no eligible temporary files found for removal.";

                return new MaintenancePreviewResponse(true, operationId, msg, TempPreview: preview);
            }
            catch (Exception ex)
            {
                return new MaintenancePreviewResponse(false, operationId, $"Unable to preview temporary files: {ex.Message}");
            }
        }

        if (operationId == MaintenanceOperationIds.RecycleBinEmpty)
        {
            try
            {
                RecycleBinPreview preview = _recycleBinProvider.QueryPreview();
                lock (_stateLock)
                {
                    _latestRecycleBinPreview = preview;
                }

                string msg = !preview.IsAvailable
                    ? preview.UnavailableReason ?? "Unable to query Recycle Bin."
                    : preview.ItemCount > 0
                        ? $"Recycle Bin preview: {preview.ItemCount:N0} item(s) ({FormatBytes(preview.EstimatedRecoverableBytes)}). Emptying is irreversible."
                        : "Recycle Bin is currently empty (0 items).";

                return new MaintenancePreviewResponse(preview.IsAvailable, operationId, msg, RecycleBinPreview: preview);
            }
            catch (Exception ex)
            {
                return new MaintenancePreviewResponse(false, operationId, $"Unable to preview Recycle Bin: {ex.Message}");
            }
        }

        return new MaintenancePreviewResponse(false, operationId, "Unsupported preview operation.");
    }

    public MaintenanceExecuteResponse ExecuteOperation(MaintenanceExecuteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.OperationId) || !MaintenanceOperationIds.AllAllowed.Contains(request.OperationId))
        {
            return new MaintenanceExecuteResponse(false, request.OperationId ?? string.Empty, "Maintenance operation is not in the VERGIL allowlist.");
        }

        if (!request.Confirmed)
        {
            return new MaintenanceExecuteResponse(false, request.OperationId, "Explicit user confirmation is required before executing any maintenance or repair operation.");
        }

        MaintenanceOperationDefinition? def = MaintenanceCatalog.Find(request.OperationId);
        if (def is null)
        {
            return new MaintenanceExecuteResponse(false, request.OperationId, "Unknown maintenance operation.");
        }

        // Prevent overlapping Windows servicing between Diagnostics and Maintenance.
        if (def.IsServicingOperation && IsDiagnosticServicingActive())
        {
            return new MaintenanceExecuteResponse(false, request.OperationId, "A Windows servicing diagnostic (SFC/DISM) is currently running. Wait for it to finish before starting a servicing maintenance operation.");
        }

        // R-011A-03: Block incompatible servicing operations while any unresolved PendingReconciliation
        // servicing operation remains pending within the current application session.
        if (def.IsServicingOperation)
        {
            lock (_stateLock)
            {
                if (_unresolvedDetachedOperations.Count > 0)
                {
                    DetachedServicingReconciliationRecord activePending = _unresolvedDetachedOperations[^1];
                    return new MaintenanceExecuteResponse(
                        false,
                        request.OperationId,
                        $"A previous Windows servicing operation ('{activePending.OperationId}') is in PendingReconciliation state and may still be running in the background. Additional Windows servicing operations are blocked until completion is verified.");
                }
            }
        }

        // V-13 / R-011A-02: Native host authorization is MANDATORY for every privileged system-modifying
        // maintenance operation (fail closed when authorizer is absent, denies consent, or throws).
        if (def.RequiresElevation)
        {
            if (_mutationAuthorizer is null)
            {
                return new MaintenanceExecuteResponse(
                    false,
                    request.OperationId,
                    "Privileged maintenance operation rejected: mandatory native host authorization gate is unavailable.");
            }

            bool hostConfirmed;
            try
            {
                hostConfirmed = _mutationAuthorizer.ConfirmPrivilegedMutation(
                    def.OperationId,
                    def.DisplayName,
                    def.ExactCommandOrScope,
                    def.Consequences);
            }
            catch (Exception ex)
            {
                return new MaintenanceExecuteResponse(
                    false,
                    request.OperationId,
                    $"Privileged maintenance operation rejected: native host authorization failed ({ex.Message}).");
            }

            if (!hostConfirmed)
            {
                return new MaintenanceExecuteResponse(
                    false,
                    request.OperationId,
                    "Privileged maintenance operation was canceled in the native host confirmation dialog.");
            }
        }

        IReadOnlyList<TempFileCandidate>? tempCandidatesSnapshot = null;
        IReadOnlyList<string>? tempRootsSnapshot = null;
        RecycleBinPreview? rbPreviewSnapshot = null;

        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_progress.IsRunning)
            {
                return new MaintenanceExecuteResponse(false, request.OperationId, "Another maintenance operation is already running.");
            }

            if (request.OperationId == MaintenanceOperationIds.TempFilesCleanup)
            {
                if (_latestTempPreview is null
                    || _approvedTempCandidates is null
                    || _approvedTempRoots is null
                    || string.IsNullOrWhiteSpace(request.PreviewId)
                    || !string.Equals(_latestTempPreview.PreviewId, request.PreviewId, StringComparison.Ordinal))
                {
                    return new MaintenanceExecuteResponse(false, request.OperationId, "Generate and review a fresh temporary files preview before confirming deletion.");
                }

                tempCandidatesSnapshot = _approvedTempCandidates;
                tempRootsSnapshot = _approvedTempRoots;
                // Consume preview so a stale preview cannot be replayed twice.
                _latestTempPreview = null;
                _approvedTempCandidates = null;
                _approvedTempRoots = null;
            }
            else if (request.OperationId == MaintenanceOperationIds.RecycleBinEmpty)
            {
                if (_latestRecycleBinPreview is null
                    || !_latestRecycleBinPreview.IsAvailable
                    || string.IsNullOrWhiteSpace(request.PreviewId)
                    || !string.Equals(_latestRecycleBinPreview.PreviewId, request.PreviewId, StringComparison.Ordinal))
                {
                    return new MaintenanceExecuteResponse(false, request.OperationId, "Preview the Recycle Bin first before confirming permanent emptying.");
                }

                rbPreviewSnapshot = _latestRecycleBinPreview;
                _latestRecycleBinPreview = null;
            }

            _progress = new MaintenanceProgress(
                IsRunning: true,
                ActiveOperationId: def.OperationId,
                ActiveOperationName: def.DisplayName,
                IsServicingOperation: def.IsServicingOperation,
                ProgressPercent: def.IsServicingOperation ? null : 0,
                StatusMessage: $"Starting {def.DisplayName}...",
                StartedAtUtc: DateTimeOffset.UtcNow);
        }

        _ = Task.Run(() => RunOperationAsync(def, tempCandidatesSnapshot, tempRootsSnapshot, rbPreviewSnapshot));
        return new MaintenanceExecuteResponse(true, def.OperationId, $"Started {def.DisplayName}.");
    }

    private async Task RunOperationAsync(
        MaintenanceOperationDefinition def,
        IReadOnlyList<TempFileCandidate>? tempCandidates,
        IReadOnlyList<string>? tempRoots,
        RecycleBinPreview? rbPreview)
    {
        MaintenanceExecutionResult result;
        try
        {
            result = def.OperationId switch
            {
                MaintenanceOperationIds.TempFilesCleanup => ExecuteTempFilesCleanup(def, tempCandidates!, tempRoots!),
                MaintenanceOperationIds.RecycleBinEmpty => ExecuteRecycleBinEmpty(def, rbPreview!),
                MaintenanceOperationIds.DismStartComponentCleanup
                or MaintenanceOperationIds.DismRestoreHealth
                or MaintenanceOperationIds.SfcScanNow => await ExecuteElevatedServicingAsync(def).ConfigureAwait(false),
                _ => CreateResult(def, MaintenanceOperationStatus.Failed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0,
                    false, null, 0, 0, 0, 1, false, "VERGIL Maintenance", "Unsupported operation.", Array.Empty<string>())
            };
        }
        catch (Exception ex)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            result = CreateResult(def, MaintenanceOperationStatus.Failed, now, now, 0,
                def.RequiresElevation, null, 0, 0, 0, 1, false, "VERGIL Maintenance",
                $"Maintenance operation failed unexpectedly: {ex.Message}", [ex.Message]);
        }

        RecordMaintenanceResult(result);

        lock (_stateLock)
        {
            _progress = new MaintenanceProgress(
                IsRunning: false,
                ActiveOperationId: null,
                ActiveOperationName: null,
                IsServicingOperation: false,
                ProgressPercent: result.Status == MaintenanceOperationStatus.Completed ? 100 : null,
                StatusMessage: result.Summary,
                StartedAtUtc: _progress.StartedAtUtc);
        }
    }

    private MaintenanceExecutionResult ExecuteTempFilesCleanup(
        MaintenanceOperationDefinition def,
        IReadOnlyList<TempFileCandidate> approvedCandidates,
        IReadOnlyList<string> canonicalRoots)
    {
        DateTimeOffset started = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();

        if (approvedCandidates.Count == 0)
        {
            sw.Stop();
            return CreateResult(
                def, MaintenanceOperationStatus.Skipped, started, DateTimeOffset.UtcNow, sw.ElapsedMilliseconds,
                usedElevation: false, exitCode: 0, deletedFiles: 0, deletedBytes: 0, skipped: 0, failed: 0,
                restartRecommended: false,
                dataSource: "Standard-User Handle-Validated Cleanup",
                summary: "No eligible temporary files were queued for deletion.",
                details: ["0 files deleted."]);
        }

        TempCleanupDeletionOutcome outcome = _tempCleanupEngine.DeleteApprovedCandidates(
            approvedCandidates,
            canonicalRoots,
            pct => UpdateProgress(pct, $"Validating and deleting approved temporary files ({pct}%)..."));

        sw.Stop();

        MaintenanceOperationStatus status = (outcome.DeletedFileCount, outcome.SkippedCount, outcome.FailedCount) switch
        {
            (> 0, 0, 0) => MaintenanceOperationStatus.Completed,
            (> 0, _, _) => MaintenanceOperationStatus.PartiallyCompleted,
            (0, _, > 0) => MaintenanceOperationStatus.Failed,
            _ => MaintenanceOperationStatus.Skipped
        };

        string summary = $"Deleted {outcome.DeletedFileCount:N0} file(s) ({FormatBytes(outcome.DeletedBytes)}), skipped {outcome.SkippedCount:N0}, failed {outcome.FailedCount:N0}.";

        var details = new List<string>
        {
            $"Allowlisted roots: {string.Join(", ", canonicalRoots)}",
            $"Actual freed space: {FormatBytes(outcome.DeletedBytes)} across {outcome.DeletedFileCount:N0} individually validated file(s)."
        };
        details.AddRange(outcome.Details);

        return CreateResult(
            def, status, started, DateTimeOffset.UtcNow, sw.ElapsedMilliseconds,
            usedElevation: false, exitCode: 0,
            deletedFiles: outcome.DeletedFileCount,
            deletedBytes: outcome.DeletedBytes,
            skipped: outcome.SkippedCount,
            failed: outcome.FailedCount,
            restartRecommended: false,
            dataSource: "Standard-User Handle-Validated Cleanup",
            summary: summary,
            details: details);
    }

    private MaintenanceExecutionResult ExecuteRecycleBinEmpty(
        MaintenanceOperationDefinition def,
        RecycleBinPreview preview)
    {
        DateTimeOffset started = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();

        UpdateProgress(null, "Emptying Windows Recycle Bin via Shell API...");

        var (ok, wasAlreadyEmpty, hr, msg) = _recycleBinProvider.EmptyRecycleBin();
        sw.Stop();

        if (!ok)
        {
            return CreateResult(
                def, MaintenanceOperationStatus.Failed, started, DateTimeOffset.UtcNow, sw.ElapsedMilliseconds,
                usedElevation: false, exitCode: hr,
                deletedFiles: 0, deletedBytes: 0, skipped: 0, failed: 1,
                restartRecommended: false,
                dataSource: "Windows Shell API (SHEmptyRecycleBinW)",
                summary: msg,
                details: [$"HRESULT: 0x{hr:X8}"]);
        }

        if (wasAlreadyEmpty || preview.ItemCount == 0)
        {
            return CreateResult(
                def, MaintenanceOperationStatus.Skipped, started, DateTimeOffset.UtcNow, sw.ElapsedMilliseconds,
                usedElevation: false, exitCode: 0,
                deletedFiles: 0, deletedBytes: 0, skipped: 0, failed: 0,
                restartRecommended: false,
                dataSource: "Windows Shell API (SHEmptyRecycleBinW)",
                summary: "Recycle Bin was already empty.",
                details: ["No items were present to remove."]);
        }

        int itemsDeleted = preview.ItemCount > int.MaxValue ? int.MaxValue : (int)preview.ItemCount;
        return CreateResult(
            def, MaintenanceOperationStatus.Completed, started, DateTimeOffset.UtcNow, sw.ElapsedMilliseconds,
            usedElevation: false, exitCode: 0,
            deletedFiles: itemsDeleted,
            deletedBytes: preview.EstimatedRecoverableBytes,
            skipped: 0, failed: 0,
            restartRecommended: false,
            dataSource: "Windows Shell API (SHEmptyRecycleBinW)",
            summary: $"Permanently emptied Recycle Bin (~{preview.ItemCount:N0} item(s), {FormatBytes(preview.EstimatedRecoverableBytes)}).",
            details: ["Emptied under current standard-user identity via SHEmptyRecycleBinW."]);
    }

    private async Task<MaintenanceExecutionResult> ExecuteElevatedServicingAsync(MaintenanceOperationDefinition def)
    {
        DateTimeOffset started = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();

        string privilegedOp = def.OperationId switch
        {
            MaintenanceOperationIds.DismStartComponentCleanup => PrivilegedOperations.MaintDismStartComponentCleanup,
            MaintenanceOperationIds.DismRestoreHealth => PrivilegedOperations.MaintDismRestoreHealth,
            MaintenanceOperationIds.SfcScanNow => PrivilegedOperations.MaintSfcScanNow,
            _ => throw new InvalidOperationException("Unsupported servicing operation.")
        };

        UpdateProgress(null, $"Requesting operation-scoped administrative elevation for {def.DisplayName}...");

        // V-13 / R-011A-02 / R-011A-03: Always launch a dedicated single-operation-scoped elevated session
        // (never falling back to a read-only session) and handle NotStarted / Started / Indeterminate explicitly.
        PrivilegedOperationStartResult startResult = _elevatedClient.StartScopedMutatingOperation(privilegedOp);

        if (startResult.Outcome == PrivilegedOperationStartOutcome.NotStarted)
        {
            sw.Stop();
            string reason = startResult.Error ?? "Administrative elevation was unavailable, declined, or rejected before operation start.";
            bool isUnavailable = reason.Contains("declined", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("Program Files", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("untrusted", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("blocked", StringComparison.OrdinalIgnoreCase);

            return CreateResult(
                def,
                isUnavailable ? MaintenanceOperationStatus.Unavailable : MaintenanceOperationStatus.Failed,
                started,
                DateTimeOffset.UtcNow,
                sw.ElapsedMilliseconds,
                usedElevation: !isUnavailable,
                exitCode: null,
                0, 0, 0,
                failed: isUnavailable ? 0 : 1,
                restartRecommended: false,
                dataSource: "Vergil.Launcher / Vergil.Elevated",
                summary: reason,
                details: [reason]);
        }

        if (startResult.Outcome == PrivilegedOperationStartOutcome.Indeterminate
            || startResult.Session is null
            || startResult.Payload is null)
        {
            sw.Stop();
            DateTimeOffset indeterminateAt = DateTimeOffset.UtcNow;
            string indeterminateReason = startResult.Error
                ?? "Privileged operation dispatch outcome is indeterminate; the Windows servicing operation may have started and may still be running in the background.";

            lock (_stateLock)
            {
                _unresolvedDetachedOperations.Add(new DetachedServicingReconciliationRecord(
                    OperationId: def.OperationId,
                    PrivilegedOperation: privilegedOp,
                    JobId: startResult.Payload?.JobId,
                    StartedAtUtc: startResult.AttemptedAtUtc,
                    DetachedProcessId: null,
                    CaptureFilePath: null,
                    Reason: indeterminateReason,
                    RequestId: startResult.RequestId,
                    StartupIndeterminate: true));
            }

            return CreateResult(
                def,
                MaintenanceOperationStatus.PendingReconciliation,
                started,
                indeterminateAt,
                sw.ElapsedMilliseconds,
                usedElevation: true,
                exitCode: null,
                0, 0, 0, 0,
                restartRecommended: false,
                dataSource: $"Vergil.Elevated ({def.ExactCommandOrScope})",
                summary: $"Startup outcome is indeterminate (PendingReconciliation): {def.DisplayName} may still be running in the background and was not retried.",
                details:
                [
                    indeterminateReason,
                    $"RequestId: {startResult.RequestId}",
                    "VERGIL did not automatically retry or forcibly terminate any potentially active Windows servicing process.",
                    "Additional Windows servicing operations are blocked in this session until completion is verified in C:\\Windows\\Logs\\DISM\\dism.log or C:\\Windows\\Logs\\CBS\\CBS.log."
                ]);
        }

        ElevatedDiagnosticJobStartPayload job = startResult.Payload;
        UpdateProgress(null, $"Running {def.DisplayName} (Windows servicing — cannot be force-cancelled)...");

        ElevatedDiagnosticJobStatusPayload? finalStatus = null;
        ElevatedDiagnosticJobStatusPayload? lastObservedStatus = null;
        string? pollError = null;

        using (startResult.Session)
        {
            while (true)
            {
                bool polled = startResult.Session.TryPollJob(job.JobId, out ElevatedDiagnosticJobStatusPayload? status, out string? err);

                if (!polled || status is null)
                {
                    pollError = err ?? "IPC connection to Vergil.Elevated ended while Windows servicing was running. Because servicing runs detached, Windows will finish the operation safely in the background.";
                    break;
                }

                lastObservedStatus = status;

                if (status.PendingReconciliation)
                {
                    pollError = "Elevated worker is shutting down while detached Windows servicing remains active. Completion is pending reconciliation.";
                    break;
                }

                if (status.IsCompleted)
                {
                    finalStatus = status;
                    break;
                }

                UpdateProgress(
                    status.ProgressPercent,
                    status.ProgressPercent.HasValue
                        ? $"Running {def.DisplayName} ({status.ProgressPercent.Value}%) — Windows servicing continues safely if VERGIL closes."
                        : $"Running {def.DisplayName} — Windows servicing in progress (indeterminate)...");

                await Task.Delay(750).ConfigureAwait(false);
            }
        }

        sw.Stop();
        DateTimeOffset completedAt = DateTimeOffset.UtcNow;

        // V-15: Never report Completed when worker disconnected or exited while detached servicing was in flight.
        if (finalStatus is null)
        {
            int? observedDetachedPid = lastObservedStatus?.DetachedProcessId ?? job.DetachedProcessId;
            bool confirmedDetachedLaunch = observedDetachedPid.HasValue || job.DetachedProcessStarted;
            string unresolvedReason = pollError ?? "IPC disconnected while detached Windows servicing was running.";
            lock (_stateLock)
            {
                _unresolvedDetachedOperations.Add(new DetachedServicingReconciliationRecord(
                    OperationId: def.OperationId,
                    PrivilegedOperation: privilegedOp,
                    JobId: job.JobId,
                    StartedAtUtc: started,
                    DetachedProcessId: observedDetachedPid,
                    CaptureFilePath: lastObservedStatus?.CaptureFilePath,
                    Reason: unresolvedReason,
                    RequestId: startResult.RequestId,
                    StartupIndeterminate: !confirmedDetachedLaunch));
            }

            var details = new List<string>
            {
                confirmedDetachedLaunch
                    ? "The Windows servicing process was confirmed launched detached from VERGIL's Job Object and was NOT forcibly terminated."
                    : "The servicing job was accepted by Vergil.Elevated, but the connection ended before detached process creation could be confirmed; no servicing process was forcibly terminated.",
                "Outcome is PendingReconciliation (not Completed) because the elevated worker exited or disconnected before exit status could be observed.",
                $"RequestId: {startResult.RequestId}; JobId: {job.JobId}",
                "Inspect C:\\Windows\\Logs\\DISM\\dism.log or C:\\Windows\\Logs\\CBS\\CBS.log to verify final completion."
            };
            if (observedDetachedPid is int detachedPid)
            {
                details.Add($"Detached servicing PID: {detachedPid}.");
            }

            return CreateResult(
                def, MaintenanceOperationStatus.PendingReconciliation, started, completedAt, sw.ElapsedMilliseconds,
                usedElevation: true, exitCode: null, 0, 0, 0, 0, false,
                dataSource: $"Vergil.Elevated ({def.ExactCommandOrScope})",
                summary: unresolvedReason,
                details: details);
        }

        string combinedOutput = CombineOutput(finalStatus.StdOut, finalStatus.StdErr);
        if (!string.IsNullOrWhiteSpace(finalStatus.Error) && finalStatus.ExitCode is null)
        {
            return CreateResult(
                def, MaintenanceOperationStatus.Failed, started, completedAt, sw.ElapsedMilliseconds,
                usedElevation: true, exitCode: null, 0, 0, 0, 1, false,
                dataSource: $"Vergil.Elevated ({def.ExactCommandOrScope})",
                summary: finalStatus.Error,
                details: [finalStatus.Error],
                rawOutput: combinedOutput);
        }

        int exitCode = finalStatus.ExitCode ?? -1;
        ClassifiedMaintenanceOutput classified = def.OperationId switch
        {
            MaintenanceOperationIds.DismStartComponentCleanup =>
                MaintenanceOutputClassifier.ClassifyDismStartComponentCleanup(exitCode, finalStatus.StdOut, finalStatus.StdErr),
            MaintenanceOperationIds.DismRestoreHealth =>
                MaintenanceOutputClassifier.ClassifyDismRestoreHealth(exitCode, finalStatus.StdOut, finalStatus.StdErr),
            MaintenanceOperationIds.SfcScanNow =>
                MaintenanceOutputClassifier.ClassifySfcScanNow(exitCode, finalStatus.StdOut, finalStatus.StdErr),
            _ => new ClassifiedMaintenanceOutput(MaintenanceOperationStatus.Inconclusive, false, "Unclassified servicing output.", Array.Empty<string>())
        };

        return CreateResult(
            def, classified.Status, started, completedAt, sw.ElapsedMilliseconds,
            usedElevation: true, exitCode: exitCode,
            deletedFiles: 0, deletedBytes: 0, skipped: 0,
            failed: classified.Status == MaintenanceOperationStatus.Failed ? 1 : 0,
            restartRecommended: classified.RestartRecommended,
            dataSource: $"Vergil.Elevated ({def.ExactCommandOrScope})",
            summary: classified.Summary,
            details: classified.Details,
            rawOutput: combinedOutput);
    }

    private IReadOnlyList<MaintenanceRecommendation> BuildRecommendationsFromDiagnostics()
    {
        if (_diagnosticsService is null)
        {
            return Array.Empty<MaintenanceRecommendation>();
        }

        var recs = new List<MaintenanceRecommendation>();
        try
        {
            IReadOnlyDictionary<string, DiagnosticCheckResult> latest = _diagnosticsService.GetStateSnapshot().LatestByCheckId;

            if (latest.TryGetValue(DiagnosticCheckIds.IntegrityDismAnalyzeStore, out var dismAnalyze)
                && dismAnalyze.Status == DiagnosticCheckStatus.FindingsDetected)
            {
                recs.Add(new MaintenanceRecommendation(
                    MaintenanceOperationIds.DismStartComponentCleanup,
                    "Component Store Cleanup recommended by DISM analysis",
                    "Your last DISM /AnalyzeComponentStore check reported reclaimable WinSxS packages. Review and confirm manually if you wish to run /StartComponentCleanup.",
                    dismAnalyze.CheckId,
                    dismAnalyze.CompletedAtUtc));
            }

            DiagnosticCheckResult? dismHealthFinding = null;
            if (latest.TryGetValue(DiagnosticCheckIds.IntegrityDismScanHealth, out var scanHealth)
                && scanHealth.Status == DiagnosticCheckStatus.FindingsDetected)
            {
                dismHealthFinding = scanHealth;
            }
            else if (latest.TryGetValue(DiagnosticCheckIds.IntegrityDismCheckHealth, out var checkHealth)
                && checkHealth.Status == DiagnosticCheckStatus.FindingsDetected)
            {
                dismHealthFinding = checkHealth;
            }

            if (dismHealthFinding is not null)
            {
                recs.Add(new MaintenanceRecommendation(
                    MaintenanceOperationIds.DismRestoreHealth,
                    "Windows Image Repair recommended by DISM health check",
                    "Your last DISM integrity check detected component store corruption. Review Windows Update disclosure and confirm manually before running DISM /RestoreHealth.",
                    dismHealthFinding.CheckId,
                    dismHealthFinding.CompletedAtUtc));
            }

            if (latest.TryGetValue(DiagnosticCheckIds.IntegritySfcVerifyOnly, out var sfcVerify)
                && sfcVerify.Status == DiagnosticCheckStatus.FindingsDetected)
            {
                recs.Add(new MaintenanceRecommendation(
                    MaintenanceOperationIds.SfcScanNow,
                    "System File Repair recommended by SFC /verifyonly",
                    "Your last SFC /verifyonly diagnostic reported integrity violations in protected Windows files. Review and confirm manually if you wish to run SFC /scannow.",
                    sfcVerify.CheckId,
                    sfcVerify.CompletedAtUtc));
            }

            if (latest.TryGetValue(DiagnosticCheckIds.StorageCapacityAndFs, out var cap)
                && cap.Status == DiagnosticCheckStatus.FindingsDetected)
            {
                recs.Add(new MaintenanceRecommendation(
                    MaintenanceOperationIds.TempFilesCleanup,
                    "Temporary files preview suggested due to low volume free space",
                    "Your last Storage capacity diagnostic detected low free space. Preview temporary files and Recycle Bin to inspect safely recoverable space.",
                    cap.CheckId,
                    cap.CompletedAtUtc));
            }
        }
        catch
        {
            // Advisory only.
        }

        return recs;
    }

    private bool IsDiagnosticServicingActive()
    {
        try
        {
            DiagnosticRunProgress? diagProgress = _diagnosticsService?.GetStateSnapshot().Progress;
            return diagProgress is { IsRunning: true, ActiveCheckIsServicing: true };
        }
        catch
        {
            return false;
        }
    }

    private void UpdateProgress(int? percent, string message)
    {
        lock (_stateLock)
        {
            _progress = _progress with
            {
                ProgressPercent = percent,
                StatusMessage = message
            };
        }
    }

    private void RecordMaintenanceResult(MaintenanceExecutionResult result)
    {
        lock (_stateLock)
        {
            _latestByOp[result.OperationId] = result;
            _recentResults.Insert(0, result);
            if (_recentResults.Count > MaxStoredRecentResults)
            {
                _recentResults.RemoveRange(MaxStoredRecentResults, _recentResults.Count - MaxStoredRecentResults);
            }
        }

        try
        {
            _persistenceStore?.RecordMaintenanceResult(result);
        }
        catch
        {
            // Persistence failure must never interrupt maintenance reporting.
        }

        NotificationSeverity notifSeverity = result.Status switch
        {
            MaintenanceOperationStatus.Failed => NotificationSeverity.Critical,
            MaintenanceOperationStatus.PartiallyCompleted
            or MaintenanceOperationStatus.Inconclusive
            or MaintenanceOperationStatus.PendingReconciliation => NotificationSeverity.Warning,
            _ => NotificationSeverity.Info
        };
        _notificationService?.NotifyOperationCompleted(
            notificationKey: $"maintenance:{result.OperationId}",
            titleKey: "notif.op.maintenance.title",
            messageKey: "notif.op.maintenance.completed",
            parameters: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["operation"] = result.DisplayName,
                ["status"] = result.Status.ToString()
            },
            fallbackTitle: $"Maintenance finished: {result.DisplayName}",
            fallbackMessage: result.Summary,
            severity: notifSeverity,
            recordActivity: false);

        ActivitySeverity severity = result.Status switch
        {
            MaintenanceOperationStatus.Failed => ActivitySeverity.Critical,
            MaintenanceOperationStatus.PartiallyCompleted
            or MaintenanceOperationStatus.Inconclusive
            or MaintenanceOperationStatus.PendingReconciliation => ActivitySeverity.Warning,
            _ => ActivitySeverity.Info
        };

        ActivityResult actResult = result.Status switch
        {
            MaintenanceOperationStatus.Completed => ActivityResult.Success,
            MaintenanceOperationStatus.PartiallyCompleted
            or MaintenanceOperationStatus.Inconclusive
            or MaintenanceOperationStatus.PendingReconciliation => ActivityResult.Warning,
            MaintenanceOperationStatus.Failed => ActivityResult.Failed,
            _ => ActivityResult.Info
        };

        string eventType = result.Status switch
        {
            MaintenanceOperationStatus.Completed => "maintenance:completed",
            MaintenanceOperationStatus.PartiallyCompleted => "maintenance:partial",
            MaintenanceOperationStatus.Skipped => "maintenance:skipped",
            MaintenanceOperationStatus.Failed => "maintenance:failed",
            MaintenanceOperationStatus.PendingReconciliation => "maintenance:pendingReconciliation",
            _ => "maintenance:finished"
        };

        try
        {
            _activitySink?.RecordEvent(new ActivityEventCreateRequest(
                ActivityCategory.Maintenance,
                severity,
                eventType,
                $"{result.DisplayName}: {result.Status}",
                result.Summary,
                actResult,
                $"Op={result.OperationId}; DeletedFiles={result.DeletedFileCount}; DeletedBytes={result.DeletedBytes}; Skipped={result.SkippedCount}; Failed={result.FailedCount}; ExitCode={result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}"));
        }
        catch { }
    }

    private void HydrateFromPersistence()
    {
        if (_persistenceStore is null) return;
        try
        {
            IReadOnlyList<MaintenanceExecutionResult> persisted = _persistenceStore.QueryRecentMaintenanceResults(MaxStoredRecentResults);
            lock (_stateLock)
            {
                _recentResults.Clear();
                _latestByOp.Clear();
                foreach (MaintenanceExecutionResult item in persisted)
                {
                    _recentResults.Add(item);
                    if (!_latestByOp.ContainsKey(item.OperationId))
                    {
                        _latestByOp[item.OperationId] = item;
                    }
                }
            }
        }
        catch { }
    }

    private static MaintenanceExecutionResult CreateResult(
        MaintenanceOperationDefinition def,
        MaintenanceOperationStatus status,
        DateTimeOffset started,
        DateTimeOffset completed,
        long durationMs,
        bool usedElevation,
        int? exitCode,
        int deletedFiles,
        long deletedBytes,
        int skipped,
        int failed,
        bool restartRecommended,
        string dataSource,
        string summary,
        IReadOnlyList<string> details,
        string? rawOutput = null)
    {
        string? excerpt = null;
        if (!string.IsNullOrWhiteSpace(rawOutput))
        {
            string normalized = DiagnosticOutputClassifier.NormalizeConsoleOutput(rawOutput);
            excerpt = normalized.Length > MaxRawOutputExcerptChars
                ? normalized[..MaxRawOutputExcerptChars] + "\n...[truncated]"
                : normalized;
        }

        return new MaintenanceExecutionResult(
            Id: 0,
            OperationId: def.OperationId,
            Category: def.Category,
            DisplayName: def.DisplayName,
            Status: status,
            StartedAtUtc: started,
            CompletedAtUtc: completed,
            DurationMs: durationMs,
            UsedElevation: usedElevation,
            ExitCode: exitCode,
            DeletedFileCount: deletedFiles,
            DeletedBytes: deletedBytes,
            SkippedCount: skipped,
            FailedCount: failed,
            RestartRecommended: restartRecommended,
            DataSource: dataSource,
            Summary: summary,
            Details: details,
            RawOutputExcerpt: excerpt);
    }

    private static string CombineOutput(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(b)) return a ?? string.Empty;
        if (string.IsNullOrWhiteSpace(a)) return b;
        return a.TrimEnd() + "\n" + b.TrimStart();
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:F1} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F1} MB";
        return $"{mb / 1024.0:F2} GB";
    }

    private static MaintenanceProgress IdleProgress() => new(
        IsRunning: false,
        ActiveOperationId: null,
        ActiveOperationName: null,
        IsServicingOperation: false,
        ProgressPercent: null,
        StatusMessage: "Ready. Select an operation to preview or review before confirming.",
        StartedAtUtc: null);

    public void Dispose()
    {
        lock (_stateLock)
        {
            _disposed = true;
        }
    }
}
