using System.Diagnostics;
using Vergil.Core.Contracts;
using Vergil.Core.Telemetry;

namespace Vergil.Core.Services;

/// <summary>
/// Centralized, single-instance hardware monitoring loop with non-overlapping 2-second sampling,
/// one-time hardware inventory discovery, bounded in-memory history, and graceful cancellation.
/// </summary>
public sealed class HardwareMonitoringService : IHardwareMonitoringService
{
    public const int DefaultSamplingIntervalMs = 2000;

    private readonly IHardwareTelemetryProvider _provider;
    private readonly TelemetryHistoryTracker _historyTracker;
    private readonly int _samplingIntervalMs;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _sampleGate = new(1, 1);
    private readonly object _stateSync = new();

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private HardwareInventory? _inventory;
    private TelemetrySnapshotEnvelope? _latestSnapshot;
    private ProcessTelemetry? _latestProcesses;
    private MonitoringServiceState _state = MonitoringServiceState.Stopped;
    private long _sampleSequence;
    private int _disposed;

    public HardwareMonitoringService(
        IHardwareTelemetryProvider provider,
        int samplingIntervalMs = DefaultSamplingIntervalMs,
        int maxHistorySamples = TelemetryHistoryTracker.DefaultMaxSamples)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (samplingIntervalMs < 250)
        {
            throw new ArgumentOutOfRangeException(nameof(samplingIntervalMs), "Sampling interval must be at least 250 ms.");
        }

        _provider = provider;
        _samplingIntervalMs = samplingIntervalMs;
        _historyTracker = new TelemetryHistoryTracker(maxHistorySamples);
    }

    public event EventHandler<TelemetrySnapshotEnvelope>? SnapshotUpdated;

    public int SamplingIntervalMs => _samplingIntervalMs;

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

    public TelemetryHistoryResponse GetHistory(string range) => _historyTracker.QueryRange(range);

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
                _samplingIntervalMs,
                _historyTracker,
                cancellationToken);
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
        catch
        {
            State = MonitoringServiceState.Error;
            return null;
        }
        finally
        {
            _sampleGate.Release();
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

            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_samplingIntervalMs));
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await ExecuteSingleCycleAsync(cancellationToken).ConfigureAwait(false);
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
