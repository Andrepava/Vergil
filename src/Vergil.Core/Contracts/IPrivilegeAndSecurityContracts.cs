using Vergil.Core.Privilege;
using Vergil.Core.Security;

namespace Vergil.Core.Contracts;

/// <summary>
/// Coordinates switching between Standard Monitoring (default) and Advanced Monitoring (opt-in elevated helper),
/// while enforcing trusted deployment validation and graceful fallback on denied elevation or missing prerequisites.
/// </summary>
public interface IMonitoringModeController : IDisposable
{
    MonitoringModeStatus GetStatus();
    MonitoringModeStatus SetMode(MonitoringModeChangeRequest request);
    AdvancedSensorSnapshotPayload? TrySampleAdvancedSensors();
    DefenderStatus? TryQueryElevatedDefenderStatus();
}

/// <summary>
/// Strictly read-only Microsoft Defender status provider (standard user first, elevated helper fallback only when necessary).
/// </summary>
public interface IDefenderStatusProvider
{
    DefenderStatus GetDefenderStatus();
}
