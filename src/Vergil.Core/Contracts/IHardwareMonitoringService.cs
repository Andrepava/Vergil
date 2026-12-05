using Vergil.Core.Telemetry;
using Vergil.Core.Persistence;

namespace Vergil.Core.Contracts;

/// <summary>
/// Platform-specific hardware discovery and sampling provider invoked sequentially by the centralized monitoring service.
/// </summary>
public interface IHardwareTelemetryProvider : IDisposable
{
    HardwareInventory DiscoverInventory(CancellationToken cancellationToken);

    FullMonitoringCycleResult CollectSample(
        HardwareInventory inventory,
        long sampleSequence,
        int samplingIntervalMs,
        TelemetryHistoryTracker historyTracker,
        CancellationToken cancellationToken);
}

/// <summary>
/// Single centralized background hardware monitoring service shared across all UI views.
/// </summary>
public interface IHardwareMonitoringService : IAsyncDisposable, IDisposable
{
    event EventHandler<TelemetrySnapshotEnvelope>? SnapshotUpdated;

    MonitoringServiceState State { get; }

    int SamplingIntervalMs { get; }

    bool SetSamplingIntervalSeconds(int intervalSeconds);

    Task StartAsync(CancellationToken cancellationToken = default);

    Task StopAsync();

    TelemetrySnapshotEnvelope? GetLatestSnapshot();

    ProcessTelemetry? GetLatestProcesses();

    TelemetryHistoryResponse GetHistory(string range);

    void ClearSessionHistory();

    Task<ClearDataResult> ClearTelemetryHistoryAsync(IPersistenceStore store, TimeSpan? timeout, CancellationToken cancellationToken) =>
        store.ClearTelemetryHistoryAsync(timeout, cancellationToken, ClearSessionHistory);
}
