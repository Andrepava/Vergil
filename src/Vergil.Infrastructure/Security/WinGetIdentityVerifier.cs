using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Vergil.Infrastructure.Security;

public enum WinGetSignatureValidationStatus
{
    InvalidOrUntrusted,
    Revoked,
    ValidOfflineOnly,
    ValidWithCachedRevocation
}

public sealed record WinGetRegisteredPackageInfo(
    string PackageFullName,
    string PackageFamilyName,
    string InstallLocation,
    string? PackageVersion);

public sealed record WinGetSignatureInspectionResult(
    WinGetSignatureValidationStatus Status,
    bool IsMicrosoftPublisherVerified,
    string? SignerCommonName,
    string? SignerOrganization,
    string? SignerCountry,
    string? IssuerCommonName,
    string? IssuerOrganization,
    bool RevocationCheckedOnline,
    string Detail);

public sealed record WinGetAliasInspectionResult(
    bool Exists,
    bool IsValidAppExecLink,
    string? PackageFamilyName,
    string? AppUserModelId,
    string? TargetExecutablePath,
    string? Error);

public sealed record WinGetTrustedIdentityResult(
    bool IsTrusted,
    string? VerifiedExecutablePath,
    string? PackageFullName,
    string? PackageFamilyName,
    string? PackageVersion,
    WinGetSignatureValidationStatus SignatureStatus,
    bool RevocationCheckedOnline,
    string TrustSummary,
    string? RejectionReason = null);

public interface IWinGetPackageIdentitySource
{
    IReadOnlyList<WinGetRegisteredPackageInfo> GetRegisteredAppInstallerPackages();
    string GetProgramFilesDirectory();
    WinGetAliasInspectionResult InspectUserExecutionAlias();
    bool ExecutableExistsWithoutReparsePoint(string path);
}

public interface IWinGetSignatureVerifier
{
    WinGetSignatureInspectionResult VerifyExecutableSignature(string executablePath);
}

public interface IWinGetIdentityResolver
{
    WinGetTrustedIdentityResult ResolveAndVerify();
}

/// <summary>
/// Resolves and verifies trusted Microsoft App Installer (WinGet) package identity (V-17):
/// 1. Queries OS-registered MSIX package identity via GetPackagesByPackageFamily +
///    GetPackagePathByFullName for exact family Microsoft.DesktopAppInstaller_8wekyb3d8bbwe.
/// 2. Rejects missing, unexpected, or ambiguous (multiple distinct) package registrations.
/// 3. Validates the target winget.exe strictly under %ProgramFiles%\WindowsApps\Microsoft.DesktopAppInstaller_*__8wekyb3d8bbwe\winget.exe.
/// 4. Cross-checks %LOCALAPPDATA%\Microsoft\WindowsApps\winget.exe if present; rejects any
///    substituted or mismatched alias target.
/// 5. Verifies Authenticode signature via WinVerifyTrust (explicitly distinguishing offline
///    validation vs cached/online revocation) and structured X.500 RDN publisher identity
///    (exact CN="Microsoft Corporation", O="Microsoft Corporation", C="US" — NEVER substring matching).
/// 6. Returns the EXACT verified %ProgramFiles%\WindowsApps\...\winget.exe path for execution,
///    closing the verified-target vs mutable-alias gap without modifying WindowsApps ACLs.
/// </summary>
public sealed class WinGetIdentityResolver : IWinGetIdentityResolver
{
    public const string ExpectedPackageFamilyName = "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe";
    public const string ExpectedAppUserModelId = "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe!winget";
    public const string ExpectedPublisherIdSuffix = "__8wekyb3d8bbwe";
    public const string ExpectedPackageNamePrefix = "Microsoft.DesktopAppInstaller_";
    public const string ExpectedMicrosoftCommonName = "Microsoft Corporation";
    public const string ExpectedMicrosoftOrganization = "Microsoft Corporation";
    public const string ExpectedMicrosoftCountry = "US";

    private readonly IWinGetPackageIdentitySource _packageSource;
    private readonly IWinGetSignatureVerifier _signatureVerifier;

    public WinGetIdentityResolver(
        IWinGetPackageIdentitySource? packageSource = null,
        IWinGetSignatureVerifier? signatureVerifier = null)
    {
        _packageSource = packageSource ?? new WindowsAppInstallerPackageSource();
        _signatureVerifier = signatureVerifier ?? new WindowsAuthenticodeSignatureVerifier();
    }

    public WinGetTrustedIdentityResult ResolveAndVerify()
    {
        IReadOnlyList<WinGetRegisteredPackageInfo> packages;
        try
        {
            packages = _packageSource.GetRegisteredAppInstallerPackages() ?? Array.Empty<WinGetRegisteredPackageInfo>();
        }
        catch (Exception ex)
        {
            return Reject($"Unable to query registered Windows App Installer packages ({ex.Message}).");
        }

        if (packages.Count == 0)
        {
            return Reject("Microsoft App Installer (Microsoft.DesktopAppInstaller_8wekyb3d8bbwe) is not registered for the current user.");
        }

        // Deduplicate identical canonical install locations; reject if multiple distinct packages/targets exist (ambiguous).
        var distinctLocations = new Dictionary<string, WinGetRegisteredPackageInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (WinGetRegisteredPackageInfo pkg in packages)
        {
            if (string.IsNullOrWhiteSpace(pkg.InstallLocation))
            {
                return Reject("Registered App Installer package returned an empty install location.");
            }

            string normalizedLoc;
            try
            {
                normalizedLoc = Path.GetFullPath(pkg.InstallLocation).TrimEnd(Path.DirectorySeparatorChar);
            }
            catch
            {
                return Reject($"Registered App Installer install location '{pkg.InstallLocation}' is malformed.");
            }

            distinctLocations.TryAdd(normalizedLoc, pkg);
        }

        if (distinctLocations.Count > 1)
        {
            return Reject($"Ambiguous WinGet resolution: {distinctLocations.Count} distinct App Installer installations were found; refusing to guess.");
        }

        var (installDir, selectedPkg) = distinctLocations.First();

        if (!string.Equals(selectedPkg.PackageFamilyName, ExpectedPackageFamilyName, StringComparison.OrdinalIgnoreCase))
        {
            return Reject($"Unexpected App Installer package family '{selectedPkg.PackageFamilyName}'.");
        }

        if (!TryValidatePackageFullName(selectedPkg.PackageFullName, out string? parsedVersion))
        {
            return Reject($"Unexpected App Installer package full name '{selectedPkg.PackageFullName}'.");
        }

        string programFiles = _packageSource.GetProgramFilesDirectory();
        if (string.IsNullOrWhiteSpace(programFiles))
        {
            return Reject("Unable to resolve Program Files directory to verify WindowsApps containment.");
        }

        string candidateExe = Path.Combine(installDir, "winget.exe");
        if (!TryValidateProtectedWindowsAppsExecutablePath(candidateExe, programFiles, out string? canonicalExe, out string? pathVersion)
            || string.IsNullOrWhiteSpace(canonicalExe))
        {
            return Reject($"Resolved WinGet executable '{candidateExe}' is outside the protected Program Files\\WindowsApps App Installer location.");
        }

        if (!_packageSource.ExecutableExistsWithoutReparsePoint(canonicalExe))
        {
            return Reject($"Verified App Installer executable '{canonicalExe}' is missing, inaccessible, or is an unexpected reparse point.");
        }

        // Cross-check the per-user App Execution Alias if present; reject substituted/mismatched alias bindings.
        WinGetAliasInspectionResult aliasCheck;
        try
        {
            aliasCheck = _packageSource.InspectUserExecutionAlias();
        }
        catch (Exception ex)
        {
            return Reject($"Failed to inspect WinGet App Execution Alias ({ex.Message}).");
        }

        if (aliasCheck.Exists)
        {
            if (!aliasCheck.IsValidAppExecLink
                || !string.Equals(aliasCheck.PackageFamilyName, ExpectedPackageFamilyName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(aliasCheck.AppUserModelId, ExpectedAppUserModelId, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(aliasCheck.TargetExecutablePath))
            {
                return Reject(aliasCheck.Error ?? "WinGet App Execution Alias failed IO_REPARSE_TAG_APPEXECLINK validation.");
            }

            string normalizedAliasTarget;
            try
            {
                normalizedAliasTarget = Path.GetFullPath(aliasCheck.TargetExecutablePath);
            }
            catch
            {
                return Reject("WinGet App Execution Alias target path is malformed.");
            }

            if (!string.Equals(normalizedAliasTarget, canonicalExe, StringComparison.OrdinalIgnoreCase))
            {
                return Reject($"WinGet App Execution Alias target ('{normalizedAliasTarget}') differs from the OS-registered verified App Installer binary ('{canonicalExe}').");
            }
        }

        // Verify Authenticode signature & structured X.500 Microsoft publisher identity.
        WinGetSignatureInspectionResult sig;
        try
        {
            sig = _signatureVerifier.VerifyExecutableSignature(canonicalExe);
        }
        catch (Exception ex)
        {
            return Reject($"Authenticode verification threw an exception ({ex.Message}).");
        }

        if (sig.Status == WinGetSignatureValidationStatus.Revoked)
        {
            return Reject($"WinGet executable signature is revoked ({sig.Detail}).", WinGetSignatureValidationStatus.Revoked);
        }

        if (sig.Status is not (WinGetSignatureValidationStatus.ValidOfflineOnly or WinGetSignatureValidationStatus.ValidWithCachedRevocation))
        {
            return Reject($"WinGet executable failed Authenticode signature verification ({sig.Detail}).", WinGetSignatureValidationStatus.InvalidOrUntrusted);
        }

        if (!sig.IsMicrosoftPublisherVerified)
        {
            return Reject($"WinGet executable signer identity failed strict Microsoft publisher verification ({sig.Detail}).", WinGetSignatureValidationStatus.InvalidOrUntrusted);
        }

        string? effectiveVersion = !string.IsNullOrWhiteSpace(selectedPkg.PackageVersion)
            ? selectedPkg.PackageVersion
            : (parsedVersion ?? pathVersion);

        string trustSummary = sig.Status == WinGetSignatureValidationStatus.ValidWithCachedRevocation
            ? "Verified OS-registered Microsoft.DesktopAppInstaller package + Authenticode signature (offline chain + local CRL cache; online revocation not checked)."
            : "Verified OS-registered Microsoft.DesktopAppInstaller package + offline Authenticode signature (online revocation not checked).";

        return new WinGetTrustedIdentityResult(
            IsTrusted: true,
            VerifiedExecutablePath: canonicalExe,
            PackageFullName: selectedPkg.PackageFullName,
            PackageFamilyName: selectedPkg.PackageFamilyName,
            PackageVersion: effectiveVersion,
            SignatureStatus: sig.Status,
            RevocationCheckedOnline: sig.RevocationCheckedOnline,
            TrustSummary: trustSummary,
            RejectionReason: null);
    }

    public static bool TryValidatePackageFullName(string? packageFullName, out string? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(packageFullName))
        {
            return false;
        }

        string trimmed = packageFullName.Trim();
        if (!trimmed.StartsWith(ExpectedPackageNamePrefix, StringComparison.OrdinalIgnoreCase)
            || !trimmed.EndsWith(ExpectedPublisherIdSuffix, StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.Contains('\\')
            || trimmed.Contains('/'))
        {
            return false;
        }

        string[] parts = trimmed.Split('_');
        if (parts.Length < 4 || string.IsNullOrWhiteSpace(parts[1]))
        {
            return false;
        }

        version = parts[1].StartsWith('v') || parts[1].StartsWith('V') ? parts[1] : "v" + parts[1];
        return true;
    }

    public static bool TryValidateProtectedWindowsAppsExecutablePath(
        string? candidateExePath,
        string programFilesDir,
        out string? canonicalExe,
        out string? packageVersion)
    {
        canonicalExe = null;
        packageVersion = null;

        if (string.IsNullOrWhiteSpace(candidateExePath) || string.IsNullOrWhiteSpace(programFilesDir))
        {
            return false;
        }

        if (candidateExePath.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        string expectedPrefix = Path.GetFullPath(Path.Combine(programFilesDir, "WindowsApps"))
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string fullTarget = Path.GetFullPath(candidateExePath);

        if (!fullTarget.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string relative = fullTarget[expectedPrefix.Length..];
        string[] segments = relative.Split(Path.DirectorySeparatorChar);
        if (segments.Length != 2)
        {
            return false;
        }

        string packageFolder = segments[0];
        string exeName = segments[1];
        if (!exeName.Equals("winget.exe", StringComparison.OrdinalIgnoreCase)
            || !TryValidatePackageFullName(packageFolder, out packageVersion))
        {
            return false;
        }

        canonicalExe = fullTarget;
        return true;
    }

    /// <summary>
    /// Validates structured X.500 RDN attributes for Microsoft Corporation code-signing identity (V-17).
    /// Rejects substring spoofing such as "CN=Microsoft Corporation Fake", "OU=CN=Microsoft Corporation",
    /// or missing/mismatched O/C attributes.
    /// </summary>
    public static bool TryVerifyStructuredMicrosoftPublisher(
        X500DistinguishedName subjectName,
        X500DistinguishedName? issuerName,
        out string? cn,
        out string? org,
        out string? country,
        out string? issuerCn,
        out string? issuerOrg,
        out string reason)
    {
        cn = null;
        org = null;
        country = null;
        issuerCn = null;
        issuerOrg = null;

        var subjectRdns = ExtractSingleValueRdns(subjectName, out bool subjectDuplicate);
        if (subjectDuplicate)
        {
            reason = "Certificate subject contains duplicate RDN attributes.";
            return false;
        }

        subjectRdns.TryGetValue("2.5.4.3", out cn);      // CN
        subjectRdns.TryGetValue("2.5.4.10", out org);    // O
        subjectRdns.TryGetValue("2.5.4.6", out country); // C

        if (!string.Equals(cn, ExpectedMicrosoftCommonName, StringComparison.Ordinal))
        {
            reason = $"Unexpected signer Common Name '{cn ?? "<missing>"}' (expected exact '{ExpectedMicrosoftCommonName}').";
            return false;
        }

        if (!string.Equals(org, ExpectedMicrosoftOrganization, StringComparison.Ordinal))
        {
            reason = $"Unexpected signer Organization '{org ?? "<missing>"}' (expected exact '{ExpectedMicrosoftOrganization}').";
            return false;
        }

        if (!string.Equals(country, ExpectedMicrosoftCountry, StringComparison.OrdinalIgnoreCase))
        {
            reason = $"Unexpected signer Country '{country ?? "<missing>"}' (expected '{ExpectedMicrosoftCountry}').";
            return false;
        }

        if (issuerName is not null)
        {
            var issuerRdns = ExtractSingleValueRdns(issuerName, out bool issuerDuplicate);
            if (issuerDuplicate)
            {
                reason = "Certificate issuer contains duplicate RDN attributes.";
                return false;
            }

            issuerRdns.TryGetValue("2.5.4.3", out issuerCn);
            issuerRdns.TryGetValue("2.5.4.10", out issuerOrg);

            if (!string.Equals(issuerOrg, ExpectedMicrosoftOrganization, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(issuerCn)
                || !issuerCn.StartsWith("Microsoft ", StringComparison.Ordinal))
            {
                reason = $"Unexpected certificate issuer '{issuerCn ?? "<missing>"}' / O='{issuerOrg ?? "<missing>"}'.";
                return false;
            }
        }

        reason = "Exact structured Microsoft Corporation publisher identity verified.";
        return true;
    }

    internal static Dictionary<string, string> ExtractSingleValueRdns(X500DistinguishedName dn, out bool hadDuplicateOid)
    {
        hadDuplicateOid = false;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (X500RelativeDistinguishedName rdn in dn.EnumerateRelativeDistinguishedNames())
        {
            if (rdn.HasMultipleElements)
            {
                hadDuplicateOid = true;
                return map;
            }

            string? oid = rdn.GetSingleElementType().Value;
            string? val = rdn.GetSingleElementValue();
            if (string.IsNullOrWhiteSpace(oid) || val is null)
            {
                continue;
            }

            if (map.ContainsKey(oid))
            {
                hadDuplicateOid = true;
                return map;
            }

            map[oid] = val.Trim();
        }
        return map;
    }

    private static WinGetTrustedIdentityResult Reject(
        string reason,
        WinGetSignatureValidationStatus sigStatus = WinGetSignatureValidationStatus.InvalidOrUntrusted) =>
        new(
            IsTrusted: false,
            VerifiedExecutablePath: null,
            PackageFullName: null,
            PackageFamilyName: null,
            PackageVersion: null,
            SignatureStatus: sigStatus,
            RevocationCheckedOnline: false,
            TrustSummary: "WinGet unavailable: trusted Microsoft App Installer identity could not be established.",
            RejectionReason: reason);
}

internal sealed class WindowsAppInstallerPackageSource : IWinGetPackageIdentitySource
{
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorSuccess = 0;

    public string GetProgramFilesDirectory() =>
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

    public IReadOnlyList<WinGetRegisteredPackageInfo> GetRegisteredAppInstallerPackages()
    {
        uint count = 0;
        uint bufferLength = 0;
        int rc = GetPackagesByPackageFamily(
            WinGetIdentityResolver.ExpectedPackageFamilyName,
            ref count,
            IntPtr.Zero,
            ref bufferLength,
            IntPtr.Zero);

        if (rc == ErrorSuccess && count == 0)
        {
            return Array.Empty<WinGetRegisteredPackageInfo>();
        }

        if (rc != ErrorInsufficientBuffer || count == 0 || bufferLength == 0)
        {
            return Array.Empty<WinGetRegisteredPackageInfo>();
        }

        IntPtr ptrArray = Marshal.AllocHGlobal(checked((int)count * IntPtr.Size));
        IntPtr stringBuffer = Marshal.AllocHGlobal(checked((int)bufferLength * sizeof(char)));
        try
        {
            rc = GetPackagesByPackageFamily(
                WinGetIdentityResolver.ExpectedPackageFamilyName,
                ref count,
                ptrArray,
                ref bufferLength,
                stringBuffer);

            if (rc != ErrorSuccess || count == 0)
            {
                return Array.Empty<WinGetRegisteredPackageInfo>();
            }

            var results = new List<WinGetRegisteredPackageInfo>((int)count);
            for (int i = 0; i < count; i++)
            {
                IntPtr namePtr = Marshal.ReadIntPtr(ptrArray, i * IntPtr.Size);
                string? fullName = Marshal.PtrToStringUni(namePtr);
                if (string.IsNullOrWhiteSpace(fullName))
                {
                    continue;
                }

                string? installPath = TryGetPackagePathByFullName(fullName);
                if (string.IsNullOrWhiteSpace(installPath))
                {
                    continue;
                }

                _ = WinGetIdentityResolver.TryValidatePackageFullName(fullName, out string? version);
                results.Add(new WinGetRegisteredPackageInfo(
                    PackageFullName: fullName,
                    PackageFamilyName: WinGetIdentityResolver.ExpectedPackageFamilyName,
                    InstallLocation: installPath,
                    PackageVersion: version));
            }

            return results;
        }
        finally
        {
            Marshal.FreeHGlobal(stringBuffer);
            Marshal.FreeHGlobal(ptrArray);
        }
    }

    public WinGetAliasInspectionResult InspectUserExecutionAlias()
    {
        string aliasPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "WindowsApps",
            "winget.exe");

        if (!File.Exists(aliasPath))
        {
            return new WinGetAliasInspectionResult(false, false, null, null, null, null);
        }

        try
        {
            string fullAliasPath = Path.GetFullPath(aliasPath);
            string? aliasDir = Path.GetDirectoryName(fullAliasPath);
            if (string.IsNullOrWhiteSpace(aliasDir) || HasReparsePointInDirectoryChain(aliasDir))
            {
                return new WinGetAliasInspectionResult(true, false, null, null, null, "Reparse point detected in WinGet alias directory chain.");
            }

            var info = new FileInfo(fullAliasPath);
            if ((info.Attributes & FileAttributes.ReparsePoint) == 0 || info.Length != 0)
            {
                return new WinGetAliasInspectionResult(true, false, null, null, null, "WinGet App Execution Alias is not a genuine 0-byte reparse point.");
            }

            if (!WindowsSecurityCommandRunner.TryReadAppExecLinkReparseData(fullAliasPath, out var link) || link is null)
            {
                return new WinGetAliasInspectionResult(true, false, null, null, null, "Unable to parse IO_REPARSE_TAG_APPEXECLINK reparse data on WinGet alias.");
            }

            return new WinGetAliasInspectionResult(
                Exists: true,
                IsValidAppExecLink: true,
                PackageFamilyName: link.PackageFamilyName,
                AppUserModelId: link.AppUserModelId,
                TargetExecutablePath: link.TargetExecutablePath,
                Error: null);
        }
        catch (Exception ex)
        {
            return new WinGetAliasInspectionResult(true, false, null, null, null, ex.Message);
        }
    }

    public bool ExecutableExistsWithoutReparsePoint(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return false;
            }

            FileAttributes attrs = File.GetAttributes(path);
            return (attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryGetPackagePathByFullName(string packageFullName)
    {
        uint pathLen = 0;
        int rc = GetPackagePathByFullName(packageFullName, ref pathLen, null);
        if (rc != ErrorInsufficientBuffer || pathLen == 0)
        {
            return null;
        }

        var sb = new StringBuilder((int)pathLen);
        rc = GetPackagePathByFullName(packageFullName, ref pathLen, sb);
        return rc == ErrorSuccess ? sb.ToString() : null;
    }

    private static bool HasReparsePointInDirectoryChain(string dirPath)
    {
        try
        {
            var dir = new DirectoryInfo(dirPath);
            while (dir is not null)
            {
                if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
                dir = dir.Parent;
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetPackagesByPackageFamily(
        string packageFamilyName,
        ref uint count,
        IntPtr packageFullNames,
        ref uint bufferLength,
        IntPtr buffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetPackagePathByFullName(
        string packageFullName,
        ref uint pathLength,
        StringBuilder? path);
}

internal sealed class WindowsAuthenticodeSignatureVerifier : IWinGetSignatureVerifier
{
    private static readonly Guid WinTrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint CertERevoked = 0x800B010Cu;
    private const uint CryptERevoked = 0x80092010u;

    // Windows SDK winerror.h. Called only after baseline Authenticode validation succeeds.
    internal static WinGetSignatureValidationStatus ClassifyCachedTrust(uint status) => status switch
    {
        0 => WinGetSignatureValidationStatus.ValidWithCachedRevocation,
        0x80092013u or 0x80092012u or 0x800B010Eu => WinGetSignatureValidationStatus.ValidOfflineOnly,
        CertERevoked or CryptERevoked => WinGetSignatureValidationStatus.Revoked,
        _ => WinGetSignatureValidationStatus.InvalidOrUntrusted
    };

    public WinGetSignatureInspectionResult VerifyExecutableSignature(string executablePath)
    {
        try
        {
            // 1. Offline Authenticode trust chain verification (required baseline; no network hang).
            uint offlineStatus = RunWinVerifyTrust(executablePath, checkCachedRevocation: false);
            if (offlineStatus != 0)
            {
                return new WinGetSignatureInspectionResult(
                    Status: WinGetSignatureValidationStatus.InvalidOrUntrusted,
                    IsMicrosoftPublisherVerified: false,
                    SignerCommonName: null,
                    SignerOrganization: null,
                    SignerCountry: null,
                    IssuerCommonName: null,
                    IssuerOrganization: null,
                    RevocationCheckedOnline: false,
                    Detail: $"WinVerifyTrust offline signature validation failed (0x{offlineStatus:X8}).");
            }

            // 2. Cached local revocation check (never blocks on online network I/O, and explicitly distinguishes offline vs cached revocation).
            uint cachedRevokeStatus = RunWinVerifyTrust(executablePath, checkCachedRevocation: true);
            var sigStatus = ClassifyCachedTrust(cachedRevokeStatus);
            if (sigStatus is WinGetSignatureValidationStatus.Revoked or WinGetSignatureValidationStatus.InvalidOrUntrusted)
            {
                return new WinGetSignatureInspectionResult(
                    Status: sigStatus,
                    IsMicrosoftPublisherVerified: false,
                    SignerCommonName: null,
                    SignerOrganization: null,
                    SignerCountry: null,
                    IssuerCommonName: null,
                    IssuerOrganization: null,
                    RevocationCheckedOnline: false,
                    Detail: $"WinVerifyTrust cached trust check failed (0x{cachedRevokeStatus:X8}).");
            }

            // 3. Extract signer certificate and validate structured X.500 RDN attributes (NO substring matching!).
#pragma warning disable SYSLIB0057 // X509CertificateLoader does not parse PE Authenticode signatures; WinVerifyTrust verified trust above.
            using X509Certificate rawCert = X509Certificate.CreateFromSignedFile(executablePath);
#pragma warning restore SYSLIB0057
            using var cert2 = new X509Certificate2(rawCert);

            bool publisherOk = WinGetIdentityResolver.TryVerifyStructuredMicrosoftPublisher(
                cert2.SubjectName,
                cert2.IssuerName,
                out string? cn,
                out string? org,
                out string? country,
                out string? issuerCn,
                out string? issuerOrg,
                out string pubReason);

            return new WinGetSignatureInspectionResult(
                Status: sigStatus,
                IsMicrosoftPublisherVerified: publisherOk,
                SignerCommonName: cn,
                SignerOrganization: org,
                SignerCountry: country,
                IssuerCommonName: issuerCn,
                IssuerOrganization: issuerOrg,
                RevocationCheckedOnline: false,
                Detail: publisherOk
                    ? $"{pubReason} Signature mode: {sigStatus} (online revocation not checked)."
                    : pubReason);
        }
        catch (Exception ex)
        {
            return new WinGetSignatureInspectionResult(
                Status: WinGetSignatureValidationStatus.InvalidOrUntrusted,
                IsMicrosoftPublisherVerified: false,
                SignerCommonName: null,
                SignerOrganization: null,
                SignerCountry: null,
                IssuerCommonName: null,
                IssuerOrganization: null,
                RevocationCheckedOnline: false,
                Detail: $"Signature verification error: {ex.Message}");
        }
    }

    private static uint RunWinVerifyTrust(string filePath, bool checkCachedRevocation)
    {
        IntPtr filePathPtr = IntPtr.Zero;
        IntPtr fileInfoPtr = IntPtr.Zero;
        try
        {
            filePathPtr = Marshal.StringToCoTaskMemUni(filePath);
            var fileInfo = new WinTrustFileInfo
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                pcwszFilePath = filePathPtr,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };
            fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

            var trustData = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = 2, // WTD_UI_NONE
                fdwRevocationChecks = checkCachedRevocation ? 1u : 0u, // WTD_REVOKE_WHOLECHAIN vs WTD_REVOKE_NONE
                dwUnionChoice = 1, // WTD_CHOICE_FILE
                pFile = fileInfoPtr,
                dwStateAction = 1, // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x00001000 // WTD_CACHE_ONLY_URL_RETRIEVAL
            };

            uint status = WinVerifyTrust(IntPtr.Zero, WinTrustActionGenericVerifyV2, ref trustData);

            trustData.dwStateAction = 2; // WTD_STATEACTION_CLOSE
            _ = WinVerifyTrust(IntPtr.Zero, WinTrustActionGenericVerifyV2, ref trustData);
            return status;
        }
        finally
        {
            if (fileInfoPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fileInfoPtr);
            if (filePathPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(filePathPtr);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid pgActionID, ref WinTrustData pWVTData);
}
