using System.Diagnostics;
using System.Globalization;
using System.IO;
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
    private readonly IServicingOperationCoordinator _servicingCoordinator;
    private readonly IServicingProcessInspector _processInspector;
    private readonly IServicingReconciliationEvidenceProvider? _evidenceProvider;
    private readonly bool _requireDurableServicingPersistence;
    private readonly Action<string>? _servicingPhaseHook;

    private readonly object _stateLock = new();
    private readonly object _reconciliationSync = new();
    private readonly Dictionary<string, MaintenanceExecutionResult> _latestByOp = new(StringComparer.Ordinal);
    private readonly List<MaintenanceExecutionResult> _recentResults = new();
    private readonly List<DetachedServicingReconciliationRecord> _unresolvedDetachedOperations = new();
    private readonly HashSet<string> _activeOperationInstanceIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _recordedTerminalHistoryInstanceIds = new(StringComparer.Ordinal);

    internal IServicingReconciliationEvidenceProvider? EvidenceProvider => _evidenceProvider;

    private MaintenanceProgress _progress = IdleProgress();
    private TempCleanupPreview? _latestTempPreview;
    private IReadOnlyList<TempFileCandidate>? _approvedTempCandidates;
    private IReadOnlyList<string>? _approvedTempRoots;
    private RecycleBinPreview? _latestRecycleBinPreview;
    private bool _disposed;
    private volatile bool _exitRequested;
    private Task _acceptedOperation = Task.CompletedTask;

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
        IPrivilegedMutationAuthorizer? mutationAuthorizer = null,
        IServicingOperationCoordinator? servicingCoordinator = null,
        IServicingProcessInspector? processInspector = null,
        IServicingReconciliationEvidenceProvider? evidenceProvider = null,
        bool requireDurableServicingPersistence = false)
        : this(
            elevatedClient,
            diagnosticsService,
            persistenceStore,
            activitySink,
            tempCleanupEngine,
            recycleBinProvider,
            notificationService,
            mutationAuthorizer,
            servicingCoordinator,
            processInspector,
            evidenceProvider,
            requireDurableServicingPersistence,
            servicingPhaseHook: null)
    {
    }

    internal MaintenanceService(
        IElevatedDiagnosticsClient elevatedClient,
        IDiagnosticsService? diagnosticsService,
        IPersistenceStore? persistenceStore,
        IActivityEventSink? activitySink,
        SafeTempCleanupEngine? tempCleanupEngine,
        IRecycleBinProvider? recycleBinProvider,
        INotificationService? notificationService,
        IPrivilegedMutationAuthorizer? mutationAuthorizer,
        IServicingOperationCoordinator? servicingCoordinator,
        IServicingProcessInspector? processInspector,
        IServicingReconciliationEvidenceProvider? evidenceProvider,
        bool requireDurableServicingPersistence,
        Action<string>? servicingPhaseHook)
    {
        _elevatedClient = elevatedClient ?? throw new ArgumentNullException(nameof(elevatedClient));
        _diagnosticsService = diagnosticsService;
        _persistenceStore = persistenceStore;
        _activitySink = activitySink;
        _notificationService = notificationService;
        _tempCleanupEngine = tempCleanupEngine ?? new SafeTempCleanupEngine();
        _recycleBinProvider = recycleBinProvider ?? new WindowsRecycleBinProvider();
        _mutationAuthorizer = mutationAuthorizer;
        _servicingCoordinator = servicingCoordinator ?? new ServicingOperationCoordinator(persistenceStore);
        _processInspector = processInspector ?? new WindowsServicingProcessInspector();
        _evidenceProvider = evidenceProvider;
        _requireDurableServicingPersistence = requireDurableServicingPersistence || persistenceStore is not null;
        _servicingPhaseHook = servicingPhaseHook;

        _servicingCoordinator.RegisterInMemoryUnresolvedCheck(GetUnresolvedDetachedOperations);
        HydrateFromPersistence();
        // R-011B-01: Startup reconciliation MUST NEVER trigger interactive UAC prompts.
        ReconcileDurableServicingOperations(allowInteractiveElevation: false);
    }

    public MaintenanceReconcileResponse ReconcileServicingOperations(bool allowInteractiveElevation = true)
    {
        int beforeCount = GetUnresolvedDetachedOperations().Count;
        ReconcileDurableServicingOperations(allowInteractiveElevation);
        int afterCount = GetUnresolvedDetachedOperations().Count;
        int resolved = Math.Max(0, beforeCount - afterCount);

        string message = afterCount == 0
            ? (resolved > 0
                ? $"Reconciled and verified {resolved} previously unresolved Windows servicing operation(s). Servicing is now available."
                : "No unresolved Windows servicing operations remain.")
            : $"{afterCount} Windows servicing operation(s) remain unresolved (PendingReconciliation or actively running). Incompatible servicing remains blocked until trustworthy terminal evidence is verified.";

        return new MaintenanceReconcileResponse(
            Attempted: true,
            RemainingUnresolvedCount: afterCount,
            ResolvedCount: resolved,
            Message: message);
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
                RecentResults: _recentResults.ToList(),
                UnresolvedServicingOperations: _unresolvedDetachedOperations.ToList());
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
                    ? $"Preview ready: {preview.EligibleFileCount:N0} candidate temporary file(s) ({FormatBytes(preview.EstimatedRecoverableBytes)} estimated). Select the specific files you want permanently removed before confirming."
                    : "Preview complete: no candidate temporary files found for removal.";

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
                    ? preview.UnavailableReason ?? "Unable to query Recycle Bin statistics."
                    : preview.ItemCount > 0
                        ? $"Informational Recycle Bin estimate: {preview.ItemCount:N0} item(s) ({FormatBytes(preview.EstimatedRecoverableBytes)}) at preview time. Contents may change before execution; confirming requests a fresh native Windows Shell confirmation to permanently empty the live Recycle Bin."
                        : "Informational Recycle Bin estimate: 0 items observed at preview time. Contents may have changed since preview; confirming requests a fresh native Windows Shell confirmation to permanently empty the live Recycle Bin.";

                return new MaintenancePreviewResponse(preview.IsAvailable, operationId, msg, RecycleBinPreview: preview);
            }
            catch (Exception ex)
            {
                lock (_stateLock)
                {
                    _latestRecycleBinPreview = new RecycleBinPreview(
                        PreviewId: Guid.NewGuid().ToString("N")[..12],
                        CreatedAtUtc: DateTimeOffset.UtcNow,
                        ItemCount: 0,
                        EstimatedRecoverableBytes: 0,
                        IsAvailable: false,
                        UnavailableReason: $"Unable to query Recycle Bin statistics: {ex.Message}",
                        IsSnapshotEstimate: true,
                        DirectPurgeWithheld: false,
                        SnapshotDisclaimer: WindowsRecycleBinProvider.DefaultSnapshotDisclaimer);
                }
                return new MaintenancePreviewResponse(false, operationId, $"Unable to preview Recycle Bin: {ex.Message}", RecycleBinPreview: _latestRecycleBinPreview);
            }
        }

        return new MaintenancePreviewResponse(false, operationId, "Unsupported preview operation.");
    }

    public MaintenanceExecuteResponse ExecuteOperation(MaintenanceExecuteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_exitRequested)
        {
            return new MaintenanceExecuteResponse(false, request.OperationId, "Maintenance is shutting down.");
        }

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

        // Prevent overlapping Windows servicing between Diagnostics and Maintenance, and check durable unresolved safety records.
        if (def.IsServicingOperation)
        {
            if (IsDiagnosticServicingActive())
            {
                return new MaintenanceExecuteResponse(false, request.OperationId, "A Windows servicing diagnostic (SFC/DISM) is currently running. Wait for it to finish before starting a servicing maintenance operation.");
            }

            if (_servicingCoordinator.HasBlockingCondition(out string? preBlockReason))
            {
                return new MaintenanceExecuteResponse(
                    false,
                    request.OperationId,
                    preBlockReason ?? "Another Windows servicing operation is active or in PendingReconciliation state.");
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

        IDisposable? servicingLease = null;
        DurableServicingOperationRecord? durableIntent = null;
        if (def.IsServicingOperation)
        {
            // Concurrency-safe atomic check & reservation AFTER native confirmation (protects against concurrent requests!).
            if (!_servicingCoordinator.TryReserveServicing("maintenance", def.OperationId, out servicingLease, out string? reserveBlockReason))
            {
                return new MaintenanceExecuteResponse(
                    false,
                    request.OperationId,
                    reserveBlockReason ?? "Another Windows servicing operation is already reserved, running, or pending reconciliation.");
            }

            if (IsDiagnosticServicingActive())
            {
                servicingLease?.Dispose();
                return new MaintenanceExecuteResponse(false, request.OperationId, "A Windows servicing diagnostic (SFC/DISM) is currently running. Wait for it to finish before starting a servicing maintenance operation.");
            }

            // V-15: Persist durable servicing operation intent BEFORE dispatching any mutating servicing request!
            string privilegedOp = MapPrivilegedOperation(def.OperationId);
            string expectedExe = ResolveExpectedServicingExecutableName(privilegedOp);
            DateTimeOffset intentNow = DateTimeOffset.UtcNow;
            durableIntent = new DurableServicingOperationRecord(
                OperationInstanceId: Guid.NewGuid().ToString("N"),
                RequestId: Guid.NewGuid().ToString("N"),
                OperationId: def.OperationId,
                PrivilegedOperation: privilegedOp,
                DisplayName: def.DisplayName,
                CreatedAtUtc: intentNow,
                DispatchedAtUtc: null,
                UpdatedAtUtc: intentNow,
                JobId: null,
                ProcessId: null,
                ProcessCreationTime100ns: null,
                ProcessCreationTimeUtc: null,
                ExpectedExecutableName: expectedExe,
                CaptureFileReference: null,
                CaptureFileVolumeSerial: null,
                CaptureFileIndex: null,
                ReconciliationState: ServicingReconciliationState.IntentPersisted,
                IsResolved: false,
                TerminalStatus: null,
                ExitCode: null,
                TerminalEvidence: null,
                Reason: "Servicing intent persisted durably prior to dispatch.");

            // R-011B-02: Mark instance active BEFORE persisting IntentPersisted so concurrent reconciliation
            // can never race with active dispatch and prematurely mark it ConfirmedNotStarted.
            lock (_stateLock)
            {
                _activeOperationInstanceIds.Add(durableIntent.OperationInstanceId);
            }

            if (_requireDurableServicingPersistence)
            {
                if (_persistenceStore is null)
                {
                    RemoveActiveInstanceId(durableIntent.OperationInstanceId);
                    servicingLease?.Dispose();
                    return new MaintenanceExecuteResponse(
                        false,
                        request.OperationId,
                        "Windows servicing mutation rejected: durable persistence store is unavailable; operation intent could not be recorded.");
                }

                PersistenceWriteResult intentPersist = _persistenceStore.SaveServicingOperationDurable(durableIntent);
                if (!intentPersist.Succeeded)
                {
                    RemoveActiveInstanceId(durableIntent.OperationInstanceId);
                    servicingLease?.Dispose();
                    string err = intentPersist.Error ?? "Durable servicing intent could not be persisted to SQLite.";
                    RecordMaintenanceResult(CreateResult(
                        def,
                        MaintenanceOperationStatus.Failed,
                        intentNow,
                        DateTimeOffset.UtcNow,
                        0,
                        usedElevation: false,
                        exitCode: null,
                        0, 0, 0,
                        failed: 1,
                        restartRecommended: false,
                        dataSource: "VERGIL Durable Persistence Guard",
                        summary: $"Blocked before dispatch: failed to durably persist servicing operation intent ({err}).",
                        details:
                        [
                            err,
                            "Because operation intent could not be durably recorded, VERGIL refused to dispatch the elevated servicing mutation."
                        ],
                        reconciliationState: ServicingReconciliationState.ConfirmedNotStarted));

                    return new MaintenanceExecuteResponse(
                        false,
                        request.OperationId,
                        $"Windows servicing mutation blocked before dispatch: unable to persist durable operation intent ({err}).");
                }
            }
        }

        IReadOnlyList<TempFileCandidate>? tempCandidatesSnapshot = null;
        IReadOnlyList<string>? tempRootsSnapshot = null;
        RecycleBinPreview? rbPreviewSnapshot = null;

        try
        {
            lock (_stateLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_exitRequested || _progress.IsRunning)
                {
                    if (durableIntent is not null)
                    {
                        TryMarkConfirmedNotStarted(durableIntent, "Another maintenance operation started concurrently before dispatch.");
                        _activeOperationInstanceIds.Remove(durableIntent.OperationInstanceId);
                    }
                    servicingLease?.Dispose();
                    return new MaintenanceExecuteResponse(false, request.OperationId, _exitRequested
                        ? "Maintenance is shutting down." : "Another maintenance operation is already running.");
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

                    if (request.SelectedCandidateIds is null || request.SelectedCandidateIds.Count == 0)
                    {
                        return new MaintenanceExecuteResponse(false, request.OperationId, "Select at least one previewed temporary-file candidate before confirming deletion.");
                    }

                    if (request.SelectedCandidateIds.Count > SafeTempCleanupEngine.MaxReviewableCandidatesPerRun)
                    {
                        return new MaintenanceExecuteResponse(false, request.OperationId, $"Selected candidate count exceeds the maximum of {SafeTempCleanupEngine.MaxReviewableCandidatesPerRun} files per run.");
                    }

                    var approvedById = _approvedTempCandidates.ToDictionary(c => c.CandidateId, StringComparer.OrdinalIgnoreCase);
                    var selectedList = new List<TempFileCandidate>(request.SelectedCandidateIds.Count);
                    var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (string rawId in request.SelectedCandidateIds)
                    {
                        if (!SafeTempCleanupEngine.IsValidCandidateId(rawId))
                        {
                            return new MaintenanceExecuteResponse(
                                false,
                                request.OperationId,
                                "Temporary-file cleanup rejected: invalid candidate identifier (arbitrary paths and malformed identifiers are never accepted).");
                        }

                        if (!approvedById.TryGetValue(rawId, out TempFileCandidate? approvedCand))
                        {
                            return new MaintenanceExecuteResponse(
                                false,
                                request.OperationId,
                                $"Temporary-file cleanup rejected: candidate '{rawId}' does not match the current reviewed preview.");
                        }

                        if (!seenIds.Add(approvedCand.CandidateId))
                            return new(false, request.OperationId, "Temporary-file cleanup rejected: duplicate candidate identifier.");
                        selectedList.Add(approvedCand);
                    }

                    tempCandidatesSnapshot = selectedList;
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
                        return new MaintenanceExecuteResponse(false, request.OperationId, "Review a fresh Recycle Bin estimate preview before confirming live Recycle Bin emptying.");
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
                _acceptedOperation = Task.Run(() => RunOperationAsync(def, tempCandidatesSnapshot, tempRootsSnapshot, rbPreviewSnapshot, durableIntent, servicingLease));
            }
        }
        catch
        {
            if (durableIntent is not null)
            {
                TryMarkConfirmedNotStarted(durableIntent, "Maintenance service rejected execution before dispatch.");
                RemoveActiveInstanceId(durableIntent.OperationInstanceId);
            }
            servicingLease?.Dispose();
            throw;
        }

        return new MaintenanceExecuteResponse(true, def.OperationId, $"Started {def.DisplayName}.");
    }

    private async Task RunOperationAsync(
        MaintenanceOperationDefinition def,
        IReadOnlyList<TempFileCandidate>? tempCandidates,
        IReadOnlyList<string>? tempRoots,
        RecycleBinPreview? rbPreview,
        DurableServicingOperationRecord? durableIntent,
        IDisposable? servicingLease)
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
                or MaintenanceOperationIds.SfcScanNow => await ExecuteElevatedServicingAsync(def, durableIntent!).ConfigureAwait(false),
                _ => CreateResult(def, MaintenanceOperationStatus.Failed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0,
                    false, null, 0, 0, 0, 1, false, "VERGIL Maintenance", "Unsupported operation.", Array.Empty<string>())
            };
        }
        catch (Exception ex)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (durableIntent is not null)
            {
                // R-011B-02: Unexpected exception during servicing execution must NEVER release incompatible-operation
                // protection; retain PendingReconciliation conservatively.
                string reason = $"Unexpected error during Windows servicing execution ({ex.Message}); retaining PendingReconciliation.";
                _ = TryCommitDurableServicingTransition(durableIntent with
                {
                    UpdatedAtUtc = now,
                    ReconciliationState = ServicingReconciliationState.PendingReconciliation,
                    IsResolved = false,
                    Reason = reason
                });
                UpsertInMemoryUnresolved(new DetachedServicingReconciliationRecord(
                    OperationId: def.OperationId,
                    PrivilegedOperation: durableIntent.PrivilegedOperation,
                    JobId: durableIntent.JobId,
                    StartedAtUtc: durableIntent.DispatchedAtUtc ?? durableIntent.CreatedAtUtc,
                    DetachedProcessId: durableIntent.ProcessId,
                    CaptureFilePath: durableIntent.CaptureFileReference,
                    Reason: reason,
                    RequestId: durableIntent.RequestId,
                    StartupIndeterminate: true,
                    ProcessCreationTimeUtc: durableIntent.ProcessCreationTimeUtc,
                    OperationInstanceId: durableIntent.OperationInstanceId,
                    ProcessCreationTime100ns: durableIntent.ProcessCreationTime100ns,
                    ReconciliationState: ServicingReconciliationState.PendingReconciliation));
                result = CreateResult(def, MaintenanceOperationStatus.PendingReconciliation, now, now, 0,
                    true, null, 0, 0, 0, 0, false, "VERGIL Maintenance",
                    reason, [ex.Message], reconciliationState: ServicingReconciliationState.PendingReconciliation);
            }
            else
            {
                result = CreateResult(def, MaintenanceOperationStatus.Failed, now, now, 0,
                    def.RequiresElevation, null, 0, 0, 0, 1, false, "VERGIL Maintenance",
                    $"Maintenance operation failed unexpectedly: {ex.Message}", [ex.Message]);
            }
        }
        finally
        {
            if (durableIntent is not null)
            {
                RemoveActiveInstanceId(durableIntent.OperationInstanceId);
            }
            servicingLease?.Dispose();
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
                summary: "No selected temporary files were queued for deletion.",
                details: ["0 files deleted."]);
        }

        TempCleanupDeletionOutcome outcome = _tempCleanupEngine.DeleteApprovedCandidates(
            approvedCandidates,
            canonicalRoots,
            pct => UpdateProgress(pct, $"Revalidating and deleting selected temporary files ({pct}%)..."));

        sw.Stop();

        MaintenanceOperationStatus status = (outcome.DeletedFileCount, outcome.SkippedCount, outcome.FailedCount) switch
        {
            (> 0, 0, 0) => MaintenanceOperationStatus.Completed,
            (> 0, _, _) => MaintenanceOperationStatus.PartiallyCompleted,
            (0, _, > 0) => MaintenanceOperationStatus.Failed,
            _ => MaintenanceOperationStatus.Skipped
        };

        string summary = $"Deleted {outcome.DeletedFileCount:N0} selected file(s) ({FormatBytes(outcome.DeletedBytes)}), skipped {outcome.SkippedCount:N0}, failed {outcome.FailedCount:N0}.";

        var details = new List<string>
        {
            $"Verified temporary root: {string.Join(", ", canonicalRoots)}",
            $"Explicitly selected candidates: {approvedCandidates.Count:N0}.",
            $"Actual verified removal: {FormatBytes(outcome.DeletedBytes)} across {outcome.DeletedFileCount:N0} handle-revalidated file(s)."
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

        UpdateProgress(null, "Waiting for native Windows Recycle Bin confirmation...");

        // V-07 / 011C-R5: Always execute against the live current-user Recycle Bin via Shell32
        // SHEmptyRecycleBinW with native confirmation enabled — never short-circuiting on an empty preview
        // and never copying preview estimates into verified deletion measurements.
        RecycleBinEmptyResult emptyResult;
        try
        {
            emptyResult = _recycleBinProvider.EmptyRecycleBin();
        }
        catch (Exception ex)
        {
            emptyResult = new RecycleBinEmptyResult(
                Disposition: RecycleBinEmptyDisposition.Failed,
                HResult: -1,
                NativeConfirmationRequired: true,
                ShellFlagsUsed: WindowsRecycleBinProvider.RequiredNativeConfirmationFlags,
                PostQuerySucceeded: false,
                PostItemCount: null,
                PostSizeBytes: null,
                PostQueryHResult: null,
                Message: $"Windows Shell Recycle Bin operation failed unexpectedly ({ex.Message}).",
                DiagnosticDetail: ex.Message);
        }

        sw.Stop();

        string previewNote =
            $"Informational preview estimate at {preview.CreatedAtUtc:O} (NOT a fixed inventory and NOT verified deletion metrics): " +
            $"{preview.ItemCount:N0} item(s), {FormatBytes(preview.EstimatedRecoverableBytes)}.";

        string postObservationNote = emptyResult.PostQuerySucceeded && emptyResult.PostItemCount.HasValue
            ? $"Live post-operation observation: {emptyResult.PostItemCount.Value:N0} item(s) remaining" +
              (emptyResult.PostSizeBytes.HasValue ? $" ({FormatBytes(emptyResult.PostSizeBytes.Value)})." : ".")
            : $"Live post-operation observation unavailable (HRESULT {(emptyResult.PostQueryHResult.HasValue ? $"0x{unchecked((uint)emptyResult.PostQueryHResult.Value):X8}" : "n/a")}).";

        var details = new List<string>
        {
            $"Authorized scope: current user's live Windows Recycle Bin (Shell32 SHEmptyRecycleBinW, dwFlags=0x{emptyResult.ShellFlagsUsed:X8}, native confirmation enabled).",
            previewNote,
            postObservationNote
        };

        if (!string.IsNullOrWhiteSpace(emptyResult.DiagnosticDetail))
        {
            details.Add(emptyResult.DiagnosticDetail);
        }

        MaintenanceOperationStatus status;
        int failedCount = 0;
        string summary = emptyResult.Message;
        string emptyHrHex = $"0x{unchecked((uint)emptyResult.HResult):X8}";

        switch (emptyResult.Disposition)
        {
            case RecycleBinEmptyDisposition.Completed:
                status = MaintenanceOperationStatus.Completed;
                details.Add("Exact deleted item count and recovered space are unavailable because Windows Shell does not report verified per-item deletion measurements.");
                break;

            case RecycleBinEmptyDisposition.AlreadyEmpty:
                if (emptyResult.PostQuerySucceeded && emptyResult.PostItemCount == 0)
                {
                    status = MaintenanceOperationStatus.Inconclusive;
                    summary = $"Windows Shell returned HRESULT {emptyHrHex} and independent post-operation inspection observed 0 remaining items, which does not establish whether the Recycle Bin was already empty before execution or whether items were deleted.";
                    details.Add("Already-empty disposition is not supported by independent initial-state evidence in the current result contract; the empty post-operation observation reflects only the state after execution.");
                }
                else
                {
                    status = MaintenanceOperationStatus.Failed;
                    failedCount = 1;
                    summary = $"Recycle Bin already-empty classification could not be verified (Shell HRESULT {emptyHrHex}) and post-operation inspection did not observe an empty Recycle Bin.";
                    details.Add("Already-empty disposition was not supported by post-operation Recycle Bin verification.");
                }
                break;

            case RecycleBinEmptyDisposition.Cancelled:
                status = MaintenanceOperationStatus.Cancelled;
                details.Add("Operation was cancelled in the native Windows Shell confirmation dialog and is not reported as completed.");
                break;

            case RecycleBinEmptyDisposition.IndeterminateOrPartial:
                status = MaintenanceOperationStatus.Inconclusive;
                if (emptyResult.HResult == WindowsRecycleBinProvider.HResultUnexpected)
                {
                    details.Add("Shell execution returned generic error E_UNEXPECTED (0x8000FFFF); the empty post-operation observation reflects only the state after execution and does not establish whether the Recycle Bin was already empty beforehand or whether deletion occurred.");
                }
                else
                {
                    details.Add("Completion could not be verified: native confirmation may have been declined, emptying may have been partial, or live contents may have changed concurrently.");
                }
                break;

            default:
                status = MaintenanceOperationStatus.Failed;
                failedCount = 1;
                break;
        }

        // V-07: NEVER populate DeletedFileCount or DeletedBytes from preview estimates!
        return CreateResult(
            def,
            status,
            started,
            DateTimeOffset.UtcNow,
            sw.ElapsedMilliseconds,
            usedElevation: false,
            exitCode: emptyResult.HResult,
            deletedFiles: 0,
            deletedBytes: 0,
            skipped: 0,
            failed: failedCount,
            restartRecommended: false,
            dataSource: "Windows Shell (Shell32 SHEmptyRecycleBinW · Native Confirmation)",
            summary: summary,
            details: details,
            deletionMetricsAvailable: false);
    }

    private async Task<MaintenanceExecutionResult> ExecuteElevatedServicingAsync(
        MaintenanceOperationDefinition def,
        DurableServicingOperationRecord durableRecord)
    {
        DateTimeOffset started = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();

        string privilegedOp = durableRecord.PrivilegedOperation;
        _servicingPhaseHook?.Invoke("after-intent-before-dispatch");

        UpdateProgress(null, $"Requesting operation-scoped administrative elevation for {def.DisplayName}...");

        // V-15: Durably mark dispatch boundary immediately before invoking elevated client/IPC.
        DateTimeOffset dispatchUtc = DateTimeOffset.UtcNow;
        durableRecord = durableRecord with
        {
            DispatchedAtUtc = dispatchUtc,
            UpdatedAtUtc = dispatchUtc,
            ReconciliationState = ServicingReconciliationState.Dispatching,
            Reason = "Dispatching operation-scoped elevated servicing request."
        };
        if (_requireDurableServicingPersistence && _persistenceStore is not null)
        {
            PersistenceWriteResult dispatchPersist = _persistenceStore.SaveServicingOperationDurable(durableRecord);
            if (!dispatchPersist.Succeeded)
            {
                sw.Stop();
                string err = dispatchPersist.Error ?? "Failed to persist dispatching state before IPC transmission.";
                TryMarkConfirmedNotStarted(durableRecord, $"Dispatch aborted before IPC because durable state transition failed: {err}");
                return CreateResult(
                    def,
                    MaintenanceOperationStatus.Failed,
                    started,
                    DateTimeOffset.UtcNow,
                    sw.ElapsedMilliseconds,
                    usedElevation: false,
                    exitCode: null,
                    0, 0, 0,
                    failed: 1,
                    restartRecommended: false,
                    dataSource: "VERGIL Durable Persistence Guard",
                    summary: $"Blocked before dispatch: failed to record dispatch boundary ({err}).",
                    details: [err],
                    reconciliationState: ServicingReconciliationState.ConfirmedNotStarted);
            }
        }

        // V-13 / R-011A-02 / R-011A-03 / V-15: Always launch a dedicated single-operation-scoped elevated session
        // carrying our durably persisted RequestId, and handle NotStarted / Started / Indeterminate explicitly.
        PrivilegedOperationStartResult startResult = _elevatedClient.StartScopedMutatingOperation(privilegedOp, durableRecord.RequestId);

        if (startResult.Outcome == PrivilegedOperationStartOutcome.NotStarted)
        {
            sw.Stop();
            DateTimeOffset notStartedAt = DateTimeOffset.UtcNow;
            string reason = startResult.Error ?? "Administrative elevation was unavailable, declined, or rejected before operation start.";
            bool isUnavailable = reason.Contains("declined", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("Program Files", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("untrusted", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("blocked", StringComparison.OrdinalIgnoreCase);

            MaintenanceOperationStatus notStartedStatus = isUnavailable
                ? MaintenanceOperationStatus.Unavailable
                : MaintenanceOperationStatus.Failed;

            DurableServicingOperationRecord notStartedRecord = durableRecord with
            {
                UpdatedAtUtc = notStartedAt,
                ReconciliationState = ServicingReconciliationState.ConfirmedNotStarted,
                IsResolved = true,
                TerminalStatus = notStartedStatus,
                TerminalEvidence = "ConfirmedNotStarted (pre-dispatch or authenticated NotDispatched)",
                Reason = reason
            };

            PersistenceWriteResult notStartedCommit = TryCommitDurableServicingTransition(notStartedRecord);
            if (!notStartedCommit.Succeeded)
            {
                string persistErr = notStartedCommit.Error ?? "Failed to persist ConfirmedNotStarted terminal transition.";
                string combined = $"Operation did not start ({reason}), but durable reconciliation update failed ({persistErr}); retaining servicing protection until persisted cleanly.";
                UpsertInMemoryUnresolved(ToDetachedRecord(durableRecord with
                {
                    UpdatedAtUtc = notStartedAt,
                    ReconciliationState = ServicingReconciliationState.PendingReconciliation,
                    IsResolved = false,
                    Reason = combined
                }));

                return CreateResult(
                    def,
                    MaintenanceOperationStatus.PendingReconciliation,
                    started,
                    notStartedAt,
                    sw.ElapsedMilliseconds,
                    usedElevation: !isUnavailable,
                    exitCode: null,
                    0, 0, 0, 0,
                    restartRecommended: false,
                    dataSource: "Vergil.Launcher / Vergil.Elevated",
                    summary: combined,
                    details: [reason, $"Durable persistence error: {persistErr}"],
                    reconciliationState: ServicingReconciliationState.PendingReconciliation);
            }

            return CreateResult(
                def,
                notStartedStatus,
                started,
                notStartedAt,
                sw.ElapsedMilliseconds,
                usedElevation: !isUnavailable,
                exitCode: null,
                0, 0, 0,
                failed: isUnavailable ? 0 : 1,
                restartRecommended: false,
                dataSource: "Vergil.Launcher / Vergil.Elevated",
                summary: reason,
                details: [reason],
                reconciliationState: ServicingReconciliationState.ConfirmedNotStarted);
        }

        if (startResult.Outcome == PrivilegedOperationStartOutcome.Indeterminate
            || startResult.Session is null
            || startResult.Payload is null)
        {
            sw.Stop();
            DateTimeOffset indeterminateAt = DateTimeOffset.UtcNow;
            string indeterminateReason = startResult.Error
                ?? "Privileged operation dispatch outcome is indeterminate; the Windows servicing operation may have started and may still be running in the background.";

            durableRecord = durableRecord with
            {
                UpdatedAtUtc = indeterminateAt,
                JobId = startResult.Payload?.JobId ?? durableRecord.JobId,
                ReconciliationState = ServicingReconciliationState.PendingReconciliation,
                IsResolved = false,
                Reason = indeterminateReason
            };
            _ = TryCommitDurableServicingTransition(durableRecord);

            UpsertInMemoryUnresolved(new DetachedServicingReconciliationRecord(
                OperationId: def.OperationId,
                PrivilegedOperation: privilegedOp,
                JobId: durableRecord.JobId,
                StartedAtUtc: startResult.AttemptedAtUtc,
                DetachedProcessId: null,
                CaptureFilePath: null,
                Reason: indeterminateReason,
                RequestId: startResult.RequestId,
                StartupIndeterminate: true,
                OperationInstanceId: durableRecord.OperationInstanceId,
                ReconciliationState: ServicingReconciliationState.PendingReconciliation));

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
                    $"OperationInstanceId: {durableRecord.OperationInstanceId}; RequestId: {startResult.RequestId}",
                    "VERGIL did not automatically retry or forcibly terminate any potentially active Windows servicing process.",
                    "Additional Windows servicing operations and servicing diagnostics remain blocked across restarts until trustworthy terminal evidence is verified."
                ],
                reconciliationState: ServicingReconciliationState.PendingReconciliation);
        }

        ElevatedDiagnosticJobStartPayload job = startResult.Payload;
        bool initialIdentityKnown = job.DetachedProcessId.HasValue && job.ProcessCreationTime100ns.HasValue;
        durableRecord = durableRecord with
        {
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            JobId = job.JobId,
            ProcessId = job.DetachedProcessId ?? durableRecord.ProcessId,
            ProcessCreationTime100ns = job.ProcessCreationTime100ns ?? durableRecord.ProcessCreationTime100ns,
            ProcessCreationTimeUtc = job.ProcessCreationTimeUtc ?? durableRecord.ProcessCreationTimeUtc,
            CaptureFileReference = job.CaptureFileName ?? durableRecord.CaptureFileReference,
            CaptureFileVolumeSerial = job.CaptureFileVolumeSerial ?? durableRecord.CaptureFileVolumeSerial,
            CaptureFileIndex = job.CaptureFileIndex ?? durableRecord.CaptureFileIndex,
            ReconciliationState = initialIdentityKnown
                ? ServicingReconciliationState.RunningDetached
                : ServicingReconciliationState.AcceptedPendingLaunch,
            IsResolved = false,
            Reason = initialIdentityKnown
                ? $"Detached servicing process PID {job.DetachedProcessId} started."
                : "Worker accepted servicing job; awaiting detached process identity."
        };
        bool handoffPersisted = TryCommitDurableServicingTransition(durableRecord).Succeeded;

        UpdateProgress(null, $"Running {def.DisplayName} (Windows servicing — cannot be force-cancelled)...");

        ElevatedDiagnosticJobStatusPayload? finalStatus = null;
        ElevatedDiagnosticJobStatusPayload? lastObservedStatus = null;
        string? pollError = null;
        bool persistedProcessIdentity = initialIdentityKnown && handoffPersisted;

        using (startResult.Session)
        {
            while (true)
            {
                if (_exitRequested && handoffPersisted)
                {
                    pollError = "Desktop exiting after durable servicing handoff. Completion requires reconciliation.";
                    break;
                }

                bool polled = startResult.Session.TryPollJob(job.JobId, out ElevatedDiagnosticJobStatusPayload? status, out string? err);

                if (!polled || status is null)
                {
                    pollError = err ?? "IPC connection to Vergil.Elevated ended while Windows servicing was running. Because servicing runs detached, Windows will finish the operation safely in the background.";
                    break;
                }

                lastObservedStatus = status;

                // Persist newly observed detached PID + creation time + verified capture reference as soon as observed.
                if (!persistedProcessIdentity && status.DetachedProcessId.HasValue)
                {
                    durableRecord = durableRecord with
                    {
                        UpdatedAtUtc = DateTimeOffset.UtcNow,
                        ProcessId = status.DetachedProcessId,
                        ProcessCreationTime100ns = status.ProcessCreationTime100ns ?? durableRecord.ProcessCreationTime100ns,
                        ProcessCreationTimeUtc = status.ProcessCreationTimeUtc ?? durableRecord.ProcessCreationTimeUtc,
                        CaptureFileReference = status.CaptureFileName
                            ?? (string.IsNullOrWhiteSpace(status.CaptureFilePath) ? durableRecord.CaptureFileReference : Path.GetFileName(status.CaptureFilePath)),
                        CaptureFileVolumeSerial = status.CaptureFileVolumeSerial ?? durableRecord.CaptureFileVolumeSerial,
                        CaptureFileIndex = status.CaptureFileIndex ?? durableRecord.CaptureFileIndex,
                        ReconciliationState = ServicingReconciliationState.RunningDetached,
                        IsResolved = false,
                        Reason = $"Detached servicing process PID {status.DetachedProcessId.Value} active."
                    };
                    persistedProcessIdentity = TryCommitDurableServicingTransition(durableRecord).Succeeded;
                    handoffPersisted |= persistedProcessIdentity;
                }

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
            int? observedDetachedPid = lastObservedStatus?.DetachedProcessId ?? job.DetachedProcessId ?? durableRecord.ProcessId;
            long? observedCtime100ns = lastObservedStatus?.ProcessCreationTime100ns ?? job.ProcessCreationTime100ns ?? durableRecord.ProcessCreationTime100ns;
            DateTimeOffset? observedCtimeUtc = lastObservedStatus?.ProcessCreationTimeUtc ?? job.ProcessCreationTimeUtc ?? durableRecord.ProcessCreationTimeUtc;
            string? observedCaptureRef = lastObservedStatus?.CaptureFileName
                ?? (string.IsNullOrWhiteSpace(lastObservedStatus?.CaptureFilePath) ? durableRecord.CaptureFileReference : Path.GetFileName(lastObservedStatus.CaptureFilePath));
            bool confirmedDetachedLaunch = observedDetachedPid.HasValue || job.DetachedProcessStarted;
            string unresolvedReason = pollError ?? "IPC disconnected while detached Windows servicing was running.";

            durableRecord = durableRecord with
            {
                UpdatedAtUtc = completedAt,
                ProcessId = observedDetachedPid,
                ProcessCreationTime100ns = observedCtime100ns,
                ProcessCreationTimeUtc = observedCtimeUtc,
                CaptureFileReference = observedCaptureRef,
                CaptureFileVolumeSerial = lastObservedStatus?.CaptureFileVolumeSerial ?? durableRecord.CaptureFileVolumeSerial,
                CaptureFileIndex = lastObservedStatus?.CaptureFileIndex ?? durableRecord.CaptureFileIndex,
                ReconciliationState = ServicingReconciliationState.PendingReconciliation,
                IsResolved = false,
                Reason = unresolvedReason
            };
            _ = TryCommitDurableServicingTransition(durableRecord);

            UpsertInMemoryUnresolved(new DetachedServicingReconciliationRecord(
                OperationId: def.OperationId,
                PrivilegedOperation: privilegedOp,
                JobId: job.JobId,
                StartedAtUtc: started,
                DetachedProcessId: observedDetachedPid,
                CaptureFilePath: lastObservedStatus?.CaptureFilePath ?? observedCaptureRef,
                Reason: unresolvedReason,
                RequestId: startResult.RequestId,
                StartupIndeterminate: !confirmedDetachedLaunch,
                ProcessCreationTimeUtc: observedCtimeUtc,
                OperationInstanceId: durableRecord.OperationInstanceId,
                ProcessCreationTime100ns: observedCtime100ns,
                ReconciliationState: ServicingReconciliationState.PendingReconciliation));

            var details = new List<string>
            {
                confirmedDetachedLaunch
                    ? "The Windows servicing process was confirmed launched detached from VERGIL's Job Object and was NOT forcibly terminated."
                    : "The servicing job was accepted by Vergil.Elevated, but the connection ended before detached process creation could be confirmed; no servicing process was forcibly terminated.",
                "Outcome is PendingReconciliation (not Completed) because the elevated worker exited or disconnected before exit status could be observed.",
                $"OperationInstanceId: {durableRecord.OperationInstanceId}; RequestId: {startResult.RequestId}; JobId: {job.JobId}",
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
                details: details,
                reconciliationState: ServicingReconciliationState.PendingReconciliation);
        }

        string combinedOutput = CombineOutput(finalStatus.StdOut, finalStatus.StdErr);
        int? finalPid = finalStatus.DetachedProcessId ?? durableRecord.ProcessId;
        long? finalCtime100ns = finalStatus.ProcessCreationTime100ns ?? durableRecord.ProcessCreationTime100ns;
        DateTimeOffset? finalCtimeUtc = finalStatus.ProcessCreationTimeUtc ?? durableRecord.ProcessCreationTimeUtc;
        string? finalCaptureRef = finalStatus.CaptureFileName
            ?? (string.IsNullOrWhiteSpace(finalStatus.CaptureFilePath) ? durableRecord.CaptureFileReference : Path.GetFileName(finalStatus.CaptureFilePath));

        // R-011B-02: Separate confirmed pre-launch failure from unverified worker errors without exit codes.
        // Never mark an operation resolved merely because the worker reported an exception!
        if (finalStatus.ExitCode is null)
        {
            bool confirmedFailedBeforeLaunch = finalStatus.ConfirmedFailedBeforeLaunch
                && finalPid is null
                && !job.DetachedProcessStarted;

            if (confirmedFailedBeforeLaunch && !string.IsNullOrWhiteSpace(finalStatus.Error))
            {
                DurableServicingOperationRecord preLaunchFailRec = durableRecord with
                {
                    UpdatedAtUtc = completedAt,
                    ReconciliationState = ServicingReconciliationState.Failed,
                    IsResolved = true,
                    TerminalStatus = MaintenanceOperationStatus.Failed,
                    ExitCode = null,
                    TerminalEvidence = $"ConfirmedFailedBeforeLaunch: {finalStatus.Error}",
                    Reason = finalStatus.Error
                };

                PersistenceWriteResult preFailCommit = TryCommitDurableServicingTransition(preLaunchFailRec);
                if (!preFailCommit.Succeeded)
                {
                    string persistErr = preFailCommit.Error ?? "Failed to commit FailedBeforeLaunch transition.";
                    string msg = $"Servicing failed before process launch ({finalStatus.Error}), but durable state commit failed ({persistErr}); retaining servicing protection until persisted.";
                    UpsertInMemoryUnresolved(ToDetachedRecord(durableRecord with
                    {
                        UpdatedAtUtc = completedAt,
                        ReconciliationState = ServicingReconciliationState.PendingReconciliation,
                        IsResolved = false,
                        Reason = msg
                    }));

                    return CreateResult(
                        def, MaintenanceOperationStatus.PendingReconciliation, started, completedAt, sw.ElapsedMilliseconds,
                        usedElevation: true, exitCode: null, 0, 0, 0, 0, false,
                        dataSource: $"Vergil.Elevated ({def.ExactCommandOrScope})",
                        summary: msg,
                        details: [finalStatus.Error, $"Durable persistence error: {persistErr}"],
                        rawOutput: combinedOutput,
                        reconciliationState: ServicingReconciliationState.PendingReconciliation);
                }

                MarkTerminalHistoryRecorded(durableRecord.OperationInstanceId);
                return CreateResult(
                    def, MaintenanceOperationStatus.Failed, started, completedAt, sw.ElapsedMilliseconds,
                    usedElevation: true, exitCode: null, 0, 0, 0, 1, false,
                    dataSource: $"Vergil.Elevated ({def.ExactCommandOrScope})",
                    summary: finalStatus.Error,
                    details: [finalStatus.Error],
                    rawOutput: combinedOutput,
                    reconciliationState: ServicingReconciliationState.Failed);
            }

            // Worker reported an error or completion without a trustworthy exit code and without confirmed pre-launch rejection.
            string unverifiedReason = !string.IsNullOrWhiteSpace(finalStatus.Error)
                ? $"Worker reported an error without verified process termination ({finalStatus.Error}); retaining PendingReconciliation."
                : "Worker reported completion without a verified servicing exit code; retaining PendingReconciliation.";

            durableRecord = durableRecord with
            {
                UpdatedAtUtc = completedAt,
                ProcessId = finalPid,
                ProcessCreationTime100ns = finalCtime100ns,
                ProcessCreationTimeUtc = finalCtimeUtc,
                CaptureFileReference = finalCaptureRef,
                CaptureFileVolumeSerial = finalStatus.CaptureFileVolumeSerial ?? durableRecord.CaptureFileVolumeSerial,
                CaptureFileIndex = finalStatus.CaptureFileIndex ?? durableRecord.CaptureFileIndex,
                ReconciliationState = ServicingReconciliationState.PendingReconciliation,
                IsResolved = false,
                Reason = unverifiedReason
            };
            _ = TryCommitDurableServicingTransition(durableRecord);
            UpsertInMemoryUnresolved(ToDetachedRecord(durableRecord));

            return CreateResult(
                def, MaintenanceOperationStatus.PendingReconciliation, started, completedAt, sw.ElapsedMilliseconds,
                usedElevation: true, exitCode: null, 0, 0, 0, 0, false,
                dataSource: $"Vergil.Elevated ({def.ExactCommandOrScope})",
                summary: unverifiedReason,
                details:
                [
                    unverifiedReason,
                    $"OperationInstanceId: {durableRecord.OperationInstanceId}; RequestId: {startResult.RequestId}; JobId: {job.JobId}",
                    "Incompatible Windows servicing operations remain blocked until trustworthy terminal evidence is verified."
                ],
                rawOutput: combinedOutput,
                reconciliationState: ServicingReconciliationState.PendingReconciliation);
        }

        int exitCode = finalStatus.ExitCode.Value;
        ClassifiedMaintenanceOutput classified = ClassifyServicingOutput(def.OperationId, exitCode, finalStatus.StdOut, finalStatus.StdErr);

        // Conservative guard: never resolve exit code 0 as Completed when output is incomplete/ambiguous.
        if (classified.Status == MaintenanceOperationStatus.Inconclusive && exitCode == 0)
        {
            string ambigReason = $"Servicing exited with code 0 for '{def.OperationId}', but captured output was incomplete or ambiguous; retaining PendingReconciliation.";
            durableRecord = durableRecord with
            {
                UpdatedAtUtc = completedAt,
                ProcessId = finalPid,
                ProcessCreationTime100ns = finalCtime100ns,
                ProcessCreationTimeUtc = finalCtimeUtc,
                CaptureFileReference = finalCaptureRef,
                CaptureFileVolumeSerial = finalStatus.CaptureFileVolumeSerial ?? durableRecord.CaptureFileVolumeSerial,
                CaptureFileIndex = finalStatus.CaptureFileIndex ?? durableRecord.CaptureFileIndex,
                ReconciliationState = ServicingReconciliationState.PendingReconciliation,
                IsResolved = false,
                Reason = ambigReason
            };
            _ = TryCommitDurableServicingTransition(durableRecord);
            UpsertInMemoryUnresolved(ToDetachedRecord(durableRecord));

            return CreateResult(
                def, MaintenanceOperationStatus.PendingReconciliation, started, completedAt, sw.ElapsedMilliseconds,
                usedElevation: true, exitCode: exitCode, 0, 0, 0, 0, false,
                dataSource: $"Vergil.Elevated ({def.ExactCommandOrScope})",
                summary: ambigReason,
                details: [ambigReason],
                rawOutput: combinedOutput,
                reconciliationState: ServicingReconciliationState.PendingReconciliation);
        }

        ServicingReconciliationState terminalReconState = MapStatusToReconciliationState(classified.Status);
        DurableServicingOperationRecord terminalRecord = durableRecord with
        {
            UpdatedAtUtc = completedAt,
            ProcessId = finalPid,
            ProcessCreationTime100ns = finalCtime100ns,
            ProcessCreationTimeUtc = finalCtimeUtc,
            CaptureFileReference = finalCaptureRef,
            CaptureFileVolumeSerial = finalStatus.CaptureFileVolumeSerial ?? durableRecord.CaptureFileVolumeSerial,
            CaptureFileIndex = finalStatus.CaptureFileIndex ?? durableRecord.CaptureFileIndex,
            ReconciliationState = terminalReconState,
            IsResolved = true,
            TerminalStatus = classified.Status,
            ExitCode = exitCode,
            TerminalEvidence = $"ExitCode={exitCode}; Summary={classified.Summary}",
            Reason = classified.Summary
        };

        // R-011B-02: Do NOT release unresolved-operation protection unless the terminal transition commits durably!
        PersistenceWriteResult terminalCommit = TryCommitDurableServicingTransition(terminalRecord);
        if (!terminalCommit.Succeeded)
        {
            string persistErr = terminalCommit.Error ?? "Failed to persist terminal servicing transition.";
            string persistenceFailureSummary =
                $"Observed servicing outcome: {classified.Status} (exit code {exitCode}: {classified.Summary}), " +
                $"but durable terminal state could not be persisted ({persistErr}). Incompatible servicing remains blocked until reconciliation commits cleanly.";

            UpsertInMemoryUnresolved(ToDetachedRecord(durableRecord with
            {
                UpdatedAtUtc = completedAt,
                ProcessId = finalPid,
                ProcessCreationTime100ns = finalCtime100ns,
                ProcessCreationTimeUtc = finalCtimeUtc,
                CaptureFileReference = finalCaptureRef,
                ReconciliationState = ServicingReconciliationState.PendingReconciliation,
                IsResolved = false,
                Reason = persistenceFailureSummary
            }));

            return CreateResult(
                def, MaintenanceOperationStatus.PendingReconciliation, started, completedAt, sw.ElapsedMilliseconds,
                usedElevation: true, exitCode: exitCode,
                deletedFiles: 0, deletedBytes: 0, skipped: 0, failed: 0,
                restartRecommended: classified.RestartRecommended,
                dataSource: $"Vergil.Elevated ({def.ExactCommandOrScope})",
                summary: persistenceFailureSummary,
                details:
                [
                    $"Observed process outcome: {classified.Status} (ExitCode={exitCode}) — {classified.Summary}",
                    $"Durable persistence failure: {persistErr}",
                    "Incompatible Windows servicing operations remain blocked until subsequent reconciliation commits this terminal transition durably."
                ],
                rawOutput: combinedOutput,
                reconciliationState: ServicingReconciliationState.PendingReconciliation);
        }

        MarkTerminalHistoryRecorded(durableRecord.OperationInstanceId);
        return CreateResult(
            def, classified.Status, started, completedAt, sw.ElapsedMilliseconds,
            usedElevation: true, exitCode: exitCode,
            deletedFiles: 0, deletedBytes: 0, skipped: 0,
            failed: classified.Status == MaintenanceOperationStatus.Failed ? 1 : 0,
            restartRecommended: classified.RestartRecommended,
            dataSource: $"Vergil.Elevated ({def.ExactCommandOrScope})",
            summary: classified.Summary,
            details: classified.Details,
            rawOutput: combinedOutput,
            reconciliationState: terminalReconState);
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
            if (_persistenceStore is not null)
            {
                PersistenceWriteResult writeRes = _persistenceStore.TryRecordMaintenanceResult(result);
                if (!writeRes.Succeeded)
                {
                    Trace.TraceWarning($"[VERGIL] Maintenance result persistence rejected/failed for '{result.OperationId}': {writeRes.Error}");
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[VERGIL] Maintenance result persistence threw for '{result.OperationId}': {ex.Message}");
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
            MaintenanceOperationStatus.Cancelled => "maintenance:cancelled",
            MaintenanceOperationStatus.Skipped => "maintenance:skipped",
            MaintenanceOperationStatus.Failed => "maintenance:failed",
            MaintenanceOperationStatus.PendingReconciliation => "maintenance:pendingReconciliation",
            _ => "maintenance:finished"
        };

        string deletedMetricsSummary = result.DeletionMetricsAvailable
            ? $"DeletedFiles={result.DeletedFileCount}; DeletedBytes={result.DeletedBytes}"
            : "DeletedFiles=unavailable; DeletedBytes=unavailable";

        try
        {
            if (_activitySink is not null)
            {
                PersistenceWriteResult actWrite = _activitySink.TryRecordEvent(new ActivityEventCreateRequest(
                    ActivityCategory.Maintenance,
                    severity,
                    eventType,
                    $"{result.DisplayName}: {result.Status}",
                    result.Summary,
                    actResult,
                    $"Op={result.OperationId}; {deletedMetricsSummary}; Skipped={result.SkippedCount}; Failed={result.FailedCount}; ExitCode={result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}"));
                if (!actWrite.Succeeded)
                {
                    Trace.TraceWarning($"[VERGIL] Maintenance activity persistence rejected/failed for '{result.OperationId}': {actWrite.Error}");
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[VERGIL] Maintenance activity persistence threw for '{result.OperationId}': {ex.Message}");
        }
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

    /// <summary>
    /// Reconciles all unresolved durable Windows servicing records across restarts idempotently (V-15):
    /// - Never retries an indeterminate mutation automatically.
    /// - Never forcibly terminates an active servicing process.
    /// - Never infers completion from PID disappearance alone or ambiguous/incomplete logs.
    /// - Never classifies PID reuse as the original servicing process.
    /// - Retains PendingReconciliation whenever trustworthy terminal evidence cannot be recovered.
    /// </summary>
    public void ReconcileDurableServicingOperations() =>
        ReconcileDurableServicingOperations(allowInteractiveElevation: false);

    public void ReconcileDurableServicingOperations(bool allowInteractiveElevation)
    {
        if (_persistenceStore is null)
        {
            return;
        }

        lock (_reconciliationSync)
        {
            IReadOnlyList<DurableServicingOperationRecord> unresolvedRows;
            try
            {
                unresolvedRows = _persistenceStore.QueryUnresolvedServicingOperations();
            }
            catch (Exception ex)
            {
                // Fail closed: if durable unresolved servicing records cannot be queried, add a protective sentinel.
                UpsertInMemoryUnresolved(new DetachedServicingReconciliationRecord(
                    OperationId: "servicing:unknown",
                    PrivilegedOperation: "maintenance:unknown",
                    JobId: null,
                    StartedAtUtc: DateTimeOffset.UtcNow,
                    DetachedProcessId: null,
                    CaptureFilePath: null,
                    Reason: $"Unable to load durable servicing reconciliation state ({ex.Message}); incompatible servicing operations are blocked.",
                    StartupIndeterminate: true,
                    ReconciliationState: ServicingReconciliationState.PendingReconciliation));
                return;
            }

            HashSet<string> activeInstanceSnapshot;
            lock (_stateLock)
            {
                activeInstanceSnapshot = new HashSet<string>(_activeOperationInstanceIds, StringComparer.Ordinal);
            }

            var activeUnresolved = new List<DetachedServicingReconciliationRecord>();

            foreach (DurableServicingOperationRecord original in unresolvedRows)
            {
                // R-011B-02: Never race with an operation currently dispatching or executing in this process!
                if (activeInstanceSnapshot.Contains(original.OperationInstanceId))
                {
                    continue;
                }

                DurableServicingOperationRecord rec = original;
                MaintenanceOperationDefinition? def = MaintenanceCatalog.Find(rec.OperationId);
                DateTimeOffset now = DateTimeOffset.UtcNow;

                // Boundary 1: Intent persisted strictly before dispatch began -> ConfirmedNotStarted.
                if (rec.ReconciliationState == ServicingReconciliationState.IntentPersisted && rec.DispatchedAtUtc is null)
                {
                    string reason = "Application restarted after persisting operation intent but before dispatch began; confirmed no privileged operation was transmitted.";
                    DurableServicingOperationRecord resolved = rec with
                    {
                        UpdatedAtUtc = now,
                        ReconciliationState = ServicingReconciliationState.ConfirmedNotStarted,
                        IsResolved = true,
                        TerminalStatus = MaintenanceOperationStatus.ConfirmedNotStarted,
                        TerminalEvidence = "Restarted before dispatch boundary (dispatched_at_utc IS NULL).",
                        Reason = reason
                    };

                    PersistenceWriteResult commit = TryCommitDurableServicingTransition(resolved);
                    if (!commit.Succeeded)
                    {
                        string failReason = $"Confirmed operation never dispatched, but durable commit failed ({commit.Error ?? "unknown error"}); retaining servicing protection until persisted.";
                        activeUnresolved.Add(ToDetachedRecord(rec with
                        {
                            UpdatedAtUtc = now,
                            ReconciliationState = ServicingReconciliationState.PendingReconciliation,
                            IsResolved = false,
                            Reason = failReason
                        }));
                        continue;
                    }

                    if (def is not null && TryClaimTerminalHistoryRecord(rec.OperationInstanceId))
                    {
                        RecordMaintenanceResult(CreateResult(
                            def,
                            MaintenanceOperationStatus.ConfirmedNotStarted,
                            rec.CreatedAtUtc,
                            now,
                            0,
                            usedElevation: false,
                            exitCode: null,
                            0, 0, 0, 0,
                            restartRecommended: false,
                            dataSource: "VERGIL Restart Reconciliation",
                            summary: reason,
                            details:
                            [
                                reason,
                                $"OperationInstanceId: {rec.OperationInstanceId}; RequestId: {rec.RequestId}"
                            ],
                            reconciliationState: ServicingReconciliationState.ConfirmedNotStarted));
                    }
                    continue;
                }

                // Boundaries 3, 4, 5, 6: Check trusted worker-side evidence (never triggering UAC unless explicitly allowed).
                ServicingTerminalEvidence? trustedEvidence = TryQueryValidatedTrustedEvidence(rec, allowInteractiveElevation);
                if (trustedEvidence is not null)
                {
                    if (trustedEvidence.State == ServicingWorkerEvidenceState.FailedBeforeLaunch)
                    {
                        string reason = trustedEvidence.Error ?? "Worker-side evidence confirmed the servicing process failed before launch.";
                        DurableServicingOperationRecord resolved = rec with
                        {
                            UpdatedAtUtc = now,
                            JobId = trustedEvidence.JobId ?? rec.JobId,
                            ReconciliationState = ServicingReconciliationState.Failed,
                            IsResolved = true,
                            TerminalStatus = MaintenanceOperationStatus.Failed,
                            TerminalEvidence = $"TrustedWorkerEvidence:FailedBeforeLaunch ({reason})",
                            Reason = reason
                        };

                        PersistenceWriteResult commit = TryCommitDurableServicingTransition(resolved);
                        if (!commit.Succeeded)
                        {
                            string failReason = $"Observed FailedBeforeLaunch ({reason}), but durable commit failed ({commit.Error ?? "unknown error"}); retaining servicing protection until persisted.";
                            activeUnresolved.Add(ToDetachedRecord(rec with
                            {
                                UpdatedAtUtc = now,
                                JobId = trustedEvidence.JobId ?? rec.JobId,
                                ReconciliationState = ServicingReconciliationState.PendingReconciliation,
                                IsResolved = false,
                                Reason = failReason
                            }));
                            continue;
                        }

                        if (def is not null && TryClaimTerminalHistoryRecord(rec.OperationInstanceId))
                        {
                            RecordMaintenanceResult(CreateResult(
                                def,
                                MaintenanceOperationStatus.Failed,
                                rec.CreatedAtUtc,
                                trustedEvidence.ObservedAtUtc ?? now,
                                (long)Math.Max(0, ((trustedEvidence.ObservedAtUtc ?? now) - rec.CreatedAtUtc).TotalMilliseconds),
                                usedElevation: true,
                                exitCode: null,
                                0, 0, 0, 1,
                                restartRecommended: false,
                                dataSource: "VERGIL Restart Reconciliation (Verified Worker Evidence)",
                                summary: reason,
                                details: [reason, $"OperationInstanceId: {rec.OperationInstanceId}"],
                                reconciliationState: ServicingReconciliationState.Failed));
                        }
                        continue;
                    }

                    if (trustedEvidence.State == ServicingWorkerEvidenceState.Completed && trustedEvidence.ExitCode.HasValue)
                    {
                        int exitCode = trustedEvidence.ExitCode.Value;
                        ClassifiedMaintenanceOutput classified = ClassifyServicingOutput(
                            rec.OperationId,
                            exitCode,
                            trustedEvidence.StdOut,
                            trustedEvidence.StdErr);

                        // Conservative guard: never resolve as Completed if classifier could not establish trustworthy completion from output!
                        if (classified.Status == MaintenanceOperationStatus.Inconclusive && exitCode == 0)
                        {
                            string ambiguousReason = $"Worker evidence reported exit code 0 for '{rec.OperationId}', but captured servicing output was incomplete or ambiguous; retaining PendingReconciliation.";
                            DurableServicingOperationRecord keptPending = rec with
                            {
                                UpdatedAtUtc = now,
                                JobId = trustedEvidence.JobId ?? rec.JobId,
                                ProcessId = trustedEvidence.ProcessId ?? rec.ProcessId,
                                ProcessCreationTime100ns = trustedEvidence.ProcessCreationTime100ns ?? rec.ProcessCreationTime100ns,
                                ProcessCreationTimeUtc = trustedEvidence.ProcessCreationTimeUtc ?? rec.ProcessCreationTimeUtc,
                                CaptureFileReference = trustedEvidence.CaptureFileName ?? rec.CaptureFileReference,
                                CaptureFileVolumeSerial = trustedEvidence.CaptureFileVolumeSerial ?? rec.CaptureFileVolumeSerial,
                                CaptureFileIndex = trustedEvidence.CaptureFileIndex ?? rec.CaptureFileIndex,
                                ReconciliationState = ServicingReconciliationState.PendingReconciliation,
                                IsResolved = false,
                                Reason = ambiguousReason
                            };
                            if (HasMaterialChange(original, keptPending))
                            {
                                _ = TryCommitDurableServicingTransition(keptPending);
                            }
                            activeUnresolved.Add(ToDetachedRecord(keptPending));
                            UpdateLatestResultInMemoryOnlyIfMissing(def, keptPending, MaintenanceOperationStatus.PendingReconciliation);
                            continue;
                        }

                        ServicingReconciliationState terminalState = MapStatusToReconciliationState(classified.Status);
                        DateTimeOffset finishedAt = trustedEvidence.ObservedAtUtc ?? now;
                        DurableServicingOperationRecord resolved = rec with
                        {
                            UpdatedAtUtc = finishedAt,
                            JobId = trustedEvidence.JobId ?? rec.JobId,
                            ProcessId = trustedEvidence.ProcessId ?? rec.ProcessId,
                            ProcessCreationTime100ns = trustedEvidence.ProcessCreationTime100ns ?? rec.ProcessCreationTime100ns,
                            ProcessCreationTimeUtc = trustedEvidence.ProcessCreationTimeUtc ?? rec.ProcessCreationTimeUtc,
                            CaptureFileReference = trustedEvidence.CaptureFileName ?? rec.CaptureFileReference,
                            CaptureFileVolumeSerial = trustedEvidence.CaptureFileVolumeSerial ?? rec.CaptureFileVolumeSerial,
                            CaptureFileIndex = trustedEvidence.CaptureFileIndex ?? rec.CaptureFileIndex,
                            ReconciliationState = terminalState,
                            IsResolved = true,
                            TerminalStatus = classified.Status,
                            ExitCode = exitCode,
                            TerminalEvidence = $"TrustedWorkerEvidence:ExitCode={exitCode}; Summary={classified.Summary}",
                            Reason = classified.Summary
                        };

                        // R-011B-02: Require durable terminal commit to succeed BEFORE unblocking or recording history!
                        PersistenceWriteResult commit = TryCommitDurableServicingTransition(resolved);
                        if (!commit.Succeeded)
                        {
                            string failReason = $"Observed terminal servicing outcome ({classified.Status}, exit code {exitCode}), but durable commit failed ({commit.Error ?? "unknown error"}); retaining servicing protection until persisted.";
                            DurableServicingOperationRecord retained = rec with
                            {
                                UpdatedAtUtc = now,
                                JobId = trustedEvidence.JobId ?? rec.JobId,
                                ProcessId = trustedEvidence.ProcessId ?? rec.ProcessId,
                                ProcessCreationTime100ns = trustedEvidence.ProcessCreationTime100ns ?? rec.ProcessCreationTime100ns,
                                ProcessCreationTimeUtc = trustedEvidence.ProcessCreationTimeUtc ?? rec.ProcessCreationTimeUtc,
                                ReconciliationState = ServicingReconciliationState.PendingReconciliation,
                                IsResolved = false,
                                Reason = failReason
                            };
                            activeUnresolved.Add(ToDetachedRecord(retained));
                            UpdateLatestResultInMemoryOnlyIfMissing(def, retained, MaintenanceOperationStatus.PendingReconciliation);
                            continue;
                        }

                        if (def is not null && TryClaimTerminalHistoryRecord(rec.OperationInstanceId))
                        {
                            RecordMaintenanceResult(CreateResult(
                                def,
                                classified.Status,
                                rec.CreatedAtUtc,
                                finishedAt,
                                (long)Math.Max(0, (finishedAt - rec.CreatedAtUtc).TotalMilliseconds),
                                usedElevation: true,
                                exitCode: exitCode,
                                0, 0, 0,
                                failed: classified.Status == MaintenanceOperationStatus.Failed ? 1 : 0,
                                restartRecommended: classified.RestartRecommended,
                                dataSource: "VERGIL Restart Reconciliation (Verified Worker Evidence)",
                                summary: classified.Summary,
                                details: classified.Details,
                                rawOutput: CombineOutput(trustedEvidence.StdOut, trustedEvidence.StdErr),
                                reconciliationState: terminalState));
                        }
                        continue;
                    }

                    // Enrich missing job/process/capture identity from non-terminal worker evidence (Boundary 4/5) without resolving!
                    if (trustedEvidence.State is ServicingWorkerEvidenceState.Launched
                        or ServicingWorkerEvidenceState.WorkerExitedWhileRunning
                        or ServicingWorkerEvidenceState.UncertainAfterLaunch
                        or ServicingWorkerEvidenceState.AcceptedPendingLaunch)
                    {
                        rec = rec with
                        {
                            JobId = trustedEvidence.JobId ?? rec.JobId,
                            ProcessId = trustedEvidence.ProcessId ?? rec.ProcessId,
                            ProcessCreationTime100ns = trustedEvidence.ProcessCreationTime100ns ?? rec.ProcessCreationTime100ns,
                            ProcessCreationTimeUtc = trustedEvidence.ProcessCreationTimeUtc ?? rec.ProcessCreationTimeUtc,
                            CaptureFileReference = trustedEvidence.CaptureFileName ?? rec.CaptureFileReference,
                            CaptureFileVolumeSerial = trustedEvidence.CaptureFileVolumeSerial ?? rec.CaptureFileVolumeSerial,
                            CaptureFileIndex = trustedEvidence.CaptureFileIndex ?? rec.CaptureFileIndex
                        };
                    }
                }

                // Boundary 5: If PID + CreationTime100ns are known, inspect live OS process identity.
                if (rec.ProcessId.HasValue && rec.ProcessCreationTime100ns.HasValue)
                {
                    ServicingProcessInspectionResult procCheck = _processInspector.InspectProcess(
                        rec.ProcessId.Value,
                        rec.ProcessCreationTime100ns.Value,
                        rec.ExpectedExecutableName);

                    if (procCheck.Status == ServicingProcessInspectionStatus.RunningMatchingProcess)
                    {
                        DurableServicingOperationRecord activeRec = rec with
                        {
                            UpdatedAtUtc = now,
                            ReconciliationState = ServicingReconciliationState.RunningDetached,
                            IsResolved = false,
                            Reason = procCheck.Detail ?? $"Detached servicing process PID {rec.ProcessId.Value} is still actively running."
                        };
                        if (HasMaterialChange(original, activeRec))
                        {
                            _ = TryCommitDurableServicingTransition(activeRec);
                        }
                        activeUnresolved.Add(ToDetachedRecord(activeRec));
                        UpdateLatestResultInMemoryOnlyIfMissing(def, activeRec, MaintenanceOperationStatus.Running);
                        continue;
                    }

                    string pendingReason = procCheck.Status switch
                    {
                        ServicingProcessInspectionStatus.PidReusedByDifferentProcess =>
                            $"Original servicing PID {rec.ProcessId.Value} was reused by a different process ({procCheck.Detail}) and trustworthy terminal evidence was not recovered; retaining PendingReconciliation.",
                        ServicingProcessInspectionStatus.ProcessNotFound =>
                            $"Detached servicing PID {rec.ProcessId.Value} is no longer running, but trustworthy terminal evidence was not recovered; retaining PendingReconciliation (never inferring completion from process disappearance).",
                        _ =>
                            $"Unable to verify servicing PID {rec.ProcessId.Value} ({procCheck.Detail}); retaining PendingReconciliation."
                    };

                    DurableServicingOperationRecord pendingRec = rec with
                    {
                        UpdatedAtUtc = now,
                        ReconciliationState = ServicingReconciliationState.PendingReconciliation,
                        IsResolved = false,
                        Reason = pendingReason
                    };
                    if (HasMaterialChange(original, pendingRec))
                    {
                        _ = TryCommitDurableServicingTransition(pendingRec);
                    }
                    activeUnresolved.Add(ToDetachedRecord(pendingRec));
                    UpdateLatestResultInMemoryOnlyIfMissing(def, pendingRec, MaintenanceOperationStatus.PendingReconciliation);
                    continue;
                }

                // Boundaries 2, 3, 4 without recoverable identity or terminal evidence -> retain PendingReconciliation.
                string fallbackReason = rec.ReconciliationState switch
                {
                    ServicingReconciliationState.Dispatching or ServicingReconciliationState.DispatchedUncertain =>
                        "Application restarted after servicing transmission may have begun without an authenticated startup confirmation; retaining PendingReconciliation.",
                    ServicingReconciliationState.AcceptedPendingLaunch =>
                        $"Application restarted after worker accepted servicing job '{rec.JobId ?? "unknown"}' before detached process identity was recorded; retaining PendingReconciliation.",
                    _ => rec.Reason ?? "Servicing operation remains unresolved across restart; retaining PendingReconciliation."
                };

                DurableServicingOperationRecord unresolvedRec = rec with
                {
                    UpdatedAtUtc = now,
                    ReconciliationState = ServicingReconciliationState.PendingReconciliation,
                    IsResolved = false,
                    Reason = fallbackReason
                };
                if (HasMaterialChange(original, unresolvedRec))
                {
                    _ = TryCommitDurableServicingTransition(unresolvedRec);
                }
                activeUnresolved.Add(ToDetachedRecord(unresolvedRec));
                UpdateLatestResultInMemoryOnlyIfMissing(def, unresolvedRec, MaintenanceOperationStatus.PendingReconciliation);
            }

            lock (_stateLock)
            {
                // Preserve any in-memory unresolved entries belonging to currently active in-flight instances.
                List<DetachedServicingReconciliationRecord> preservedActive = _unresolvedDetachedOperations
                    .Where(u => !string.IsNullOrWhiteSpace(u.OperationInstanceId)
                        && _activeOperationInstanceIds.Contains(u.OperationInstanceId))
                    .ToList();
                _unresolvedDetachedOperations.Clear();
                _unresolvedDetachedOperations.AddRange(preservedActive);
                _unresolvedDetachedOperations.AddRange(activeUnresolved);
            }
        }
    }

    private ServicingTerminalEvidence? TryQueryValidatedTrustedEvidence(
        DurableServicingOperationRecord rec,
        bool allowInteractiveElevation)
    {
        if (_evidenceProvider is null)
        {
            return null;
        }

        try
        {
            ServicingTerminalEvidence? ev = _evidenceProvider.TryGetTrustedEvidence(rec, allowInteractiveElevation);
            if (ev is null)
            {
                return null;
            }

            // R-011B-01: Strict correlation check — missing identifiers MUST NOT act as wildcards,
            // and mismatched operation, RequestId, JobId, or conflicting process identity are rejected.
            if (string.IsNullOrWhiteSpace(ev.PrivilegedOperation)
                || !string.Equals(ev.PrivilegedOperation, rec.PrivilegedOperation, StringComparison.Ordinal))
            {
                return null;
            }

            // Require explicit RequestId match (or exact JobId match when RequestId is absent on legacy fixture,
            // NEVER accepting evidence where both RequestId and JobId are missing!).
            bool hasRecordJobId = !string.IsNullOrWhiteSpace(rec.JobId);
            bool hasEvJobId = !string.IsNullOrWhiteSpace(ev.JobId);
            bool hasEvReqId = !string.IsNullOrWhiteSpace(ev.RequestId);

            if (!hasEvReqId && !hasEvJobId)
            {
                return null;
            }

            if (hasEvReqId && !string.Equals(ev.RequestId, rec.RequestId, StringComparison.Ordinal))
            {
                return null;
            }

            if (hasRecordJobId)
            {
                if (!hasEvJobId || !string.Equals(ev.JobId, rec.JobId, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }
            else
            {
                // JobId is unknown on the durable record: MUST correlate via exact RequestId!
                if (!hasEvReqId || !string.Equals(ev.RequestId, rec.RequestId, StringComparison.Ordinal))
                {
                    return null;
                }
            }

            // Reject conflicting process identity (PID or creation time mismatch).
            if (rec.ProcessId.HasValue && ev.ProcessId.HasValue && rec.ProcessId.Value != ev.ProcessId.Value)
            {
                return null;
            }

            if (rec.ProcessCreationTime100ns.HasValue
                && ev.ProcessCreationTime100ns.HasValue
                && rec.ProcessCreationTime100ns.Value != ev.ProcessCreationTime100ns.Value)
            {
                return null;
            }

            return ev;
        }
        catch
        {
            return null;
        }
    }

    private void UpdateLatestResultInMemoryOnlyIfMissing(
        MaintenanceOperationDefinition? def,
        DurableServicingOperationRecord rec,
        MaintenanceOperationStatus status)
    {
        if (def is null)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_latestByOp.TryGetValue(def.OperationId, out MaintenanceExecutionResult? existing)
                && existing.Status == status
                && existing.ReconciliationState == rec.ReconciliationState)
            {
                return;
            }

            var synthesized = CreateResult(
                def,
                status,
                rec.CreatedAtUtc,
                rec.UpdatedAtUtc,
                0,
                usedElevation: true,
                exitCode: rec.ExitCode,
                0, 0, 0, 0,
                restartRecommended: false,
                dataSource: "VERGIL Restart Reconciliation",
                summary: rec.Reason ?? $"Servicing operation is in {rec.ReconciliationState} state.",
                details:
                [
                    rec.Reason ?? $"State: {rec.ReconciliationState}",
                    $"OperationInstanceId: {rec.OperationInstanceId}; RequestId: {rec.RequestId}"
                ],
                reconciliationState: rec.ReconciliationState);

            _latestByOp[def.OperationId] = synthesized;
        }
    }

    private static bool HasMaterialChange(DurableServicingOperationRecord before, DurableServicingOperationRecord after) =>
        before.ReconciliationState != after.ReconciliationState
        || before.IsResolved != after.IsResolved
        || before.ProcessId != after.ProcessId
        || before.ProcessCreationTime100ns != after.ProcessCreationTime100ns
        || !string.Equals(before.JobId, after.JobId, StringComparison.Ordinal)
        || !string.Equals(before.Reason, after.Reason, StringComparison.Ordinal);

    private static DetachedServicingReconciliationRecord ToDetachedRecord(DurableServicingOperationRecord rec) =>
        new(
            OperationId: rec.OperationId,
            PrivilegedOperation: rec.PrivilegedOperation,
            JobId: rec.JobId,
            StartedAtUtc: rec.DispatchedAtUtc ?? rec.CreatedAtUtc,
            DetachedProcessId: rec.ProcessId,
            CaptureFilePath: rec.CaptureFileReference,
            Reason: rec.Reason ?? $"Servicing operation is in {rec.ReconciliationState} state.",
            RequestId: rec.RequestId,
            StartupIndeterminate: rec.ProcessId is null,
            ProcessCreationTimeUtc: rec.ProcessCreationTimeUtc,
            OperationInstanceId: rec.OperationInstanceId,
            ProcessCreationTime100ns: rec.ProcessCreationTime100ns,
            ReconciliationState: rec.ReconciliationState);

    private void UpsertInMemoryUnresolved(DetachedServicingReconciliationRecord record)
    {
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(record.OperationInstanceId))
            {
                int idx = _unresolvedDetachedOperations.FindIndex(r =>
                    string.Equals(r.OperationInstanceId, record.OperationInstanceId, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    _unresolvedDetachedOperations[idx] = record;
                    return;
                }
            }

            _unresolvedDetachedOperations.Add(record);
        }
    }

    private void RemoveActiveInstanceId(string operationInstanceId)
    {
        lock (_stateLock)
        {
            _activeOperationInstanceIds.Remove(operationInstanceId);
        }
    }

    private void MarkTerminalHistoryRecorded(string operationInstanceId)
    {
        lock (_stateLock)
        {
            _recordedTerminalHistoryInstanceIds.Add(operationInstanceId);
        }
    }

    private bool TryClaimTerminalHistoryRecord(string operationInstanceId)
    {
        lock (_stateLock)
        {
            return _recordedTerminalHistoryInstanceIds.Add(operationInstanceId);
        }
    }

    private PersistenceWriteResult TryCommitDurableServicingTransition(DurableServicingOperationRecord record)
    {
        if (_persistenceStore is null)
        {
            return _requireDurableServicingPersistence
                ? new PersistenceWriteResult(false, "Durable persistence store is unavailable.")
                : new PersistenceWriteResult(true);
        }

        try
        {
            return _persistenceStore.SaveServicingOperationDurable(record);
        }
        catch (Exception ex)
        {
            return new PersistenceWriteResult(false, $"Durable servicing transition failed: {ex.Message}");
        }
    }

    private void TryMarkConfirmedNotStarted(DurableServicingOperationRecord record, string reason)
    {
        PersistenceWriteResult res = TryCommitDurableServicingTransition(record with
        {
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            ReconciliationState = ServicingReconciliationState.ConfirmedNotStarted,
            IsResolved = true,
            TerminalStatus = MaintenanceOperationStatus.ConfirmedNotStarted,
            TerminalEvidence = "ConfirmedNotStarted (aborted before IPC dispatch)",
            Reason = reason
        });

        if (!res.Succeeded)
        {
            UpsertInMemoryUnresolved(ToDetachedRecord(record with
            {
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                ReconciliationState = ServicingReconciliationState.PendingReconciliation,
                IsResolved = false,
                Reason = $"Aborted before dispatch ({reason}), but durable update failed ({res.Error ?? "unknown error"})."
            }));
        }
    }

    private static string MapPrivilegedOperation(string operationId) => operationId switch
    {
        MaintenanceOperationIds.DismStartComponentCleanup => PrivilegedOperations.MaintDismStartComponentCleanup,
        MaintenanceOperationIds.DismRestoreHealth => PrivilegedOperations.MaintDismRestoreHealth,
        MaintenanceOperationIds.SfcScanNow => PrivilegedOperations.MaintSfcScanNow,
        _ => throw new InvalidOperationException($"Unsupported servicing operation '{operationId}'.")
    };

    private static string ResolveExpectedServicingExecutableName(string privilegedOp) => privilegedOp switch
    {
        PrivilegedOperations.MaintSfcScanNow => "sfc.exe",
        PrivilegedOperations.MaintDismStartComponentCleanup
        or PrivilegedOperations.MaintDismRestoreHealth => "dism.exe",
        _ => string.Empty
    };

    private static ClassifiedMaintenanceOutput ClassifyServicingOutput(
        string operationId,
        int exitCode,
        string? stdOut,
        string? stdErr) => operationId switch
    {
        MaintenanceOperationIds.DismStartComponentCleanup =>
            MaintenanceOutputClassifier.ClassifyDismStartComponentCleanup(exitCode, stdOut, stdErr),
        MaintenanceOperationIds.DismRestoreHealth =>
            MaintenanceOutputClassifier.ClassifyDismRestoreHealth(exitCode, stdOut, stdErr),
        MaintenanceOperationIds.SfcScanNow =>
            MaintenanceOutputClassifier.ClassifySfcScanNow(exitCode, stdOut, stdErr),
        _ => new ClassifiedMaintenanceOutput(MaintenanceOperationStatus.Inconclusive, false, "Unclassified servicing output.", Array.Empty<string>())
    };

    private static ServicingReconciliationState MapStatusToReconciliationState(MaintenanceOperationStatus status) => status switch
    {
        MaintenanceOperationStatus.Completed => ServicingReconciliationState.Completed,
        MaintenanceOperationStatus.Failed => ServicingReconciliationState.Failed,
        MaintenanceOperationStatus.ConfirmedNotStarted => ServicingReconciliationState.ConfirmedNotStarted,
        _ => ServicingReconciliationState.Inconclusive
    };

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
        string? rawOutput = null,
        ServicingReconciliationState? reconciliationState = null,
        bool deletionMetricsAvailable = true)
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
            RawOutputExcerpt: excerpt,
            ReconciliationState: reconciliationState,
            DeletionMetricsAvailable: deletionMetricsAvailable);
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

    public Task CloseAdmissionAndDrainAsync()
    {
        _exitRequested = true;
        // An admitting handler can hold the state lock while persisting a transition.
        // Observe its registered task off the UI thread after that critical section.
        return Task.Run(() =>
        {
            lock (_stateLock) { return _acceptedOperation; }
        });
    }

    public void Dispose()
    {
        Task accepted;
        lock (_stateLock)
        {
            _exitRequested = true;
            _disposed = true;
            accepted = _acceptedOperation;
        }

        // The desktop awaits the same task asynchronously before disposing owned services.
        accepted.GetAwaiter().GetResult();
    }
}
