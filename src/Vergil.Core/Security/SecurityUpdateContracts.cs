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
    Inconclusive
}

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
    string? UnavailableReason = null);

public sealed record WinGetAvailableUpdate(
    string Name,
    string PackageId,
    string InstalledVersion,
    string AvailableVersion,
    string Source,
    bool IsAmbiguous = false,
    string? AmbiguityReason = null);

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
    [property: JsonPropertyName("targetVersion")] string TargetVersion);

public sealed record SecurityOperationProgress(
    bool IsRunning,
    SecurityOperationKind? ActiveKind,
    string? ActiveLabel,
    int CompletedCount,
    int TotalCount,
    int? ProgressPercent,
    string? StatusMessage,
    DateTimeOffset? StartedAtUtc);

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
    string? RawOutputExcerpt = null);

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
    IReadOnlyList<SecurityOperationResult> RecentResults);

public sealed record SecurityActionStartResponse(
    bool Started,
    string Message);

public static partial class SecurityUpdateValidator
{
    public const int MaxPackagesPerBatch = 20;

    public const string ElevatedDefenderWithheldReason =
        "Elevated Microsoft Defender fallback is intentionally withheld in this release because PowerShell command-provider provenance is not independently verified. Standard-user execution is attempted when Defender is active; run administrative scans or updates directly in Windows Security if standard-user access is denied.";

    public static DefenderActionAvailability EvaluateDefenderAvailability(DefenderStatus? status)
    {
        if (status is null)
        {
            return new DefenderActionAvailability(
                false, false,
                "Refresh Microsoft Defender status first before running security actions.",
                ElevatedFallbackAvailable: false,
                ElevatedFallbackUnavailableReason: ElevatedDefenderWithheldReason);
        }

        return status.ProtectionState switch
        {
            DefenderProtectionState.Active => new DefenderActionAvailability(
                true, true, null,
                ElevatedFallbackAvailable: false,
                ElevatedFallbackUnavailableReason: ElevatedDefenderWithheldReason),
            DefenderProtectionState.ReplacedByThirdParty => new DefenderActionAvailability(
                false, false,
                "Disabled: a third-party antivirus product is actively managing system protection. VERGIL never enables Microsoft Defender or modifies third-party antivirus settings.",
                ElevatedFallbackAvailable: false,
                ElevatedFallbackUnavailableReason: ElevatedDefenderWithheldReason),
            DefenderProtectionState.Passive => new DefenderActionAvailability(
                false, false,
                "Disabled: Microsoft Defender is running in passive mode alongside another security product. VERGIL never alters Defender mode or policies.",
                ElevatedFallbackAvailable: false,
                ElevatedFallbackUnavailableReason: ElevatedDefenderWithheldReason),
            DefenderProtectionState.Disabled => new DefenderActionAvailability(
                false, false,
                "Disabled: Microsoft Defender real-time protection is currently turned off. VERGIL never enables Defender automatically.",
                ElevatedFallbackAvailable: false,
                ElevatedFallbackUnavailableReason: ElevatedDefenderWithheldReason),
            _ => new DefenderActionAvailability(
                false, false,
                status.UnavailableReason ?? "Disabled: Microsoft Defender status is currently unavailable.",
                ElevatedFallbackAvailable: false,
                ElevatedFallbackUnavailableReason: ElevatedDefenderWithheldReason)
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
}
