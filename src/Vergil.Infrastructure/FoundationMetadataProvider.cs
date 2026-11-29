using Vergil.Core.Contracts;
using Vergil.Core.Models;

namespace Vergil.Infrastructure;

/// <summary>
/// Provides accurate runtime application metadata and subsystem availability states.
/// </summary>
public sealed class FoundationMetadataProvider : IApplicationMetadataProvider
{
    public ApplicationMetadata GetApplicationMetadata()
    {
        SectionDescriptor[] sections =
        [
            new(NavigationSection.Dashboard, "dashboard", "Dashboard", FeatureImplementationState.Available),
            new(NavigationSection.Hardware, "hardware", "Hardware", FeatureImplementationState.Available),
            new(NavigationSection.Diagnostics, "diagnostics", "Diagnostics", FeatureImplementationState.NotImplemented),
            new(NavigationSection.Maintenance, "maintenance", "Maintenance", FeatureImplementationState.NotImplemented),
            new(NavigationSection.SecurityAndUpdates, "security", "Security & Updates", FeatureImplementationState.Available),
            new(NavigationSection.ActivityLog, "activity", "Activity Log", FeatureImplementationState.NotImplemented),
            new(NavigationSection.Settings, "settings", "Settings", FeatureImplementationState.Available)
        ];

        SubsystemCapability[] subsystems =
        [
            new("hardware-monitoring", "Hardware Monitoring", FeatureImplementationState.Available,
                "Standard Monitoring (standard-user Windows APIs) with optional UAC-elevated Advanced Monitoring via Vergil.Elevated."),
            new("system-diagnostics", "System Diagnostics", FeatureImplementationState.NotImplemented,
                "Read-only Windows diagnostic workflows are not implemented yet."),
            new("system-maintenance", "System Maintenance", FeatureImplementationState.NotImplemented,
                "Confirmed cleanup and repair workflows are disabled and not implemented yet."),
            new("security-updates", "Security & Updates", FeatureImplementationState.Available,
                "Read-only Microsoft Defender status active; scans, signature updates, and WinGet updates remain unimplemented."),
            new("local-persistence", "Local Activity & History Storage", FeatureImplementationState.NotImplemented,
                "SQLite persistence (required for 24h/7d history and activity logs) is not implemented yet.")
        ];

        return new ApplicationMetadata(
            ProductName: "VERGIL",
            Description: "Hardware Monitoring & System Management",
            MilestoneStage: "Controlled Elevation & Advanced Monitoring",
            HostRuntime: ".NET 10 / WPF / WebView2",
            IsMonitoringImplemented: true,
            IsDiagnosticsImplemented: false,
            IsMaintenanceImplemented: false,
            IsSecurityUpdatesImplemented: true,
            Sections: sections,
            Subsystems: subsystems);
    }
}
