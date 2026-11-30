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
            new(NavigationSection.Maintenance, "maintenance", "Maintenance", FeatureImplementationState.Available),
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
            new("system-maintenance", "System Maintenance", FeatureImplementationState.Available,
                "Previewed, explicitly confirmed temporary files cleanup, Recycle Bin emptying, and detached elevated Windows servicing (DISM /StartComponentCleanup, DISM /RestoreHealth, SFC /scannow)."),
            new("security-updates", "Security & Updates", FeatureImplementationState.Available,
                "Microsoft Defender status, manual signature updates & quick scans (with third-party AV guardrails), and standard-user WinGet software update discovery & confirmed installation."),
            new("local-persistence", "Local Activity & History Storage", FeatureImplementationState.Available,
                "Local SQLite (WAL) persistence active under LocalApplicationData: 30-second telemetry history (7d retention), diagnostics, maintenance, security/updates, and Activity Log (90d retention).")
        ];

        return new ApplicationMetadata(
            ProductName: "VERGIL",
            Description: "Hardware Monitoring & System Management",
            MilestoneStage: "Settings, Notifications & System Integration",
            HostRuntime: ".NET 10 / WPF / WebView2",
            IsMonitoringImplemented: true,
            IsDiagnosticsImplemented: true,
            IsMaintenanceImplemented: true,
            IsSecurityUpdatesImplemented: true,
            Sections: sections,
            Subsystems: subsystems);
    }
}
