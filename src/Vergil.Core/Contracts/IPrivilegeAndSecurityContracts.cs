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
/// Authenticated, strictly allowlisted elevated diagnostic job client backed by Vergil.Elevated.
/// </summary>
public interface IElevatedDiagnosticsClient
{
    bool IsElevatedHelperConnected { get; }

    /// <summary>
    /// Ensures the trusted Vergil.Elevated helper is running and authenticated via Vergil.Launcher.
    /// Reuses an existing connected session without prompting again; never alters Standard Monitoring mode.
    /// </summary>
    bool EnsureElevatedForDiagnostics(out string? failureReason);

    bool TryStartDiagnosticJob(
        string operation,
        string? volumeLetter,
        out ElevatedDiagnosticJobStartPayload? payload,
        out string? error);

    bool TryPollDiagnosticJob(
        string jobId,
        out ElevatedDiagnosticJobStatusPayload? payload,
        out string? error);

    bool TryCancelDiagnosticJob(
        string jobId,
        out ElevatedDiagnosticCancelPayload? payload,
        out string? error);
}

/// <summary>
/// Strictly read-only Microsoft Defender status provider (standard user first, elevated helper fallback only when necessary).
/// </summary>
public interface IDefenderStatusProvider
{
    DefenderStatus GetDefenderStatus();
}
