namespace Vergil.Core.Security;

public enum DefenderProtectionState
{
    Active,
    Passive,
    ReplacedByThirdParty,
    Disabled,
    Unavailable
}

public sealed record RegisteredAntivirusProduct(
    string DisplayName,
    bool IsEnabled,
    bool IsUpToDate,
    bool IsWindowsDefender);

/// <summary>
/// Strictly read-only Microsoft Defender and Windows Security Center antivirus status snapshot.
/// Never triggers scans, signature updates, or protection setting modifications.
/// </summary>
public sealed record DefenderStatus(
    DateTimeOffset CapturedAtUtc,
    DefenderProtectionState ProtectionState,
    string Summary,
    string? RunningMode,
    bool? ServiceEnabled,
    bool? AntivirusEnabled,
    bool? RealTimeProtectionEnabled,
    bool? BehaviorMonitorEnabled,
    bool? TamperProtected,
    string? SignatureVersion,
    DateTimeOffset? SignatureLastUpdatedUtc,
    DateTimeOffset? LastQuickScanUtc,
    DateTimeOffset? LastFullScanUtc,
    IReadOnlyList<RegisteredAntivirusProduct> RegisteredProducts,
    string DataSource,
    bool UsedElevatedAccess,
    string? UnavailableReason = null)
{
    /// <summary>
    /// Classifies Microsoft Defender protection state honestly without emitting false "unprotected"
    /// alerts when a third-party antivirus product is actively managing system protection.
    /// </summary>
    public static (DefenderProtectionState State, string Summary) ClassifyState(
        bool? serviceEnabled,
        bool? antivirusEnabled,
        bool? realTimeEnabled,
        string? runningMode,
        IReadOnlyList<RegisteredAntivirusProduct> registeredProducts)
    {
        bool hasActiveThirdPartyAv = registeredProducts.Any(p => !p.IsWindowsDefender && p.IsEnabled);
        string mode = (runningMode ?? string.Empty).Trim();

        if (mode.Contains("Passive", StringComparison.OrdinalIgnoreCase))
        {
            return (
                DefenderProtectionState.Passive,
                hasActiveThirdPartyAv
                    ? "Microsoft Defender is in passive mode alongside an active third-party antivirus."
                    : "Microsoft Defender is running in passive mode.");
        }

        if (realTimeEnabled == true && serviceEnabled != false && antivirusEnabled != false)
        {
            return (
                DefenderProtectionState.Active,
                "Microsoft Defender real-time protection is active.");
        }

        if (hasActiveThirdPartyAv)
        {
            return (
                DefenderProtectionState.ReplacedByThirdParty,
                "Microsoft Defender is inactive because a third-party antivirus product is actively registered with Windows Security Center.");
        }

        if (serviceEnabled == false || antivirusEnabled == false || realTimeEnabled == false
            || mode.Equals("Not running", StringComparison.OrdinalIgnoreCase))
        {
            return (
                DefenderProtectionState.Disabled,
                "Microsoft Defender real-time protection is disabled and no active third-party antivirus was reported.");
        }

        return (
            DefenderProtectionState.Unavailable,
            "Microsoft Defender status could not be conclusively determined.");
    }

    /// <summary>
    /// Decodes the Windows SecurityCenter2 AntiVirusProduct.productState bitmask.
    /// Bits 12..15 (0xF000): 0x1 = enabled/active; bits 4..7 (0x00F0): 0x0 = definitions up to date.
    /// </summary>
    public static (bool IsEnabled, bool IsUpToDate) DecodeSecurityCenterProductState(uint productState)
    {
        uint scannerState = (productState >> 12) & 0xFu;
        uint defState = (productState >> 4) & 0xFu;
        bool isEnabled = scannerState == 0x1u;
        bool isUpToDate = defState == 0x0u;
        return (isEnabled, isUpToDate);
    }
}
