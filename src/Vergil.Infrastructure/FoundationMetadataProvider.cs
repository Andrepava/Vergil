using Vergil.Core.Contracts;
using Vergil.Core.Models;

namespace Vergil.Infrastructure;

/// <summary>
/// Provides honest foundation-stage metadata before LibreHardwareMonitor, SQLite,
/// and Windows native integrations are implemented in future milestones.
/// </summary>
public sealed class FoundationMetadataProvider : IApplicationMetadataProvider
{
    public ApplicationMetadata GetApplicationMetadata()
    {
        SectionDescriptor[] sections =
        [
            new(NavigationSection.Dashboard, "dashboard", "Dashboard", FeatureImplementationState.NotImplemented),
            new(NavigationSection.Hardware, "hardware", "Hardware", FeatureImplementationState.NotImplemented),
            new(NavigationSection.Diagnostics, "diagnostics", "Diagnostics", FeatureImplementationState.NotImplemented),
            new(NavigationSection.Maintenance, "maintenance", "Maintenance", FeatureImplementationState.NotImplemented),
            new(NavigationSection.SecurityAndUpdates, "security", "Security & Updates", FeatureImplementationState.NotImplemented),
            new(NavigationSection.ActivityLog, "activity", "Activity Log", FeatureImplementationState.NotImplemented),
            new(NavigationSection.Settings, "settings", "Settings", FeatureImplementationState.NotImplemented)
        ];

        SubsystemCapability[] subsystems =
        [
            new("hardware-monitoring", "Hardware Monitoring", FeatureImplementationState.NotImplemented,
                "Sensor integration (planned: LibreHardwareMonitor) is not implemented in this foundation release."),
            new("system-diagnostics", "System Diagnostics", FeatureImplementationState.NotImplemented,
                "Read-only Windows diagnostic workflows are not implemented in this foundation release."),
            new("system-maintenance", "System Maintenance", FeatureImplementationState.NotImplemented,
                "Confirmed cleanup and repair workflows are disabled and not implemented in this foundation release."),
            new("security-updates", "Security & Updates", FeatureImplementationState.NotImplemented,
                "Microsoft Defender and WinGet integrations are disabled and not implemented in this foundation release."),
            new("local-persistence", "Local Activity & History Storage", FeatureImplementationState.NotImplemented,
                "Local database persistence (planned: SQLite) is not implemented in this foundation release.")
        ];

        return new ApplicationMetadata(
            ProductName: "VERGIL",
            Description: "Hardware Monitoring & System Management",
            MilestoneStage: "Application Foundation",
            HostRuntime: ".NET 10 / WPF / WebView2",
            IsMonitoringImplemented: false,
            IsDiagnosticsImplemented: false,
            IsMaintenanceImplemented: false,
            IsSecurityUpdatesImplemented: false,
            Sections: sections,
            Subsystems: subsystems);
    }
}
