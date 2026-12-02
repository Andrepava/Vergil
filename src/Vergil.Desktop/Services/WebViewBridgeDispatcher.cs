using System.Diagnostics;
using System.Windows.Threading;
using Vergil.Core.Contracts;
using Vergil.Core.Diagnostics;
using Vergil.Core.Maintenance;
using Vergil.Core.Messaging;
using Vergil.Core.Notifications;
using Vergil.Core.Persistence;
using Vergil.Infrastructure.Maintenance;

namespace Vergil.Desktop.Services;

/// <summary>
/// Abstraction over the WPF UI Dispatcher so native dialogs and WebView2 message posting stay
/// strictly on the UI thread while background request scheduling and cancellation can be
/// tested deterministically (V-24).
/// </summary>
public interface IUiThreadDispatcher
{
    bool CheckAccess();
    Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default);
    void Post(Action action);
}

public sealed class WpfUiThreadDispatcher : IUiThreadDispatcher
{
    private readonly Dispatcher _dispatcher;

    public WpfUiThreadDispatcher(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public bool CheckAccess() => _dispatcher.CheckAccess();

    public Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return Task.FromCanceled<T>(cancellationToken.IsCancellationRequested ? cancellationToken : new CancellationToken(canceled: true));
        }

        if (_dispatcher.CheckAccess())
        {
            return Task.FromResult(action());
        }

        return _dispatcher.InvokeAsync(action, DispatcherPriority.Normal, cancellationToken).Task;
    }

    public void Post(Action action)
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return;
        }

        try
        {
            _ = _dispatcher.InvokeAsync(action, DispatcherPriority.Normal);
        }
        catch
        {
            // Ignore shutdown dispatch races.
        }
    }
}

public enum BridgeExecutionLane
{
    /// <summary>Pure in-memory, non-blocking operations safe to execute inline without thread-pool overhead.</summary>
    InlineFast,

    /// <summary>Potentially blocking read/query/discovery/preview operations executed off the UI thread with bounded concurrency.</summary>
    BackgroundRead,

    /// <summary>State-changing or interactive operations executed off the UI thread with strict serialization and duplicate protection.</summary>
    BackgroundMutating
}

public sealed record ValidatedWebMessage(
    bool IsValid,
    HostBridgeActionKind ActionKind,
    HostBridgeRequest? Request,
    string? RequestId,
    string? ImmediateErrorResponseJson = null);

public sealed record HostServiceTeardownResult(
    bool AllBackgroundWorkDrained,
    bool ServicesDisposedImmediately,
    bool DeferredDisposalArmed,
    PersistenceShutdownResult? PersistenceShutdown);

/// <summary>
/// Bounded, typed, cancellation-aware bridge request dispatcher for WebView2 messages (V-24 / R-011B-04).
/// - Validates and parses every incoming message ONCE through WebViewHostSecurity before routing.
/// - Invalid requests never reach background handlers.
/// - Routes strictly by validated HostBridgeActionKind (never raw JSON substring matching).
/// - Bounds concurrent background reads and strictly serializes state-changing mutations.
/// - Rejects duplicate concurrent non-idempotent mutating requests to prevent duplicate execution.
/// - Closes admission, cancels queued work and UI callbacks before teardown, drains boundedly, and
///   defers disposal of underlying services until any active non-cancellable handler exits so active
///   handlers can NEVER access already-disposed dependencies.
/// </summary>
public sealed class WebViewBridgeDispatcher : IDisposable
{
    public const int DefaultMaxConcurrentReads = 4;
    public const int DefaultMaxPendingReads = 32;
    public const int DefaultMaxPendingMutations = 16;

    private readonly WebViewHostSecurity _hostSecurity;
    private readonly IUiThreadDispatcher _uiDispatcher;
    private readonly Action<string> _deliverResponseOnUiThread;
    private readonly SemaphoreSlim _readGate;
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly int _maxPendingReads;
    private readonly int _maxPendingMutations;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly ManualResetEventSlim _activeExecutionIdle = new(initialState: true);
    private readonly object _sync = new();
    private readonly HashSet<string> _inFlightMutatingKeys = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _inFlightTasks = new();

    private int _pendingReads;
    private int _pendingMutations;
    private int _activeExecutingHandlers;
    private bool _acceptingWork = true;
    private Action? _deferredServiceDisposal;
    private int _serviceDisposalExecuted;
    private int _disposed;

    public WebViewBridgeDispatcher(
        WebViewHostSecurity hostSecurity,
        IUiThreadDispatcher uiDispatcher,
        Action<string> deliverResponseOnUiThread,
        int maxConcurrentReads = DefaultMaxConcurrentReads,
        int maxPendingReads = DefaultMaxPendingReads,
        int maxPendingMutations = DefaultMaxPendingMutations)
    {
        _hostSecurity = hostSecurity ?? throw new ArgumentNullException(nameof(hostSecurity));
        _uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
        _deliverResponseOnUiThread = deliverResponseOnUiThread ?? throw new ArgumentNullException(nameof(deliverResponseOnUiThread));
        _readGate = new SemaphoreSlim(Math.Max(1, maxConcurrentReads), Math.Max(1, maxConcurrentReads));
        _maxPendingReads = Math.Max(1, maxPendingReads);
        _maxPendingMutations = Math.Max(1, maxPendingMutations);
    }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public static BridgeExecutionLane ClassifyExecutionLane(HostBridgeActionKind actionKind) => actionKind switch
    {
        HostBridgeActionKind.GetMetadata
        or HostBridgeActionKind.NavigationChanged
        or HostBridgeActionKind.GetTelemetrySnapshot
        or HostBridgeActionKind.GetProcesses => BridgeExecutionLane.InlineFast,

        HostBridgeActionKind.GetTelemetryHistory
        or HostBridgeActionKind.GetMonitoringModeStatus
        or HostBridgeActionKind.GetDefenderStatus
        or HostBridgeActionKind.QueryActivityEvents
        or HostBridgeActionKind.GetStorageStatistics
        or HostBridgeActionKind.GetDiagnosticsState
        or HostBridgeActionKind.GetMaintenanceState
        or HostBridgeActionKind.PreviewMaintenanceOperation
        or HostBridgeActionKind.GetSecurityUpdatesState
        or HostBridgeActionKind.DiscoverWinGetUpdates
        or HostBridgeActionKind.GetSettings
        or HostBridgeActionKind.GetNotifications => BridgeExecutionLane.BackgroundRead,

        HostBridgeActionKind.SetMonitoringMode
        or HostBridgeActionKind.ExportActivityEvents
        or HostBridgeActionKind.ClearStorageData
        or HostBridgeActionKind.StartDiagnosticsRun
        or HostBridgeActionKind.CancelDiagnosticsRun
        or HostBridgeActionKind.ExportBatteryReport
        or HostBridgeActionKind.ExecuteMaintenanceOperation
        or HostBridgeActionKind.ReconcileMaintenanceServicing
        or HostBridgeActionKind.RunDefenderAction
        or HostBridgeActionKind.ExecuteWinGetUpdates
        or HostBridgeActionKind.ReconcileSoftwareUpdates
        or HostBridgeActionKind.RecoverInterruptedSoftwareUpdate
        or HostBridgeActionKind.UpdateSettings
        or HostBridgeActionKind.MarkNotificationsRead
        or HostBridgeActionKind.DismissNotification
        or HostBridgeActionKind.ClearNotifications
        or HostBridgeActionKind.OpenNativeWindowsTool => BridgeExecutionLane.BackgroundMutating,

        _ => BridgeExecutionLane.BackgroundRead
    };

    private static string? GetDeduplicationKey(HostBridgeActionKind actionKind) => actionKind switch
    {
        HostBridgeActionKind.SetMonitoringMode => HostBridgeActions.SetMonitoringMode,
        HostBridgeActionKind.ClearStorageData => HostBridgeActions.ClearStorageData,
        HostBridgeActionKind.StartDiagnosticsRun => HostBridgeActions.StartDiagnosticsRun,
        HostBridgeActionKind.ExportActivityEvents => HostBridgeActions.ExportActivityEvents,
        HostBridgeActionKind.ExportBatteryReport => HostBridgeActions.ExportBatteryReport,
        HostBridgeActionKind.ExecuteMaintenanceOperation => HostBridgeActions.ExecuteMaintenanceOperation,
        HostBridgeActionKind.ReconcileMaintenanceServicing => HostBridgeActions.ReconcileMaintenanceServicing,
        HostBridgeActionKind.RunDefenderAction => HostBridgeActions.RunDefenderAction,
        HostBridgeActionKind.ExecuteWinGetUpdates => HostBridgeActions.ExecuteWinGetUpdates,
        HostBridgeActionKind.ReconcileSoftwareUpdates => HostBridgeActions.ReconcileSoftwareUpdates,
        HostBridgeActionKind.RecoverInterruptedSoftwareUpdate => HostBridgeActions.RecoverInterruptedSoftwareUpdate,
        HostBridgeActionKind.OpenNativeWindowsTool => HostBridgeActions.OpenNativeWindowsTool,
        _ => null
    };

    /// <summary>
    /// Validates and dispatches one incoming WebView message. Returns immediately without
    /// blocking the caller (UI dispatcher) for any background read or mutating action.
    /// </summary>
    public Task DispatchAsync(string? sourceUri, string rawJson)
    {
        if (IsDisposed)
        {
            return Task.CompletedTask;
        }

        // Phase 1: Validate origin, size, rate limit, JSON schema, and typed action allowlist ONCE.
        ValidatedWebMessage validated = _hostSecurity.ValidateAndParseWebMessage(sourceUri, rawJson);
        if (!validated.IsValid || validated.Request is null)
        {
            if (!string.IsNullOrEmpty(validated.ImmediateErrorResponseJson))
            {
                DeliverOnUiIfAlive(validated.ImmediateErrorResponseJson);
            }
            return Task.CompletedTask;
        }

        BridgeExecutionLane lane = ClassifyExecutionLane(validated.ActionKind);
        if (lane == BridgeExecutionLane.InlineFast)
        {
            if (!TryEnterActiveExecution())
            {
                return Task.CompletedTask;
            }
            try
            {
                string resp = _hostSecurity.ExecuteValidatedRequest(validated, _shutdownCts.Token);
                DeliverOnUiIfAlive(resp);
            }
            finally
            {
                ExitActiveExecution();
            }
            return Task.CompletedTask;
        }

        if (lane == BridgeExecutionLane.BackgroundRead)
        {
            lock (_sync)
            {
                if (!_acceptingWork || IsDisposed)
                {
                    return Task.CompletedTask;
                }
            }

            int currentPending = Interlocked.Increment(ref _pendingReads);
            if (currentPending > _maxPendingReads)
            {
                Interlocked.Decrement(ref _pendingReads);
                string busyJson = WebViewHostSecurity.BuildBusyErrorResponse(
                    validated.Request.Action,
                    validated.RequestId,
                    "Host busy: too many concurrent read requests are already pending.");
                DeliverOnUiIfAlive(busyJson);
                return Task.CompletedTask;
            }

            return TrackBackgroundTask(RunBackgroundReadAsync(validated));
        }

        // BackgroundMutating lane: prevent duplicate concurrent execution & bound pending queue.
        string? dedupeKey = GetDeduplicationKey(validated.ActionKind);
        lock (_sync)
        {
            if (!_acceptingWork || IsDisposed)
            {
                return Task.CompletedTask;
            }

            if (dedupeKey is not null && _inFlightMutatingKeys.Contains(dedupeKey))
            {
                string dupJson = WebViewHostSecurity.BuildBusyErrorResponse(
                    validated.Request.Action,
                    validated.RequestId,
                    $"An identical '{validated.Request.Action}' operation is already in progress.");
                DeliverOnUiIfAlive(dupJson);
                return Task.CompletedTask;
            }

            if (_pendingMutations >= _maxPendingMutations)
            {
                string busyJson = WebViewHostSecurity.BuildBusyErrorResponse(
                    validated.Request.Action,
                    validated.RequestId,
                    "Host busy: too many state-changing requests are already queued.");
                DeliverOnUiIfAlive(busyJson);
                return Task.CompletedTask;
            }

            _pendingMutations++;
            if (dedupeKey is not null)
            {
                _inFlightMutatingKeys.Add(dedupeKey);
            }
        }

        return TrackBackgroundTask(RunBackgroundMutationAsync(validated, dedupeKey));
    }

    private Task TrackBackgroundTask(Task task)
    {
        lock (_sync)
        {
            _inFlightTasks.Add(task);
        }

        _ = task.ContinueWith(
            static (completed, state) =>
            {
                var self = (WebViewBridgeDispatcher)state!;
                lock (self._sync)
                {
                    self._inFlightTasks.Remove(completed);
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return task;
    }

    private bool TryEnterActiveExecution()
    {
        lock (_sync)
        {
            if (!_acceptingWork || IsDisposed || _shutdownCts.IsCancellationRequested)
            {
                return false;
            }

            _activeExecutingHandlers++;
            _activeExecutionIdle.Reset();
            return true;
        }
    }

    private void ExitActiveExecution()
    {
        Action? deferredToRun = null;
        lock (_sync)
        {
            _activeExecutingHandlers = Math.Max(0, _activeExecutingHandlers - 1);
            if (_activeExecutingHandlers == 0)
            {
                _activeExecutionIdle.Set();
                if (_deferredServiceDisposal is not null)
                {
                    deferredToRun = _deferredServiceDisposal;
                    _deferredServiceDisposal = null;
                }
            }
        }

        if (deferredToRun is not null && Interlocked.Exchange(ref _serviceDisposalExecuted, 1) == 0)
        {
            // Run deferred service teardown on a background thread once the last active handler exits.
            _ = Task.Run(deferredToRun);
        }
    }

    private async Task RunBackgroundReadAsync(ValidatedWebMessage validated)
    {
        bool acquired = false;
        try
        {
            await _readGate.WaitAsync(_shutdownCts.Token).ConfigureAwait(false);
            acquired = true;

            if (!TryEnterActiveExecution())
            {
                return;
            }

            try
            {
                string responseJson = await Task.Run(
                    () => _hostSecurity.ExecuteValidatedRequest(validated, _shutdownCts.Token),
                    _shutdownCts.Token).ConfigureAwait(false);

                DeliverOnUiIfAlive(responseJson);
            }
            finally
            {
                ExitActiveExecution();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown; suppress late delivery.
        }
        catch (Exception ex)
        {
            string errJson = WebViewHostSecurity.BuildBusyErrorResponse(
                validated.Request!.Action,
                validated.RequestId,
                $"Request failed unexpectedly: {ex.Message}");
            DeliverOnUiIfAlive(errJson);
        }
        finally
        {
            if (acquired)
            {
                _readGate.Release();
            }
            Interlocked.Decrement(ref _pendingReads);
        }
    }

    private async Task RunBackgroundMutationAsync(ValidatedWebMessage validated, string? dedupeKey)
    {
        bool acquired = false;
        try
        {
            await _mutationGate.WaitAsync(_shutdownCts.Token).ConfigureAwait(false);
            acquired = true;

            if (!TryEnterActiveExecution())
            {
                return;
            }

            try
            {
                string responseJson = await Task.Run(
                    () => _hostSecurity.ExecuteValidatedRequest(validated, _shutdownCts.Token),
                    _shutdownCts.Token).ConfigureAwait(false);

                DeliverOnUiIfAlive(responseJson);
            }
            finally
            {
                ExitActiveExecution();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown; suppress late delivery.
        }
        catch (Exception ex)
        {
            string errJson = WebViewHostSecurity.BuildBusyErrorResponse(
                validated.Request!.Action,
                validated.RequestId,
                $"Operation failed unexpectedly: {ex.Message}");
            DeliverOnUiIfAlive(errJson);
        }
        finally
        {
            if (acquired)
            {
                _mutationGate.Release();
            }
            lock (_sync)
            {
                _pendingMutations = Math.Max(0, _pendingMutations - 1);
                if (dedupeKey is not null)
                {
                    _inFlightMutatingKeys.Remove(dedupeKey);
                }
            }
        }
    }

    private void DeliverOnUiIfAlive(string responseJson)
    {
        if (IsDisposed)
        {
            return;
        }

        if (_uiDispatcher.CheckAccess())
        {
            TryInvokeSinkSafe(responseJson);
            return;
        }

        _uiDispatcher.Post(() => TryInvokeSinkSafe(responseJson));
    }

    private void TryInvokeSinkSafe(string responseJson)
    {
        if (IsDisposed)
        {
            return;
        }

        try
        {
            _deliverResponseOnUiThread(responseJson);
        }
        catch
        {
            // Ignore transient WebView teardown races.
        }
    }

    /// <summary>
    /// R-011B-04: Safe, bounded, deadlock-free shutdown with ownership-aware service disposal.
    /// 1. Atomically closes admission so no new request or queued mutation can start.
    /// 2. Cancels UI callbacks (beforeDrainCancelUi) and queued/cancellable handlers BEFORE waiting,
    ///    preventing UI-dispatcher deadlocks when a background handler was awaiting a UI dialog.
    /// 3. Waits up to <paramref name="drainTimeout"/> for currently executing handlers to finish.
    /// 4. If all active handlers drained, executes <paramref name="disposeOwnedServices"/> immediately;
    ///    if non-cancellable work is still active, defers disposal until the last active handler exits
    ///    so running background handlers can NEVER access already-disposed services.
    /// </summary>
    public HostServiceTeardownResult ShutdownAndDisposeOwnedServices(
        TimeSpan drainTimeout,
        Func<PersistenceShutdownResult?> disposeOwnedServices,
        Action? beforeDrainCancelUi = null)
    {
        ArgumentNullException.ThrowIfNull(disposeOwnedServices);

        lock (_sync)
        {
            _acceptingWork = false;
        }
        Interlocked.Exchange(ref _disposed, 1);

        try { beforeDrainCancelUi?.Invoke(); } catch { }
        try { _shutdownCts.Cancel(); } catch { }

        TimeSpan effectiveTimeout = drainTimeout < TimeSpan.Zero ? TimeSpan.Zero : drainTimeout;
        bool drained = _activeExecutionIdle.Wait(effectiveTimeout);

        bool disposeNow = false;
        lock (_sync)
        {
            if (_activeExecutingHandlers == 0)
            {
                drained = true;
                disposeNow = Interlocked.Exchange(ref _serviceDisposalExecuted, 1) == 0;
            }
            else
            {
                drained = false;
                _deferredServiceDisposal = () =>
                {
                    try { _ = disposeOwnedServices(); } catch { }
                };
            }
        }

        if (disposeNow)
        {
            PersistenceShutdownResult? persistenceResult = null;
            try
            {
                persistenceResult = disposeOwnedServices();
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"[VERGIL] Owned service disposal encountered an error: {ex.Message}");
            }

            return new HostServiceTeardownResult(
                AllBackgroundWorkDrained: true,
                ServicesDisposedImmediately: true,
                DeferredDisposalArmed: false,
                PersistenceShutdown: persistenceResult);
        }

        return new HostServiceTeardownResult(
            AllBackgroundWorkDrained: drained,
            ServicesDisposedImmediately: false,
            DeferredDisposalArmed: true,
            PersistenceShutdown: null);
    }

    public async Task<bool> ShutdownAsync(TimeSpan timeout)
    {
        lock (_sync)
        {
            _acceptingWork = false;
        }
        Interlocked.Exchange(ref _disposed, 1);
        try { _shutdownCts.Cancel(); } catch { }

        Task[] snapshot;
        lock (_sync)
        {
            snapshot = _inFlightTasks.ToArray();
        }

        if (snapshot.Length == 0)
        {
            return true;
        }

        try
        {
            await Task.WhenAll(snapshot).WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _acceptingWork = false;
        }
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { _shutdownCts.Cancel(); } catch { }

        // Bounded non-deadlocking wait on active execution idle signal (never waiting indefinitely on UI thread).
        try
        {
            _activeExecutionIdle.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Bounded shutdown drain; never hang UI teardown indefinitely.
        }
    }
}

/// <summary>
/// Shared production composition and teardown coordinator used directly by MainWindow (R-011B-01 / R-011B-03 / R-011B-04).
/// Allows deterministic runtime verification of the exact production wiring without duplicating logic in tests.
/// </summary>
public static class DesktopHostComposition
{
    public static MaintenanceService CreateProductionMaintenanceService(
        IElevatedDiagnosticsClient elevatedClient,
        IDiagnosticsService? diagnosticsService,
        IPersistenceStore persistenceStore,
        INotificationService? notificationService,
        IPrivilegedMutationAuthorizer? mutationAuthorizer,
        IServicingOperationCoordinator servicingCoordinator,
        IServicingProcessInspector? processInspector = null)
    {
        ArgumentNullException.ThrowIfNull(elevatedClient);
        ArgumentNullException.ThrowIfNull(persistenceStore);
        ArgumentNullException.ThrowIfNull(servicingCoordinator);

        // R-011B-01: Production composition ALWAYS supplies the authenticated read-only elevated evidence provider.
        IServicingReconciliationEvidenceProvider evidenceProvider = new ElevatedServicingEvidenceProvider(elevatedClient);

        return new MaintenanceService(
            elevatedClient: elevatedClient,
            diagnosticsService: diagnosticsService,
            persistenceStore: persistenceStore,
            activitySink: persistenceStore,
            notificationService: notificationService,
            mutationAuthorizer: mutationAuthorizer,
            servicingCoordinator: servicingCoordinator,
            processInspector: processInspector,
            evidenceProvider: evidenceProvider,
            requireDurableServicingPersistence: true);
    }

    public static HostServiceTeardownResult ExecuteProductionTeardown(
        WebViewBridgeDispatcher bridgeDispatcher,
        IReadOnlyList<IDisposable> orderedHostServices,
        IPersistenceStore persistenceStore,
        Action? beforeDrainCancelUi = null,
        Action<PersistenceShutdownResult>? onUncleanPersistenceShutdown = null,
        TimeSpan? bridgeDrainTimeout = null,
        TimeSpan? persistenceShutdownTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(bridgeDispatcher);
        ArgumentNullException.ThrowIfNull(orderedHostServices);
        ArgumentNullException.ThrowIfNull(persistenceStore);

        TimeSpan effectiveBridgeTimeout = bridgeDrainTimeout ?? TimeSpan.FromSeconds(2);
        TimeSpan effectivePersistenceTimeout = persistenceShutdownTimeout ?? TimeSpan.FromSeconds(2);

        return bridgeDispatcher.ShutdownAndDisposeOwnedServices(
            effectiveBridgeTimeout,
            disposeOwnedServices: () =>
            {
                foreach (IDisposable service in orderedHostServices)
                {
                    try { service.Dispose(); } catch { }
                }

                // R-011B-03: Record shutdown intent without assuming flush completion, then inspect actual
                // PersistenceShutdownResult rather than discarding unclean shutdown outcomes.
                PersistenceWriteResult shutdownEventWrite = persistenceStore.TryRecordEvent(new ActivityEventCreateRequest(
                    ActivityCategory.System,
                    ActivitySeverity.Info,
                    "app:shutdown",
                    "VERGIL shutting down",
                    "Stopping desktop services and flushing local SQLite storage.",
                    ActivityResult.Info));
                if (!shutdownEventWrite.Succeeded)
                {
                    Trace.TraceWarning($"[VERGIL] Shutdown activity event could not be queued: {shutdownEventWrite.Error}");
                }

                PersistenceShutdownResult shutdownResult;
                try
                {
                    shutdownResult = persistenceStore.ShutdownAsync(effectivePersistenceTimeout).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    shutdownResult = new PersistenceShutdownResult(
                        CleanShutdown: false,
                        TimedOut: false,
                        FailedWriteCount: 1,
                        UnflushedReliableCount: 0,
                        DroppedTelemetryBatches: persistenceStore.DroppedTelemetryBatchCount,
                        Error: $"Persistence shutdown threw: {ex.Message}");
                }

                if (!shutdownResult.CleanShutdown)
                {
                    Trace.TraceWarning(
                        $"[VERGIL] Unclean SQLite persistence shutdown: timedOut={shutdownResult.TimedOut}, " +
                        $"failedWrites={shutdownResult.FailedWriteCount}, unflushedReliable={shutdownResult.UnflushedReliableCount}, " +
                        $"error={shutdownResult.Error}");
                    try { onUncleanPersistenceShutdown?.Invoke(shutdownResult); } catch { }
                }

                try { persistenceStore.Dispose(); } catch { }
                return shutdownResult;
            },
            beforeDrainCancelUi: beforeDrainCancelUi);
    }
}
