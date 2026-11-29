namespace Vergil.Core.Models;

/// <summary>
/// Provides read-only application metadata reported by the native host to the local UI.
/// </summary>
public sealed record ApplicationMetadata(
    string ProductName,
    string Description,
    string MilestoneStage,
    string HostRuntime,
    bool IsMonitoringImplemented,
    bool IsDiagnosticsImplemented,
    bool IsMaintenanceImplemented,
    bool IsSecurityUpdatesImplemented,
    IReadOnlyList<SectionDescriptor> Sections,
    IReadOnlyList<SubsystemCapability> Subsystems);
