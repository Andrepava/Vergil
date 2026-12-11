using System.Diagnostics;
using Vergil.Core.Contracts;
using Vergil.Core.Persistence;
using Vergil.Core.Telemetry;

namespace Vergil.Core.Services;

/// <summary>
/// Centralized, single-instance hardware monitoring loop with non-overlapping 2-second sampling,
/// one-time hardware inventory discovery, bounded in-memory history, optional 30-second SQLite
/// persistence with state-change event logging, and graceful cancellation.
/// </summary>
public sealed class HardwareMonitoringService : IHardwareMonitoringService
{
    public const int DefaultSamplingIntervalMs = 2000;
    public static readonly TimeSpan DefaultPersistenceInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RetentionCheckInterval = TimeSpan.FromHours(1);

    private readonly IHardwareTelemetryProvider _provider;
    private readonly TelemetryHistoryTracker _historyTracker;
    private readonly IPersistenceStore? _persistenceStore;
    private readonly TimeSpan _persistenceInterval;
    private int _samplingIntervalMs;
    private PeriodicTimer? _activeTimer;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _sampleGate = new(1, 1);
    private readonly object _stateSync = new();

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private HardwareInventory? _inventory;
    private TelemetrySnapshotEnvelope? _latestSnapshot;
    private ProcessTelemetry? _latestProcesses;
    private MonitoringServiceState _state = MonitoringServiceState.Stopped;
    private MonitoringServiceState? _lastLoggedState;
    private DateTimeOffset _lastPersistedUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRetentionCheckUtc = DateTimeOffset.UtcNow;
    private bool _hydratedFromStore;
    private long _sampleSequence;
    private int _disposed;

    public HardwareMonitoringService(
        IHardwareTelemetryProvider provider,
        int samplingIntervalMs = DefaultSamplingIntervalMs,
        int maxHistorySamples = TelemetryHistoryTracker.DefaultMaxSamples,
        IPersistenceStore? persistenceStore = null,
        TimeSpan? persistenceInterval = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (samplingIntervalMs < 250)
        {
            throw new ArgumentOutOfRangeException(nameof(samplingIntervalMs), "Sampling interval must be at least 250 ms.");
        }

        _provider = provider;
        _samplingIntervalMs = samplingIntervalMs;
        _persistenceStore = persistenceStore;
        _persistenceInterval = persistenceInterval ?? DefaultPersistenceInterval;
        _historyTracker = new TelemetryHistoryTracker(maxHistorySamples);

        TryHydrateHistoryFromPersistence();
    }

    public event EventHandler<TelemetrySnapshotEnvelope>? SnapshotUpdated;

    public int SamplingIntervalMs => Volatile.Read(ref _samplingIntervalMs);

    public bool SetSamplingIntervalSeconds(int intervalSeconds)
    {
        if (intervalSeconds is not (2 or 5 or 10))
        {
            return false;
        }

        int newMs = intervalSeconds * 1000;
        int previousMs = Interlocked.Exchange(ref _samplingIntervalMs, newMs);
        if (previousMs == newMs)
        {
            return true;
        }

        lock (_stateSync)
        {
            try
            {
                if (_activeTimer is not null)
                {
                    _activeTimer.Period = TimeSpan.FromMilliseconds(newMs);
                }
            }
            catch (ObjectDisposedException)
            {
                // Timer was disposed during shutdown.
            }
        }

        return true;
    }

    public MonitoringServiceState State
    {
        get
        {
            lock (_stateSync)
            {
                return _state;
            }
        }
        private set
        {
            lock (_stateSync)
            {
                _state = value;
            }
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loopTask is not null && !_loopTask.IsCompleted)
            {
                return;
            }

            State = MonitoringServiceState.Initializing;
            _loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            CancellationToken loopToken = _loopCts.Token;

            _loopTask = Task.Run(() => RunMonitoringLoopAsync(loopToken), CancellationToken.None);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_loopCts is not null)
            {
                try
                {
                    await _loopCts.CancelAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // Already disposed during shutdown.
                }
            }

            if (_loopTask is not null)
            {
                try
                {
                    await _loopTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected on graceful cancellation.
                }
            }

            _loopCts?.Dispose();
            _loopCts = null;
            _loopTask = null;
            State = MonitoringServiceState.Stopped;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public TelemetrySnapshotEnvelope? GetLatestSnapshot()
    {
        lock (_stateSync)
        {
            return _latestSnapshot;
        }
    }

    public ProcessTelemetry? GetLatestProcesses()
    {
        lock (_stateSync)
        {
            return _latestProcesses;
        }
    }

    public TelemetryHistoryResponse GetHistory(string range)
    {
        string normalized = (range ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is "24h" or "7d" && _persistenceStore is not null)
        {
            return _persistenceStore.QueryPersistedHistory(normalized);
        }

        return _historyTracker.QueryRange(normalized);
    }

    public void ClearSessionHistory()
    {
        _historyTracker.Clear();
    }

    public async Task<ClearDataResult> ClearTelemetryHistoryAsync(IPersistenceStore store, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        // A sampling cycle appends to session history and then enqueues persistence. Capture
        // both boundaries between cycles, releasing the gate as soon as the clear is queued.
        await _sampleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task<ClearDataResult> pending;
        try
        {
            pending = store.ClearTelemetryHistoryAsync(timeout, cancellationToken, _historyTracker.CaptureClearBoundary());
        }
        finally { _sampleGate.Release(); }

        return await pending.ConfigureAwait(false);
    }

    private void TryHydrateHistoryFromPersistence()
    {
        if (_hydratedFromStore || _persistenceStore is null)
        {
            return;
        }

        _hydratedFromStore = true;
        try
        {
            IReadOnlyList<HistorySamplePoint> recent = _persistenceStore.LoadRecentHistoryPoints(TimeSpan.FromHours(1));
            if (recent.Count > 0)
            {
                TelemetryHistoryResponse persistedMeta = _persistenceStore.QueryPersistedHistory("1h");
                _historyTracker.HydrateFromPersistedPoints(
                    recent,
                    integratedGpuName: persistedMeta.IntegratedGpuName,
                    dedicatedGpuName: persistedMeta.DedicatedGpuName,
                    primaryGpuName: persistedMeta.PrimaryGpuName,
                    gpuNamesByDeviceId: persistedMeta.GpuNamesByDeviceId);
            }
        }
        catch
        {
            // Never allow SQLite read errors to block monitoring startup.
        }
    }

    /// <summary>
    /// Executes a single guarded sampling cycle without overlapping any in-flight cycle.
    /// Exposed internally for deterministic testing.
    /// </summary>
    public async Task<TelemetrySnapshotEnvelope?> ExecuteSingleCycleAsync(CancellationToken cancellationToken)
    {
        if (!await _sampleGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_inventory is null)
            {
                _inventory = _provider.DiscoverInventory(cancellationToken);
            }

            long seq = Interlocked.Increment(ref _sampleSequence);
            var sw = Stopwatch.StartNew();
            FullMonitoringCycleResult result = _provider.CollectSample(
                _inventory,
                seq,
                Volatile.Read(ref _samplingIntervalMs),
                _historyTracker,
                cancellationToken);
            _inventory = result.Snapshot.Inventory;
            sw.Stop();

            double durationMs = result.Snapshot.SamplingDurationMs > 0
                ? result.Snapshot.SamplingDurationMs
                : Math.Round(sw.Elapsed.TotalMilliseconds, 2);

            MonitoringServiceState nextState = result.Snapshot.SensorErrorCount > 0
                ? MonitoringServiceState.Degraded
                : MonitoringServiceState.Running;

            var finalizedSnapshot = result.Snapshot with
            {
                SamplingDurationMs = durationMs,
                ServiceState = nextState
            };

            lock (_stateSync)
            {
                _latestSnapshot = finalizedSnapshot;
                _latestProcesses = result.Processes;
                _state = nextState;
            }

            // Persist validated telemetry at 30-second intervals (and on first cycle) without ever blocking live monitoring.
            TryPersistSnapshotIfDue(finalizedSnapshot);

            // Log monitoring state transitions (Degraded / Error / Recovered) without spamming on unchanged ticks.
            LogMonitoringStateTransitionIfChanged(nextState, finalizedSnapshot.SensorErrorCount);

            try
            {
                SnapshotUpdated?.Invoke(this, finalizedSnapshot);
            }
            catch
            {
                // Isolate subscriber faults from the monitoring loop.
            }

            return finalizedSnapshot;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            State = MonitoringServiceState.Error;
            LogMonitoringStateTransitionIfChanged(MonitoringServiceState.Error, 1, ex.Message);
            return null;
        }
        finally
        {
            _sampleGate.Release();
        }
    }

    private void TryPersistSnapshotIfDue(TelemetrySnapshotEnvelope snapshot)
    {
        if (_persistenceStore is null)
        {
            return;
        }

        try
        {
            if (_lastPersistedUtc == DateTimeOffset.MinValue
                || snapshot.CapturedAtUtc - _lastPersistedUtc >= _persistenceInterval)
            {
                _lastPersistedUtc = snapshot.CapturedAtUtc;
                IReadOnlyList<PersistedTelemetrySample> validated = TelemetryPersistenceExtractor.ExtractValidatedSamples(snapshot);
                _persistenceStore.EnqueueTelemetryBatch(snapshot.CapturedAtUtc, validated);
            }

            if (snapshot.CapturedAtUtc - _lastRetentionCheckUtc >= RetentionCheckInterval)
            {
                _lastRetentionCheckUtc = snapshot.CapturedAtUtc;
                _ = Task.Run(() => _persistenceStore.EnforceRetention(snapshot.CapturedAtUtc));
            }
        }
        catch
        {
            // Persistence faults must never interrupt live monitoring.
        }
    }

    private void LogMonitoringStateTransitionIfChanged(MonitoringServiceState nextState, int sensorErrorCount, string? detail = null)
    {
        if (_persistenceStore is null)
        {
            return;
        }

        MonitoringServiceState? previous;
        lock (_stateSync)
        {
            previous = _lastLoggedState;
            if (previous == nextState)
            {
                return;
            }
            _lastLoggedState = nextState;
        }

        // Do not emit an event on the normal initial startup transition into Running;
        // log degraded/error states and recoveries back to Running.
        if (nextState == MonitoringServiceState.Running)
        {
            if (previous is MonitoringServiceState.Degraded or MonitoringServiceState.Error)
            {
                _persistenceStore.RecordEvent(new ActivityEventCreateRequest(
                    ActivityCategory.Monitoring,
                    ActivitySeverity.Info,
                    "monitoring:recovered",
                    "Hardware monitoring recovered",
                    "All active hardware sensor collectors returned to normal operation.",
                    ActivityResult.Success));
            }
            return;
        }

        if (nextState == MonitoringServiceState.Degraded)
        {
            _persistenceStore.RecordEvent(new ActivityEventCreateRequest(
                ActivityCategory.Monitoring,
                ActivitySeverity.Warning,
                "monitoring:degraded",
                "Hardware monitoring degraded",
                $"One or more sensor collectors reported errors ({sensorErrorCount} sensor error{(sensorErrorCount == 1 ? string.Empty : "s")}). Available sensors continue updating.",
                ActivityResult.Warning,
                detail));
        }
        else if (nextState == MonitoringServiceState.Error)
        {
            _persistenceStore.RecordEvent(new ActivityEventCreateRequest(
                ActivityCategory.Monitoring,
                ActivitySeverity.Critical,
                "monitoring:error",
                "Hardware monitoring cycle failed",
                "A sampling cycle encountered an unexpected error. Monitoring will retry on the next tick.",
                ActivityResult.Failed,
                detail));
        }
    }

    private async Task RunMonitoringLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Discover inventory once on startup off the UI thread.
            _inventory = _provider.DiscoverInventory(cancellationToken);

            // Immediate initial sample so the UI receives real data without waiting 2 seconds.
            await ExecuteSingleCycleAsync(cancellationToken).ConfigureAwait(false);

            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Volatile.Read(ref _samplingIntervalMs)));
            lock (_stateSync)
            {
                _activeTimer = timer;
            }
            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    await ExecuteSingleCycleAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                lock (_stateSync)
                {
                    if (ReferenceEquals(_activeTimer, timer))
                    {
                        _activeTimer = null;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Graceful cancellation.
        }
        catch
        {
            State = MonitoringServiceState.Error;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _provider.Dispose();
        _lifecycleGate.Dispose();
        _sampleGate.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _loopCts?.Cancel();
            _loopTask?.Wait(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // Ignore shutdown exceptions during synchronous disposal.
        }
        finally
        {
            _loopCts?.Dispose();
            _provider.Dispose();
            _lifecycleGate.Dispose();
            _sampleGate.Dispose();
            State = MonitoringServiceState.Stopped;
        }
    }
}
