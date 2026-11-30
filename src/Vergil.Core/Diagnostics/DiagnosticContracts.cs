namespace Vergil.Core.Diagnostics;

public enum DiagnosticDomain
{
    System,
    Storage,
    Integrity,
    Power
}

public enum DiagnosticCheckSpeed
{
    Quick,
    Comprehensive
}

public enum DiagnosticCheckStatus
{
    NotRun,
    Running,
    Passed,
    FindingsDetected,
    Failed,
    Cancelled,
    Unavailable,
    Inconclusive
}

public static class DiagnosticCheckIds
{
    public const string SystemInfo = "system:info";
    public const string SystemPendingRestart = "system:pendingRestart";
    public const string SystemStartupApps = "system:startupApps";
    public const string SystemEventErrors = "system:eventErrors";

    public const string StorageHealthSmart = "storage:healthSmart";
    public const string StorageCapacityAndFs = "storage:capacityAndFs";
    public const string StorageChkdskReadOnly = "storage:chkdskReadOnly";

    public const string IntegritySfcVerifyOnly = "integrity:sfcVerifyOnly";
    public const string IntegrityDismCheckHealth = "integrity:dismCheckHealth";
    public const string IntegrityDismScanHealth = "integrity:dismScanHealth";
    public const string IntegrityDismAnalyzeStore = "integrity:dismAnalyzeStore";

    public const string PowerBatteryHealth = "power:batteryHealth";
    public const string PowerBatteryReport = "power:batteryReport";
    public const string PowerDiagnosticEvents = "power:powerEvents";

    public static readonly IReadOnlySet<string> AllAllowed = new HashSet<string>(StringComparer.Ordinal)
    {
        SystemInfo,
        SystemPendingRestart,
        SystemStartupApps,
        SystemEventErrors,
        StorageHealthSmart,
        StorageCapacityAndFs,
        StorageChkdskReadOnly,
        IntegritySfcVerifyOnly,
        IntegrityDismCheckHealth,
        IntegrityDismScanHealth,
        IntegrityDismAnalyzeStore,
        PowerBatteryHealth,
        PowerBatteryReport,
        PowerDiagnosticEvents
    };
}

public sealed record DiagnosticCheckDefinition(
    string CheckId,
    DiagnosticDomain Domain,
    string DisplayName,
    string Description,
    DiagnosticCheckSpeed Speed,
    bool RequiresElevation,
    bool RequiresVolumeSelection,
    bool IsServicingOperation,
    string? CaveatNote = null);

public sealed record DiagnosticFinding(
    string Title,
    string Detail,
    string Severity, // "Info", "Warning", "Error"
    string? Recommendation = null);

public sealed record DiagnosticCheckResult(
    long Id,
    string RunGroupId,
    string CheckId,
    DiagnosticDomain Domain,
    string DisplayName,
    DiagnosticCheckStatus Status,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    long DurationMs,
    bool UsedElevation,
    int? ExitCode,
    string DataSource,
    string Summary,
    IReadOnlyList<DiagnosticFinding> Findings,
    string? RawOutputExcerpt = null,
    string? ReportFilePath = null);

public sealed record DiagnosticRunProgress(
    bool IsRunning,
    string? ActiveRunGroupId,
    string? ActiveCheckId,
    string? ActiveCheckName,
    bool ActiveCheckIsServicing,
    bool CancellationRequested,
    int CompletedCount,
    int TotalCount,
    string? StatusMessage,
    DateTimeOffset? StartedAtUtc);

public sealed record DiagnosticsStateSnapshot(
    IReadOnlyList<DiagnosticCheckDefinition> Catalog,
    DiagnosticRunProgress Progress,
    IReadOnlyDictionary<string, DiagnosticCheckResult> LatestByCheckId,
    IReadOnlyList<DiagnosticCheckResult> RecentResults);

public sealed record DiagnosticRunStartRequest(
    IReadOnlyList<string> CheckIds,
    string? VolumeLetter = null);

public sealed record DiagnosticRunStartResponse(
    bool Started,
    string? RunGroupId,
    string Message);

public sealed record DiagnosticCancelResponse(
    bool Accepted,
    bool DeferredForServicing,
    string Message);

public sealed record BatteryReportExportResult(
    bool Exported,
    bool Canceled,
    string? FilePath,
    string Message);

public static class DiagnosticCatalog
{
    public static readonly IReadOnlyList<DiagnosticCheckDefinition> Definitions =
    [
        new(
            DiagnosticCheckIds.SystemInfo,
            DiagnosticDomain.System,
            "Windows Version & Installation",
            "Reads Windows edition, DisplayVersion, build/UBR, architecture, installation date, and system uptime.",
            DiagnosticCheckSpeed.Quick,
            RequiresElevation: false,
            RequiresVolumeSelection: false,
            IsServicingOperation: false),

        new(
            DiagnosticCheckIds.SystemPendingRestart,
            DiagnosticDomain.System,
            "Pending Restart Indicators",
            "Inspects read-only Windows Servicing (CBS), Windows Update, PendingFileRenameOperations, and computer rename flags.",
            DiagnosticCheckSpeed.Quick,
            RequiresElevation: false,
            RequiresVolumeSelection: false,
            IsServicingOperation: false),

        new(
            DiagnosticCheckIds.SystemStartupApps,
            DiagnosticDomain.System,
            "Startup Applications Inventory",
            "Read-only inventory of HKCU/HKLM Run keys and Startup folders with Windows StartupApproved enabled/disabled states.",
            DiagnosticCheckSpeed.Quick,
            RequiresElevation: false,
            RequiresVolumeSelection: false,
            IsServicingOperation: false),

        new(
            DiagnosticCheckIds.SystemEventErrors,
            DiagnosticDomain.System,
            "System Errors, Shutdowns & Hardware Events",
            "Reviews Critical and Error Windows Event Log entries (last 7 days), including unexpected shutdowns (Event 41/6008/1001) and WHEA/storage hardware errors.",
            DiagnosticCheckSpeed.Quick,
            RequiresElevation: false,
            RequiresVolumeSelection: false,
            IsServicingOperation: false),

        new(
            DiagnosticCheckIds.StorageHealthSmart,
            DiagnosticDomain.Storage,
            "Physical Drive Health & SMART",
            "Assesses physical drives using Windows Storage health status, SMART availability, drive temperatures, wear, and operating hours.",
            DiagnosticCheckSpeed.Quick,
            RequiresElevation: false,
            RequiresVolumeSelection: false,
            IsServicingOperation: false,
            CaveatNote: "Uses elevated SMART/NVMe IOCTL metrics automatically when Advanced Monitoring is active; otherwise uses standard-user Windows storage health."),

        new(
            DiagnosticCheckIds.StorageCapacityAndFs,
            DiagnosticDomain.Storage,
            "Volume Capacity, File System & Dirty Bit",
            "Analyzes logical volume capacity, free space thresholds, file system format, and NTFS dirty-bit status (when elevated).",
            DiagnosticCheckSpeed.Quick,
            RequiresElevation: false,
            RequiresVolumeSelection: false,
            IsServicingOperation: false,
            CaveatNote: "Dirty-bit inspection via fsutil requires administrator privileges; capacity and file system analysis run under standard privileges."),

        new(
            DiagnosticCheckIds.StorageChkdskReadOnly,
            DiagnosticDomain.Storage,
            "Read-Only Volume Check (CHKDSK)",
            "Runs strictly read-only chkdsk.exe on a user-selected local fixed volume without repair, dismount, or restart flags.",
            DiagnosticCheckSpeed.Comprehensive,
            RequiresElevation: true,
            RequiresVolumeSelection: true,
            IsServicingOperation: false,
            CaveatNote: "Read-only CHKDSK on a mounted active volume (such as C:) may report transient false positives because files are changing while the check runs. No repairs or dismounts are ever performed."),

        new(
            DiagnosticCheckIds.IntegritySfcVerifyOnly,
            DiagnosticDomain.Integrity,
            "System File Verification (SFC /verifyonly)",
            "Verifies integrity of protected Windows system files in strictly read-only mode (never runs /scannow or modifies files).",
            DiagnosticCheckSpeed.Comprehensive,
            RequiresElevation: true,
            RequiresVolumeSelection: false,
            IsServicingOperation: true,
            CaveatNote: "Comprehensive Windows servicing scan (typically 2-5 minutes). Servicing processes are never forcibly terminated once started."),

        new(
            DiagnosticCheckIds.IntegrityDismCheckHealth,
            DiagnosticDomain.Integrity,
            "Windows Image Quick Check (DISM /CheckHealth)",
            "Quick read-only check for already-recorded Windows component store corruption flags.",
            DiagnosticCheckSpeed.Quick,
            RequiresElevation: true,
            RequiresVolumeSelection: false,
            IsServicingOperation: true),

        new(
            DiagnosticCheckIds.IntegrityDismScanHealth,
            DiagnosticDomain.Integrity,
            "Windows Image Deep Scan (DISM /ScanHealth)",
            "Comprehensive read-only scan of the Windows component store for corruption (never invokes /RestoreHealth).",
            DiagnosticCheckSpeed.Comprehensive,
            RequiresElevation: true,
            RequiresVolumeSelection: false,
            IsServicingOperation: true,
            CaveatNote: "Comprehensive Windows servicing scan (may take several minutes). Servicing processes are never forcibly terminated once started."),

        new(
            DiagnosticCheckIds.IntegrityDismAnalyzeStore,
            DiagnosticDomain.Integrity,
            "Component Store Analysis (DISM /AnalyzeComponentStore)",
            "Read-only WinSxS component store size analysis and cleanup recommendation (never runs cleanup).",
            DiagnosticCheckSpeed.Comprehensive,
            RequiresElevation: true,
            RequiresVolumeSelection: false,
            IsServicingOperation: true),

        new(
            DiagnosticCheckIds.PowerBatteryHealth,
            DiagnosticDomain.Power,
            "Battery Capacity, Wear & Cycle Assessment",
            "Assesses design capacity, full charge capacity, wear percentage, and cycle count when battery hardware is present.",
            DiagnosticCheckSpeed.Quick,
            RequiresElevation: false,
            RequiresVolumeSelection: false,
            IsServicingOperation: false),

        new(
            DiagnosticCheckIds.PowerBatteryReport,
            DiagnosticDomain.Power,
            "Windows Battery Report (powercfg /batteryreport)",
            "Generates an official Windows HTML battery report inside VERGIL's local reports folder with optional explicit user export.",
            DiagnosticCheckSpeed.Quick,
            RequiresElevation: false,
            RequiresVolumeSelection: false,
            IsServicingOperation: false),

        new(
            DiagnosticCheckIds.PowerDiagnosticEvents,
            DiagnosticDomain.Power,
            "Power & Battery Diagnostic Events",
            "Reviews recent Windows Kernel-Power, Power-Troubleshooter, ACPI, and battery diagnostic events (last 7 days).",
            DiagnosticCheckSpeed.Quick,
            RequiresElevation: false,
            RequiresVolumeSelection: false,
            IsServicingOperation: false)
    ];

    public static DiagnosticCheckDefinition? Find(string checkId) =>
        Definitions.FirstOrDefault(d => d.CheckId.Equals(checkId, StringComparison.Ordinal));

    /// <summary>
    /// Validates and normalizes a Windows local volume letter (accepts "C" or "C:" only).
    /// Rejects paths, flags, traversal, UNC shares, or arbitrary arguments.
    /// </summary>
    public static bool TryNormalizeVolumeLetter(string? raw, out string normalizedDrive)
    {
        normalizedDrive = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        char letter;
        if (trimmed.Length == 1)
        {
            letter = trimmed[0];
        }
        else if (trimmed.Length == 2 && trimmed[1] == ':')
        {
            letter = trimmed[0];
        }
        else
        {
            return false;
        }

        if (letter is (< 'A' or > 'Z') and (< 'a' or > 'z'))
        {
            return false;
        }

        normalizedDrive = $"{char.ToUpperInvariant(letter)}:";
        return true;
    }
}

public interface IDiagnosticsService : IDisposable
{
    DiagnosticsStateSnapshot GetStateSnapshot();
    DiagnosticRunStartResponse StartChecks(DiagnosticRunStartRequest request);
    DiagnosticCancelResponse CancelActiveRun();
    string? GetLatestBatteryReportPath();
}
