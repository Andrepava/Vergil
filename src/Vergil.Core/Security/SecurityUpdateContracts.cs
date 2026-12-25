using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Vergil.Core.Security;

public enum SecurityOperationKind
{
    DefenderSignatureUpdate,
    DefenderQuickScan,
    WinGetPackageUpdate
}

public enum SecurityOperationStatus
{
    NotRun,
    Running,
    Completed,
    PartiallyCompleted,
    RestartRequired,
    Skipped,
    Failed,
    Unavailable,
    Inconclusive,
    /// <summary>
    /// A WinGet update timed out, lost process acknowledgement, left active installer descendants,
    /// or failed durable terminal persistence. Never reported as Completed or automatically retried (V-10).
    /// </summary>
    PendingReconciliation
}

/// <summary>
/// Explicit durable execution and reconciliation state machine for WinGet software updates (V-10).
/// Kept strictly separate from privileged Windows servicing operations.
/// </summary>
public enum SoftwareUpdateReconciliationState
{
    /// <summary>Update intent durably persisted in SQLite strictly before process dispatch.</summary>
    IntentPersisted,

    /// <summary>Dispatch boundary entered; WinGet process launch is in progress.</summary>
    Dispatching,

    /// <summary>WinGet process started with recorded identity (PID + creation time).</summary>
    Running,

    /// <summary>Wait window expired while WinGet or its installer descendants may still be active; never force-killed.</summary>
    TimedOutPendingReconciliation,

    /// <summary>Lost process acknowledgement or communication/observation failure after entering dispatch.</summary>
    CommunicationOrObservationFailed,

    /// <summary>Process disappeared without trustworthy terminal evidence, installer descendant remained active, or terminal commit failed.</summary>
    IndeterminatePendingReconciliation,

    /// <summary>Confirmed launch failure strictly before any WinGet process started.</summary>
    ConfirmedLaunchFailure,

    /// <summary>Confirmed terminal completion with trustworthy exit and fresh package-version verification.</summary>
    Completed,

    /// <summary>Confirmed terminal completion requiring a manual Windows restart.</summary>
    RestartRequired,

    /// <summary>Confirmed terminal skip (already up to date, pinned, or cancelled by user/installer).</summary>
    Skipped,

    /// <summary>Confirmed terminal failure with verified process exit.</summary>
    Failed,

    /// <summary>Process exited cleanly with no active descendants, but fresh version evidence was unavailable or differed from target.</summary>
    Inconclusive,

    /// <summary>
    /// User explicitly acknowledged an interrupted WinGet operation and cleared the update lock
    /// after fresh backend eligibility verification and native desktop confirmation (011C-R3).
    /// Distinct from Completed: installer outcome remains unverified.
    /// </summary>
    UserAcknowledgedLockCleared
}

public static class SoftwareUpdateReconciliationStateExtensions
{
    public static bool IsUnresolved(this SoftwareUpdateReconciliationState state) => state is
        SoftwareUpdateReconciliationState.IntentPersisted
        or SoftwareUpdateReconciliationState.Dispatching
        or SoftwareUpdateReconciliationState.Running
        or SoftwareUpdateReconciliationState.TimedOutPendingReconciliation
        or SoftwareUpdateReconciliationState.CommunicationOrObservationFailed
        or SoftwareUpdateReconciliationState.IndeterminatePendingReconciliation;
}

public sealed record TrackedUpdateProcessIdentity(
    int ProcessId,
    long CreationTime100ns,
    string? ExecutableName = null,
    string? ImagePath = null);

/// <summary>
/// Durable SQLite record for WinGet software update intent, process/descendant identity,
/// and restart reconciliation (V-10). Unknown/unobserved fields remain null rather than fabricated.
/// </summary>
public sealed record DurableSoftwareUpdateOperationRecord(
    string OperationInstanceId,
    string BatchId,
    string PackageId,
    string PackageName,
    string Source,
    string? InstalledVersionBefore,
    string TargetVersion,
    string? ObservedInstalledVersionAfter,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? DispatchedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    int? ProcessId,
    long? ProcessCreationTime100ns,
    DateTimeOffset? ProcessCreationTimeUtc,
    string? ExpectedExecutablePath,
    IReadOnlyList<TrackedUpdateProcessIdentity> DescendantProcesses,
    SoftwareUpdateReconciliationState ReconciliationState,
    bool IsResolved,
    SecurityOperationStatus? TerminalStatus,
    int? ExitCode,
    bool RestartRequired,
    string? TerminalEvidence,
    string? Reason,
    bool DescendantEvidenceCorrupted = false,
    bool ProcessTreeObservationIncomplete = false,
    int? BootId = null,
    DateTimeOffset? RecoveryTimestampUtc = null,
    bool RebootEvidenceRequired = false,
    bool RebootEvidenceEstablished = false,
    bool RecoveryEligible = false,
    string? RecoveryBlockedReason = null,
    UpdateRecoveryReason? RecoveryReason = null,
    WindowsRestartDisposition RestartDisposition = WindowsRestartDisposition.None);

public enum UpdateRecoveryReason
{
    InstallerActive, InspectionUnavailable, RebootRequired, BacklogUnavailable, BatchRunning, NativeUnavailable, PersistenceFailed
}

public sealed record SoftwareUpdateReconcileResponse(
    bool Attempted,
    int? RemainingUnresolvedCount,
    int ResolvedCount,
    string Message,
    bool? TargetVersionVerified = null);

public sealed record WinGetRestartNotice(
    string OperationInstanceId, string PackageId, string TargetVersion,
    WindowsRestartDisposition Disposition, bool RebootVerified);

public sealed record InterruptedUpdateRecoveryResponse(
    bool Cleared,
    bool CancelledByUser,
    string OperationInstanceId,
    string? PackageId,
    bool RebootEvidenceRequired,
    bool RebootEvidenceEstablished,
    string Message,
    UpdateRecoveryReason? RecoveryReason = null,
    bool AuditWriteFailed = false);

public static class SecurityActionIds
{
    public const string DefenderUpdateSignatures = "defender:updateSignatures";
    public const string DefenderQuickScan = "defender:quickScan";

    public static readonly IReadOnlySet<string> AllDefenderActions = new HashSet<string>(StringComparer.Ordinal)
    {
        DefenderUpdateSignatures,
        DefenderQuickScan
    };

    public static readonly IReadOnlySet<string> ApprovedWinGetSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "winget",
        "msstore"
    };
}

public sealed record WinGetCapabilityInfo(
    bool IsAvailable,
    string? Version,
    string? ExecutablePath,
    IReadOnlyList<string> ConfiguredSources,
    string? UnavailableReason = null,
    string? PackageFullName = null,
    string? TrustVerificationSummary = null,
    bool RevocationCheckedOnline = false,
    bool DirectExecutionWithheld = false,
    string? DirectExecutionWithheldReason = null);

public sealed record WinGetAvailableUpdate(
    string Name,
    string PackageId,
    string InstalledVersion,
    string AvailableVersion,
    string Source,
    bool IsAmbiguous = false,
    string? AmbiguityReason = null,
    WinGetOutcomeReason? SelectionReason = null,
    string? RetryOperationId = null)
{
    public bool Selectable => !IsAmbiguous && SelectionReason is null or WinGetOutcomeReason.InUse;
}

public enum WinGetOutcomeReason
{
    NoInstaller, Integrity, NotApplicable, InUse, Pinned, Cancelled, Busy, Agreements,
    DifferentVersion, ReportedSuccess, HistoryUnavailable
}

public sealed record WinGetDiscoveryResult(
    DateTimeOffset DiscoveredAtUtc,
    bool Succeeded,
    WinGetCapabilityInfo Capability,
    IReadOnlyList<WinGetAvailableUpdate> Updates,
    int UnknownVersionCount,
    int PinnedOrFilteredCount,
    string Summary,
    string? ErrorMessage = null);

public sealed record WinGetSelectedPackageRequest(
    [property: JsonPropertyName("packageId")] string PackageId,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("targetVersion")] string TargetVersion,
    [property: JsonPropertyName("retryOperationId")] string? RetryOperationId = null);

public sealed record SecurityOperationProgress(
    bool IsRunning,
    SecurityOperationKind? ActiveKind,
    string? ActiveLabel,
    int CompletedCount,
    int TotalCount,
    int? ProgressPercent,
    string? StatusMessage,
    DateTimeOffset? StartedAtUtc,
    IReadOnlyDictionary<string, string>? BatchSummary = null);

public sealed record SecurityOperationResult(
    long Id,
    SecurityOperationKind OperationKind,
    string TargetId,
    string DisplayName,
    SecurityOperationStatus Status,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    long DurationMs,
    bool UsedElevation,
    int? ExitCode,
    string? InstalledVersionBefore,
    string? TargetVersion,
    string? InstalledVersionAfter,
    bool RestartRequired,
    string DataSource,
    string Summary,
    IReadOnlyList<string> Details,
    string? RawOutputExcerpt = null,
    SoftwareUpdateReconciliationState? ReconciliationState = null)
{
    public WindowsRestartDisposition RestartDisposition { get; init; } =
        RestartRequired ? WinGetOutputParser.RestartFromExitCode(ExitCode) : WindowsRestartDisposition.None;

    // Presentation only. Never upgrade the recorded status or infer a restart from historical text.
    public WinGetOutcomeReason? WinGetReason
    {
        get
        {
            if (OperationKind != SecurityOperationKind.WinGetPackageUpdate || RestartRequired
                || ReconciliationState == SoftwareUpdateReconciliationState.UserAcknowledgedLockCleared) return null;
            if (Status != SecurityOperationStatus.Inconclusive)
                return WinGetOutputParser.OutcomeReason(Status, ExitCode);
            if (!string.IsNullOrWhiteSpace(InstalledVersionAfter) && !string.IsNullOrWhiteSpace(TargetVersion)
                && !string.Equals(InstalledVersionAfter, TargetVersion, StringComparison.OrdinalIgnoreCase))
                return WinGetOutcomeReason.DifferentVersion;
            // An unrecognized exit-zero result is also inconclusive. Require the established
            // positive classification before attributing an installation report to WinGet.
            if (ExitCode == 0 && TargetVersion is not null && InstalledVersionAfter is null
                && RawOutputExcerpt is not null && !RawOutputExcerpt.EndsWith("...[truncated]", StringComparison.Ordinal)
                && WinGetOutputParser.ClassifyWinGetUpgradeResult(TargetId, TargetVersion, 0, RawOutputExcerpt, null)
                    .Status == SecurityOperationStatus.Completed)
                return WinGetOutcomeReason.ReportedSuccess;
            return null;
        }
    }
}

public sealed record DefenderActionAvailability(
    bool CanUpdateSignatures,
    bool CanRunQuickScan,
    string? DisabledReason,
    bool ElevatedFallbackAvailable = false,
    string? ElevatedFallbackUnavailableReason = null);

public sealed record SecurityAndUpdatesStateSnapshot(
    DefenderStatus? DefenderStatus,
    DefenderActionAvailability DefenderAvailability,
    WinGetCapabilityInfo WinGetCapability,
    WinGetDiscoveryResult? LatestWinGetDiscovery,
    SecurityOperationProgress Progress,
    IReadOnlyList<SecurityOperationResult> RecentResults,
    IReadOnlyList<DurableSoftwareUpdateOperationRecord>? UnresolvedWinGetOperations = null,
    string? WinGetBacklogReadError = null,
    IReadOnlyList<WinGetRestartNotice>? WinGetRestartNotices = null);

public sealed record SecurityActionStartResponse(
    bool Started,
    string Message);

public static partial class SecurityUpdateValidator
{
    public const int MaxPackagesPerBatch = 20;

    public static bool HasDefenderCompletionEvidence(bool quickScan, DefenderStatus before, DefenderStatus after,
        DateTimeOffset started)
    {
        if (!after.DefenderProviderQuerySucceeded) return false;
        DateTimeOffset? previous = quickScan ? before.LastQuickScanUtc : before.SignatureLastUpdatedUtc;
        DateTimeOffset? current = quickScan ? after.LastQuickScanUtc : after.SignatureLastUpdatedUtc;
        // Defender timestamps may have only second precision.
        bool fresh = current >= started.AddSeconds(-1) && current <= after.CapturedAtUtc.AddSeconds(1)
            && (previous is null || current > previous);
        if (quickScan)
            return fresh && after.LastQuickScanStartedUtc >= started.AddSeconds(-1)
                && after.LastQuickScanStartedUtc <= current
                && after.LastQuickScanStartedUtc != before.LastQuickScanStartedUtc;
        return fresh || (!string.IsNullOrEmpty(before.SignatureVersion)
            && !string.IsNullOrEmpty(after.SignatureVersion) && after.SignatureVersion != before.SignatureVersion);
    }

    public static DefenderActionAvailability EvaluateDefenderAvailability(DefenderStatus? status)
    {
        if (status is null)
        {
            return new DefenderActionAvailability(
                false, false,
                "Refresh Microsoft Defender status first before running security actions.",
                ElevatedFallbackAvailable: false,
                ElevatedFallbackUnavailableReason: "Refresh Defender status and verify active protection before retrying.");
        }

        if (status.ProtectionState == DefenderProtectionState.Active)
        {
            bool hasContradictoryProduct = status.RegisteredProducts.Any(p =>
            {
                SecurityProductProtectionStatus prot = DefenderStatus.ResolveEffectiveProtectionStatus(p);
                return prot == SecurityProductProtectionStatus.Unknown
                    || (prot == SecurityProductProtectionStatus.Enabled
                        && DefenderStatus.ResolveEffectiveIdentity(p) != SecurityProductIdentityKind.MicrosoftDefender);
            });
            bool prerequisitesEstablished = status.DefenderProviderQuerySucceeded
                && status.SecurityCenterQuerySucceeded
                && status.ServiceEnabled == true
                && status.AntivirusEnabled == true
                && status.RealTimeProtectionEnabled == true
                && !hasContradictoryProduct
                && DefenderStatus.ClassifyState(status.ServiceEnabled, status.AntivirusEnabled,
                    status.RealTimeProtectionEnabled, status.RunningMode, status.RegisteredProducts,
                    status.SecurityCenterQuerySucceeded, status.DefenderProviderQuerySucceeded).State == DefenderProtectionState.Active;

            if (!prerequisitesEstablished)
            {
                return new DefenderActionAvailability(
                    false, false,
                    "Disabled: Microsoft Defender prerequisites could not be positively verified. Use native Windows Security directly for manual scans or definition updates.",
                    ElevatedFallbackAvailable: false,
                    ElevatedFallbackUnavailableReason: "Refresh Defender status and verify active protection before retrying.");
            }

            return new DefenderActionAvailability(
                true, true, null, ElevatedFallbackAvailable: true);
        }

        return status.ProtectionState switch
        {
            DefenderProtectionState.ReplacedByThirdParty => new DefenderActionAvailability(
                false, false,
                "Disabled: a third-party antivirus product is actively managing system protection. VERGIL never enables Microsoft Defender or modifies third-party antivirus settings.",
                ElevatedFallbackAvailable: false,
                ElevatedFallbackUnavailableReason: "Refresh Defender status and verify active protection before retrying."),
            DefenderProtectionState.Passive => new DefenderActionAvailability(
                false, false,
                "Disabled: Microsoft Defender is running in passive mode alongside another security product. VERGIL never alters Defender mode or policies.",
                ElevatedFallbackAvailable: false,
                ElevatedFallbackUnavailableReason: "Refresh Defender status and verify active protection before retrying."),
            DefenderProtectionState.Disabled => new DefenderActionAvailability(
                false, false,
                "Disabled: Microsoft Defender real-time protection is currently turned off. VERGIL never enables Defender automatically; open native Windows Security if you want to inspect settings.",
                ElevatedFallbackAvailable: false,
                ElevatedFallbackUnavailableReason: "Refresh Defender status and verify active protection before retrying."),
            DefenderProtectionState.UnknownOrContradictory => new DefenderActionAvailability(
                false, false,
                "Disabled: antivirus status is uncertain or contradictory between Windows providers. Open native Windows Security directly to verify protection status and run actions manually.",
                ElevatedFallbackAvailable: false,
                ElevatedFallbackUnavailableReason: "Refresh Defender status and verify active protection before retrying."),
            _ => new DefenderActionAvailability(
                false, false,
                status.UnavailableReason ?? "Disabled: Microsoft Defender status is currently unavailable. Open native Windows Security directly if needed.",
                ElevatedFallbackAvailable: false,
                ElevatedFallbackUnavailableReason: "Refresh Defender status and verify active protection before retrying.")
        };
    }

    public static bool IsValidPackageId(string? packageId)
    {
        if (string.IsNullOrWhiteSpace(packageId)) return false;
        string trimmed = packageId.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.Contains('\u2026')
            || trimmed.StartsWith('-'))
        {
            return false;
        }
        return PackageIdRegex().IsMatch(trimmed);
    }

    public static bool IsValidTargetVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return false;
        string trimmed = version.Trim();
        if (trimmed.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.Contains('\u2026')
            || trimmed.StartsWith('-')
            || trimmed.StartsWith('<')
            || trimmed.StartsWith('>'))
        {
            return false;
        }
        return TargetVersionRegex().IsMatch(trimmed);
    }

    public static bool IsApprovedSource(string? source) =>
        !string.IsNullOrWhiteSpace(source)
        && SecurityActionIds.ApprovedWinGetSources.Contains(source.Trim());

    public static string? ValidateSelectedBatch(IReadOnlyList<WinGetSelectedPackageRequest>? packages)
    {
        if (packages is null || packages.Count == 0 || packages.Count > MaxPackagesPerBatch)
            return $"Select between 1 and {MaxPackagesPerBatch} packages to update.";

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages)
        {
            string? error = ValidateSelectedPackage(package);
            if (error is not null) return error;
            if (!ids.Add(package.PackageId.Trim()))
                return $"Select only one source and target version for package '{package.PackageId}'.";
        }
        return null;
    }

    public static string? ValidateSelectedPackage(WinGetSelectedPackageRequest? pkg)
    {
        if (pkg is null)
        {
            return "Package selection entry cannot be null.";
        }
        if (!IsValidPackageId(pkg.PackageId))
        {
            return $"Invalid or ambiguous WinGet package ID '{pkg.PackageId}'.";
        }
        if (!IsApprovedSource(pkg.Source))
        {
            return $"WinGet source '{pkg.Source}' is not in the approved sources list (winget, msstore).";
        }
        if (!IsValidTargetVersion(pkg.TargetVersion))
        {
            return $"Invalid or ambiguous target version '{pkg.TargetVersion}' for package '{pkg.PackageId}'.";
        }
        return null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+\-]{1,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageIdRegex();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+\-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex TargetVersionRegex();
}

public interface ISecurityUpdateService : IDisposable
{
    SecurityAndUpdatesStateSnapshot GetStateSnapshot();
    DefenderStatus RefreshDefenderStatus();
    WinGetDiscoveryResult DiscoverWinGetUpdates();
    SecurityActionStartResponse StartDefenderAction(string actionId, bool confirmed);
    SecurityActionStartResponse StartWinGetUpdates(IReadOnlyList<WinGetSelectedPackageRequest> packages, bool confirmed);

    /// <summary>
    /// Explicit, strictly read-only reconciliation for unresolved WinGet update operations (V-10).
    /// Inspects tracked process/descendant identities and probes fresh installed package versions;
    /// never automatically retries updates or forcibly terminates processes.
    /// </summary>
    SoftwareUpdateReconcileResponse ReconcileSoftwareUpdates(string? operationInstanceId = null) =>
        new(false, 0, 0, "Software update reconciliation is not supported by this service.");

    /// <summary>
    /// Controlled, user-confirmed recovery path for clearing an interrupted WinGet update lock (011C-R3).
    /// Requires fresh backend reconciliation, strict eligibility verification (including subsequent Windows
    /// reboot evidence when process identity is missing or corrupted), native desktop confirmation, and
    /// durable SQLite commitment before releasing protection. Never retries, terminates, or reboots.
    /// </summary>
    InterruptedUpdateRecoveryResponse AcknowledgeAndClearInterruptedUpdateLock(string operationInstanceId, bool confirmed) =>
        new(false, false, operationInstanceId ?? string.Empty, null, false, false,
            "Interrupted update recovery is not supported by this service.");
}
