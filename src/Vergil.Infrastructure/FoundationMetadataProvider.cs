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
            new(NavigationSection.Diagnostics, "diagnostics", "Diagnostics", FeatureImplementationState.Available),
            new(NavigationSection.Maintenance, "maintenance", "Maintenance", FeatureImplementationState.NotImplemented),
            new(NavigationSection.SecurityAndUpdates, "security", "Security & Updates", FeatureImplementationState.Available),
            new(NavigationSection.ActivityLog, "activity", "Activity Log", FeatureImplementationState.Available),
            new(NavigationSection.Settings, "settings", "Settings", FeatureImplementationState.Available)
        ];

        SubsystemCapability[] subsystems =
        [
            new("hardware-monitoring", "Hardware Monitoring", FeatureImplementationState.Available,
                "Standard Monitoring (standard-user Windows APIs) with optional UAC-elevated Advanced Monitoring via Vergil.Launcher / Vergil.Elevated."),
            new("system-diagnostics", "System Diagnostics", FeatureImplementationState.Available,
                "Guided read-only Windows diagnostics across System, Storage, Windows Integrity (SFC /verifyonly, DISM read-only), and Battery & Power with SQLite result persistence."),
            new("system-maintenance", "System Maintenance", FeatureImplementationState.NotImplemented,
                "Confirmed cleanup and repair workflows are disabled and not implemented yet."),
            new("security-updates", "Security & Updates", FeatureImplementationState.Available,
                "Read-only Microsoft Defender status active; scans, signature updates, and WinGet updates remain unimplemented."),
            new("local-persistence", "Local Activity & History Storage", FeatureImplementationState.Available,
                "Local SQLite (WAL) persistence active under LocalApplicationData: 30-second telemetry history (7d retention), diagnostic results, and Activity Log (90d retention) with CSV/TXT/HTML export.")
        ];

        return new ApplicationMetadata(
            ProductName: "VERGIL",
            Description: "Hardware Monitoring & System Management",
            MilestoneStage: "Windows Diagnostics",
            HostRuntime: ".NET 10 / WPF / WebView2",
            IsMonitoringImplemented: true,
            IsDiagnosticsImplemented: true,
            IsMaintenanceImplemented: false,
            IsSecurityUpdatesImplemented: true,
            Sections: sections,
            Subsystems: subsystems);
    }
}
