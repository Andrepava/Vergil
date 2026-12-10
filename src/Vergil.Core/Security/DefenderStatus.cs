namespace Vergil.Core.Security;

public enum DefenderProtectionState
{
    Active,
    Passive,
    ReplacedByThirdParty,
    Disabled,
    Unavailable,
    /// <summary>
    /// Defender and SecurityCenter2 signals are contradictory, incomplete, or include an active
    /// security product whose identity cannot be positively established (V-18).
    /// All VERGIL Defender actions remain disabled in this state.
    /// </summary>
    UnknownOrContradictory
}

public enum SecurityProductIdentityKind
{
    MicrosoftDefender,
    ThirdPartyAntivirus,
    Unknown
}

public enum SecurityProductProtectionStatus
{
    Enabled,
    Disabled,
    Unknown
}

public enum SecurityProductDefinitionStatus
{
    UpToDate,
    OutOfDate,
    Unknown
}

public sealed record DecodedSecurityCenterProductState(
    SecurityProductProtectionStatus ProtectionStatus,
    SecurityProductDefinitionStatus DefinitionStatus,
    bool? IsEnabled,
    bool? IsUpToDate,
    uint? RawProductState,
    string? ParseError = null);

public sealed record RegisteredAntivirusProduct(
    string DisplayName,
    bool? IsEnabled,
    bool? IsUpToDate,
    bool IsWindowsDefender,
    SecurityProductIdentityKind? IdentityKind = null,
    string? InstanceGuid = null,
    string? SignedProductExePath = null,
    string? SignedReportingExePath = null,
    SecurityProductProtectionStatus? ProtectionStatus = null,
    SecurityProductDefinitionStatus? DefinitionStatus = null,
    uint? RawProductState = null,
    string? ProductStateParseError = null);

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
    string? UnavailableReason = null,
    bool SecurityCenterQuerySucceeded = true,
    bool DefenderProviderQuerySucceeded = true,
    DateTimeOffset? LastQuickScanStartedUtc = null)
{
    /// <summary>
    /// Official Windows SecurityCenter2 instanceGuid for Microsoft Defender Antivirus.
    /// </summary>
    public const string MicrosoftDefenderSecurityCenterGuid = "{D68DDC3A-831F-4FAE-9E44-DA132C1ACF46}";

    private static readonly HashSet<string> RecognizedMicrosoftDefenderDisplayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows Defender",
        "Microsoft Defender Antivirus",
        "Microsoft Defender"
    };

    /// <summary>
    /// Establishes security-product identity from supported Windows SecurityCenter2 metadata
    /// (instanceGuid, pathToSignedProductExe, pathToSignedReportingExe) rather than product
    /// display-name substring matching (V-18).
    /// </summary>
    public static (bool IsWindowsDefender, SecurityProductIdentityKind IdentityKind) IdentifySecurityCenterProduct(
        string? displayName,
        string? instanceGuid,
        string? signedProductExePath,
        string? signedReportingExePath)
    {
        string trimmedName = (displayName ?? string.Empty).Trim();
        string trimmedGuid = (instanceGuid ?? string.Empty).Trim();
        string trimmedProductExe = (signedProductExePath ?? string.Empty).Trim();
        string trimmedReportingExe = (signedReportingExePath ?? string.Empty).Trim();

        bool hasGuid = !string.IsNullOrWhiteSpace(trimmedGuid);
        bool hasProductExe = !string.IsNullOrWhiteSpace(trimmedProductExe);
        bool hasReportingExe = !string.IsNullOrWhiteSpace(trimmedReportingExe);

        bool guidMatchesDefender = hasGuid && IsMicrosoftDefenderGuid(trimmedGuid);
        bool productExeMatchesDefender = hasProductExe && IsCanonicalMicrosoftDefenderPath(trimmedProductExe);
        bool reportingExeMatchesDefender = hasReportingExe && IsCanonicalMicrosoftDefenderPath(trimmedReportingExe);

        bool productExeExplicitlyNonDefender = hasProductExe && !productExeMatchesDefender;
        bool reportingExeExplicitlyNonDefender = hasReportingExe && !reportingExeMatchesDefender;
        bool guidExplicitlyNonDefender = hasGuid && !guidMatchesDefender;

        // If any Defender-specific identifier is paired with a contradictory non-Defender identifier or misleading display name,
        // classify conservatively as Unknown rather than trusting either signal.
        if (guidMatchesDefender || productExeMatchesDefender || reportingExeMatchesDefender)
        {
            if (guidExplicitlyNonDefender || productExeExplicitlyNonDefender || reportingExeExplicitlyNonDefender)
            {
                return (false, SecurityProductIdentityKind.Unknown);
            }

            if (!string.IsNullOrWhiteSpace(trimmedName) && !RecognizedMicrosoftDefenderDisplayNames.Contains(trimmedName))
            {
                return (false, SecurityProductIdentityKind.Unknown);
            }

            return (true, SecurityProductIdentityKind.MicrosoftDefender);
        }

        // Verified non-Defender metadata (GUID or signed executable/reporting path) -> ThirdPartyAntivirus,
        // EVEN IF the display name contains the word "Defender" (e.g., "Bitdefender Antivirus").
        if (guidExplicitlyNonDefender || productExeExplicitlyNonDefender || reportingExeExplicitlyNonDefender)
        {
            return (false, SecurityProductIdentityKind.ThirdPartyAntivirus);
        }

        // Display name alone (with no GUID and no signed binary path) cannot establish reliable product identity.
        return (false, SecurityProductIdentityKind.Unknown);
    }

    public static SecurityProductIdentityKind ResolveEffectiveIdentity(RegisteredAntivirusProduct product)
    {
        if (product.IdentityKind.HasValue)
        {
            return product.IdentityKind.Value;
        }

        if (!string.IsNullOrWhiteSpace(product.InstanceGuid)
            || !string.IsNullOrWhiteSpace(product.SignedProductExePath)
            || !string.IsNullOrWhiteSpace(product.SignedReportingExePath))
        {
            return IdentifySecurityCenterProduct(
                product.DisplayName,
                product.InstanceGuid,
                product.SignedProductExePath,
                product.SignedReportingExePath).IdentityKind;
        }

        // Legacy constructor compatibility: only exact canonical Microsoft Defender display names may count
        // when IsWindowsDefender was explicitly asserted; substring matches like "Bitdefender" are NEVER Defender.
        if (product.IsWindowsDefender)
        {
            string name = (product.DisplayName ?? string.Empty).Trim();
            return RecognizedMicrosoftDefenderDisplayNames.Contains(name)
                ? SecurityProductIdentityKind.MicrosoftDefender
                : SecurityProductIdentityKind.Unknown;
        }

        return string.IsNullOrWhiteSpace(product.DisplayName)
            || product.DisplayName.Trim().Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            || product.DisplayName.Trim().Equals("Unknown Antivirus", StringComparison.OrdinalIgnoreCase)
            ? SecurityProductIdentityKind.Unknown
            : SecurityProductIdentityKind.ThirdPartyAntivirus;
    }

    public static SecurityProductProtectionStatus ResolveEffectiveProtectionStatus(RegisteredAntivirusProduct product)
    {
        if (product.ProtectionStatus.HasValue)
        {
            return product.ProtectionStatus.Value;
        }

        if (product.IsEnabled == true) return SecurityProductProtectionStatus.Enabled;
        if (product.IsEnabled == false) return SecurityProductProtectionStatus.Disabled;
        return SecurityProductProtectionStatus.Unknown;
    }

    public static SecurityProductDefinitionStatus ResolveEffectiveDefinitionStatus(RegisteredAntivirusProduct product)
    {
        if (product.DefinitionStatus.HasValue)
        {
            return product.DefinitionStatus.Value;
        }

        if (product.IsUpToDate == true) return SecurityProductDefinitionStatus.UpToDate;
        if (product.IsUpToDate == false) return SecurityProductDefinitionStatus.OutOfDate;
        return SecurityProductDefinitionStatus.Unknown;
    }

    /// <summary>
    /// Shared read-only SecurityCenter2 AntiVirusProduct builder used identically by both
    /// standard-user (WindowsDefenderMonitor) and elevated (ElevatedDefenderProvider) providers (R-011C-03).
    /// Never substitutes 0u for missing or malformed productState values.
    /// </summary>
    public static RegisteredAntivirusProduct CreateRegisteredProductFromSecurityCenter(
        string? displayName,
        string? instanceGuid,
        string? signedProductExePath,
        string? signedReportingExePath,
        object? rawProductState)
    {
        string trimmedName = (displayName ?? string.Empty).Trim();
        DecodedSecurityCenterProductState decoded = DecodeSecurityCenterProductStateValue(rawProductState);
        var (isDefender, identityKind) = IdentifySecurityCenterProduct(
            trimmedName,
            instanceGuid,
            signedProductExePath,
            signedReportingExePath);

        string effectiveDisplayName = string.IsNullOrWhiteSpace(trimmedName) ? "Unknown Antivirus" : trimmedName;
        return new RegisteredAntivirusProduct(
            DisplayName: effectiveDisplayName,
            IsEnabled: decoded.IsEnabled,
            IsUpToDate: decoded.IsUpToDate,
            IsWindowsDefender: isDefender,
            IdentityKind: identityKind,
            InstanceGuid: instanceGuid?.Trim(),
            SignedProductExePath: signedProductExePath?.Trim(),
            SignedReportingExePath: signedReportingExePath?.Trim(),
            ProtectionStatus: decoded.ProtectionStatus,
            DefinitionStatus: decoded.DefinitionStatus,
            RawProductState: decoded.RawProductState,
            ProductStateParseError: decoded.ParseError);
    }

    /// <summary>
    /// Conservatively classifies Microsoft Defender protection state (V-18).
    /// Evaluates contradictory evidence, active third-party products, unknown product identities,
    /// and missing provider evidence BEFORE ever returning Active.
    /// Never classifies unknown or contradictory state as Active protection.
    /// </summary>
    public static (DefenderProtectionState State, string Summary) ClassifyState(
        bool? serviceEnabled,
        bool? antivirusEnabled,
        bool? realTimeEnabled,
        string? runningMode,
        IReadOnlyList<RegisteredAntivirusProduct> registeredProducts,
        bool securityCenterQuerySucceeded = true,
        bool? defenderProviderQuerySucceeded = null)
    {
        IReadOnlyList<RegisteredAntivirusProduct> products = registeredProducts ?? Array.Empty<RegisteredAntivirusProduct>();

        bool hasActiveThirdPartyAv = false;
        bool hasActiveUnknownAv = false;
        bool hasUnknownStateProduct = false;
        bool hasActiveDefenderProduct = false;
        bool hasInactiveDefenderProduct = false;

        foreach (RegisteredAntivirusProduct p in products)
        {
            SecurityProductIdentityKind kind = ResolveEffectiveIdentity(p);
            SecurityProductProtectionStatus prot = ResolveEffectiveProtectionStatus(p);

            if (prot == SecurityProductProtectionStatus.Unknown)
            {
                hasUnknownStateProduct = true;
                continue;
            }

            bool isEnabled = prot == SecurityProductProtectionStatus.Enabled;
            switch (kind)
            {
                case SecurityProductIdentityKind.MicrosoftDefender:
                    if (isEnabled) hasActiveDefenderProduct = true;
                    else hasInactiveDefenderProduct = true;
                    break;
                case SecurityProductIdentityKind.ThirdPartyAntivirus:
                    if (isEnabled) hasActiveThirdPartyAv = true;
                    break;
                default:
                    if (isEnabled) hasActiveUnknownAv = true;
                    break;
            }
        }

        string mode = (runningMode ?? string.Empty).Trim();
        bool isPassiveMode = mode.Contains("Passive", StringComparison.OrdinalIgnoreCase)
            || mode.Contains("EDR Block", StringComparison.OrdinalIgnoreCase);
        bool isNormalMode = mode.Equals("Normal", StringComparison.OrdinalIgnoreCase);
        bool isNotRunningMode = mode.Equals("Not running", StringComparison.OrdinalIgnoreCase)
            || mode.Equals("Disabled", StringComparison.OrdinalIgnoreCase);
        bool hasUnrecognizedMode = !string.IsNullOrWhiteSpace(mode) && !isPassiveMode && !isNormalMode && !isNotRunningMode;

        bool hasAnyDefenderData = serviceEnabled.HasValue
            || antivirusEnabled.HasValue
            || realTimeEnabled.HasValue
            || !string.IsNullOrWhiteSpace(mode);
        bool defenderQueryOk = defenderProviderQuerySucceeded ?? hasAnyDefenderData;

        bool defenderClaimsActive = realTimeEnabled == true
            || (isNormalMode && antivirusEnabled == true && serviceEnabled == true);
        bool defenderExplicitlyDisabled = serviceEnabled == false
            || antivirusEnabled == false
            || realTimeEnabled == false
            || isNotRunningMode;

        // 1. Active security product with unknown/unverified identity OR any product with unknown/malformed productState -> ALWAYS UnknownOrContradictory.
        if (hasActiveUnknownAv)
        {
            return (
                DefenderProtectionState.UnknownOrContradictory,
                "An active antivirus product with unverified or unknown identity is registered in Windows Security Center; Microsoft Defender state cannot be conclusively established.");
        }

        if (hasUnknownStateProduct)
        {
            return (
                DefenderProtectionState.UnknownOrContradictory,
                "One or more registered antivirus products reported a missing, malformed, or unsupported Windows Security Center productState; conflicting active protection cannot be excluded.");
        }

        // 6. Defender provider missing or failed.
        if (!defenderQueryOk || !hasAnyDefenderData)
        {
            if (hasActiveThirdPartyAv)
                return (DefenderProtectionState.UnknownOrContradictory, "Windows Security Center reports an active third-party antivirus. Defender protection could not be verified.");
            if (hasActiveDefenderProduct)
            {
                return (
                    DefenderProtectionState.UnknownOrContradictory,
                    "Windows Security Center lists Microsoft Defender as active, but Defender-specific WMI status could not be verified.");
            }

            return (
                DefenderProtectionState.Unavailable,
                "Microsoft Defender status could not be retrieved from Windows WMI.");
        }

        if (hasActiveDefenderProduct && (hasInactiveDefenderProduct || defenderExplicitlyDisabled || isPassiveMode)
            || isNotRunningMode && serviceEnabled == true || serviceEnabled == false && antivirusEnabled == true)
        {
            return (DefenderProtectionState.UnknownOrContradictory, "Microsoft Defender protection indicators conflict. Refresh security status.");
        }

        // 2. Contradiction between Defender claiming active and an active third-party antivirus -> UnknownOrContradictory.
        if (defenderClaimsActive && hasActiveThirdPartyAv)
        {
            return (
                DefenderProtectionState.UnknownOrContradictory,
                "Contradictory antivirus status detected: Microsoft Defender reports active protection while a third-party antivirus product is also reported active in Windows Security Center.");
        }

        // 3. Internal Defender contradictions (e.g. real-time active while service/antivirus disabled or passive/not running).
        if (realTimeEnabled == true && (serviceEnabled == false || antivirusEnabled == false || isNotRunningMode || isPassiveMode))
        {
            return (
                DefenderProtectionState.UnknownOrContradictory,
                "Contradictory Microsoft Defender status indicators were reported (real-time protection active while service, antivirus, or running mode indicates inactive/passive).");
        }

        if (isNormalMode && (realTimeEnabled == false || serviceEnabled == false || antivirusEnabled == false))
        {
            return (
                DefenderProtectionState.UnknownOrContradictory,
                "Contradictory Microsoft Defender status indicators were reported (running mode is Normal while one or more protection flags are disabled).");
        }

        if (defenderClaimsActive && hasInactiveDefenderProduct && !hasActiveDefenderProduct)
        {
            return (
                DefenderProtectionState.UnknownOrContradictory,
                "Contradictory antivirus status detected: Defender WMI reports active protection while Windows Security Center reports Microsoft Defender as inactive.");
        }

        if (hasUnrecognizedMode || (isPassiveMode && serviceEnabled == false))
            return (DefenderProtectionState.UnknownOrContradictory, "Defender running mode and protection state could not be verified.");

        // 4. Consistent Passive mode.
        if (isPassiveMode)
        {
            return (
                DefenderProtectionState.Passive,
                hasActiveThirdPartyAv
                    ? "Microsoft Defender is in passive mode alongside an active third-party antivirus."
                    : "Microsoft Defender is running in passive mode.");
        }

        // 5. Third-party antivirus actively managing protection (when Defender does NOT claim active).
        if (hasActiveThirdPartyAv)
        {
            if (defenderExplicitlyDisabled && securityCenterQuerySucceeded)
            {
                return (
                    DefenderProtectionState.ReplacedByThirdParty,
                    "Microsoft Defender reports inactive protection and a third-party antivirus product is actively registered with Windows Security Center.");
            }

            return (
                DefenderProtectionState.UnknownOrContradictory,
                "A third-party antivirus product is active in Windows Security Center, but Microsoft Defender status flags are incomplete or inconsistent.");
        }

        // 7. Defender Active ONLY when ALL positive prerequisites are consistent and SecurityCenter2 was verified.
        if (serviceEnabled == true
            && antivirusEnabled == true
            && realTimeEnabled == true
            && !isNotRunningMode
            && !hasUnrecognizedMode)
        {
            if (!securityCenterQuerySucceeded)
            {
                return (
                    DefenderProtectionState.UnknownOrContradictory,
                    "Microsoft Defender WMI reports active protection, but Windows Security Center could not be queried to rule out an active third-party antivirus.");
            }

            return (
                DefenderProtectionState.Active,
                "Microsoft Defender real-time protection is active and consistent with Windows Security Center.");
        }

        // 8. Incomplete or ambiguous positive signals (e.g. realTimeEnabled=true with missing serviceEnabled/antivirusEnabled).
        if (realTimeEnabled == true || serviceEnabled == true || antivirusEnabled == true || hasUnrecognizedMode)
        {
            if (defenderExplicitlyDisabled && securityCenterQuerySucceeded && !hasActiveThirdPartyAv)
            {
                return (
                    DefenderProtectionState.Disabled,
                    "Microsoft Defender real-time protection is disabled and no active third-party antivirus was reported.");
            }

            return (
                DefenderProtectionState.UnknownOrContradictory,
                "Microsoft Defender status indicators are incomplete or inconsistent; Defender actions remain disabled until status can be positively verified.");
        }

        // 9. Explicitly disabled with no active third-party antivirus.
        if (defenderExplicitlyDisabled)
        {
            if (!securityCenterQuerySucceeded)
            {
                return (
                    DefenderProtectionState.UnknownOrContradictory,
                    "Microsoft Defender appears disabled, but Windows Security Center could not be queried to verify whether a third-party antivirus is active.");
            }

            return (
                DefenderProtectionState.Disabled,
                "Microsoft Defender real-time protection is disabled and no active third-party antivirus was reported.");
        }

        return (
            DefenderProtectionState.Unavailable,
            "Microsoft Defender status could not be conclusively determined.");
    }

    /// <summary>
    /// Decodes a raw Windows SecurityCenter2 AntiVirusProduct.productState WMI value (R-011C-03).
    /// Explicitly rejects null, malformed, zero/uninitialized, and unsupported bitmask encodings as Unknown.
    /// Never substitutes 0u for missing/invalid data and never reports unknown definitions as up to date.
    /// </summary>
    public static DecodedSecurityCenterProductState DecodeSecurityCenterProductStateValue(object? rawProductState)
    {
        if (rawProductState is null)
        {
            return new DecodedSecurityCenterProductState(
                SecurityProductProtectionStatus.Unknown,
                SecurityProductDefinitionStatus.Unknown,
                IsEnabled: null,
                IsUpToDate: null,
                RawProductState: null,
                ParseError: "SecurityCenter2 productState was null or missing.");
        }

        uint raw;
        switch (rawProductState)
        {
            case uint u:
                raw = u;
                break;
            case int i when i >= 0:
                raw = unchecked((uint)i);
                break;
            case ushort us:
                raw = us;
                break;
            case ulong ul when ul <= uint.MaxValue:
                raw = unchecked((uint)ul);
                break;
            default:
                return new DecodedSecurityCenterProductState(
                    SecurityProductProtectionStatus.Unknown,
                    SecurityProductDefinitionStatus.Unknown,
                    IsEnabled: null,
                    IsUpToDate: null,
                    RawProductState: null,
                    ParseError: $"Malformed SecurityCenter2 productState value of type '{rawProductState.GetType().Name}'.");
        }

        return DecodeSecurityCenterProductStateDetails(raw);
    }

    public static DecodedSecurityCenterProductState DecodeSecurityCenterProductStateDetails(uint productState)
    {
        if ((productState & 0xFF00_0000u) != 0)
        {
            return new DecodedSecurityCenterProductState(
                SecurityProductProtectionStatus.Unknown,
                SecurityProductDefinitionStatus.Unknown,
                null, null, productState,
                $"Unsupported SecurityCenter2 productState 0x{productState:X8}: upper byte is non-zero.");
        }

        uint providerByte = (productState >> 16) & 0xFFu;
        if (providerByte == 0)
        {
            return new DecodedSecurityCenterProductState(
                SecurityProductProtectionStatus.Unknown,
                SecurityProductDefinitionStatus.Unknown,
                null, null, productState,
                $"Missing or uninitialized SecurityCenter2 productState 0x{productState:X6} (provider byte is 0x00).");
        }

        uint lowNibble = productState & 0x0Fu;
        if (lowNibble != 0)
        {
            return new DecodedSecurityCenterProductState(
                SecurityProductProtectionStatus.Unknown,
                SecurityProductDefinitionStatus.Unknown,
                null, null, productState,
                $"Unsupported SecurityCenter2 productState 0x{productState:X6}: unexpected low nibble 0x{lowNibble:X}.");
        }

        uint scannerSubFlag = (productState >> 8) & 0x0Fu;
        if (scannerSubFlag > 0x1u)
        {
            return new DecodedSecurityCenterProductState(
                SecurityProductProtectionStatus.Unknown,
                SecurityProductDefinitionStatus.Unknown,
                null, null, productState,
                $"Unsupported SecurityCenter2 productState 0x{productState:X6}: unrecognized scanner sub-flag 0x{scannerSubFlag:X}.");
        }

        uint scannerState = (productState >> 12) & 0xFu;
        SecurityProductProtectionStatus protStatus = scannerState switch
        {
            0x1u => SecurityProductProtectionStatus.Enabled,
            0x0u or 0x2u or 0x3u => SecurityProductProtectionStatus.Disabled,
            _ => SecurityProductProtectionStatus.Unknown
        };

        if (protStatus == SecurityProductProtectionStatus.Unknown)
        {
            return new DecodedSecurityCenterProductState(
                SecurityProductProtectionStatus.Unknown,
                SecurityProductDefinitionStatus.Unknown,
                null, null, productState,
                $"Unsupported SecurityCenter2 scanner state nibble 0x{scannerState:X} in 0x{productState:X6}.");
        }

        uint defState = (productState >> 4) & 0xFu;
        SecurityProductDefinitionStatus defStatus = defState switch
        {
            0x0u => SecurityProductDefinitionStatus.UpToDate,
            0x1u => SecurityProductDefinitionStatus.OutOfDate,
            _ => SecurityProductDefinitionStatus.Unknown
        };

        string? defErr = defStatus == SecurityProductDefinitionStatus.Unknown
            ? $"Unsupported SecurityCenter2 definition state nibble 0x{defState:X} in 0x{productState:X6}."
            : null;

        return new DecodedSecurityCenterProductState(
            ProtectionStatus: protStatus,
            DefinitionStatus: defStatus,
            IsEnabled: protStatus == SecurityProductProtectionStatus.Enabled,
            IsUpToDate: defStatus switch
            {
                SecurityProductDefinitionStatus.UpToDate => true,
                SecurityProductDefinitionStatus.OutOfDate => false,
                _ => null
            },
            RawProductState: productState,
            ParseError: defErr);
    }

    /// <summary>
    /// Decodes a Windows SecurityCenter2 AntiVirusProduct.productState bitmask.
    /// Returns nullable flags so unknown/uninitialized/unsupported encodings (including 0u)
    /// are represented as null rather than fabricated disabled/up-to-date states (R-011C-03).
    /// </summary>
    public static (bool? IsEnabled, bool? IsUpToDate) DecodeSecurityCenterProductState(uint productState)
    {
        DecodedSecurityCenterProductState decoded = DecodeSecurityCenterProductStateDetails(productState);
        return (decoded.IsEnabled, decoded.IsUpToDate);
    }

    private static bool IsMicrosoftDefenderGuid(string guidText)
    {
        string normalized = guidText.Trim();
        if (!normalized.StartsWith('{'))
        {
            normalized = "{" + normalized + "}";
        }
        return normalized.Equals(MicrosoftDefenderSecurityCenterGuid, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCanonicalMicrosoftDefenderPath(string rawPath)
    {
        string trimmed = rawPath.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (trimmed.StartsWith("windowsdefender://", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string expanded = Environment.ExpandEnvironmentVariables(trimmed).Replace('/', '\\');
        if (expanded.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        // Accept canonical Microsoft Defender platform or Program Files locations only.
        bool isDefenderDir =
            expanded.StartsWith(@"C:\Program Files\Windows Defender\", StringComparison.OrdinalIgnoreCase)
            || expanded.StartsWith(@"C:\ProgramData\Microsoft\Windows Defender\", StringComparison.OrdinalIgnoreCase)
            || expanded.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\') + @"\Windows Defender\", StringComparison.OrdinalIgnoreCase)
            || expanded.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).TrimEnd('\\') + @"\Microsoft\Windows Defender\", StringComparison.OrdinalIgnoreCase)
            || expanded.StartsWith(Environment.SystemDirectory.TrimEnd('\\') + @"\SecurityHealth", StringComparison.OrdinalIgnoreCase);

        if (!isDefenderDir)
        {
            return false;
        }

        string fileName = System.IO.Path.GetFileName(expanded);
        return fileName.Equals("MsMpEng.exe", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("MSASCui.exe", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("MSASCuiL.exe", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("MpCmdRun.exe", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("SecurityHealthService.exe", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("SecurityHealthSystray.exe", StringComparison.OrdinalIgnoreCase);
    }
}
