namespace Vergil.Core.Models;

/// <summary>
/// Represents the seven primary sections of the VERGIL desktop application.
/// </summary>
public enum NavigationSection
{
    Dashboard,
    Hardware,
    Diagnostics,
    Maintenance,
    SecurityAndUpdates,
    ActivityLog,
    Settings
}

/// <summary>
/// Describes a navigable application section and its current foundation status.
/// </summary>
public sealed record SectionDescriptor(
    NavigationSection Section,
    string RouteKey,
    string Title,
    FeatureImplementationState ImplementationState);
