namespace Vergil.Core.Models;

/// <summary>
/// Distinguishes implementation, hardware, and runtime availability states without fabricating readings.
/// </summary>
public enum FeatureImplementationState
{
    NotImplemented,
    Unavailable,
    Unsupported,
    Available
}

/// <summary>
/// Describes the current availability state of a VERGIL subsystem.
/// </summary>
public sealed record SubsystemCapability(
    string SubsystemKey,
    string DisplayName,
    FeatureImplementationState State,
    string Summary);
