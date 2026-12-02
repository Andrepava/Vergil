namespace Vergil.Core.Privilege;

public enum SecurityDescriptorScope
{
    /// <summary>
    /// Strict policy for VERGIL-owned deployment directories, privileged binaries/dependencies,
    /// and protected servicing output directories. Only Administrators, SYSTEM, and TrustedInstaller
    /// may own or hold any write, append, delete, delete-child, DACL, or ownership rights.
    /// </summary>
    ApplicationOwned,

    /// <summary>
    /// Windows-managed Program Files root (e.g., C:\Program Files).
    /// Requires trusted owner and blocks untrusted write/delete/ACL/owner grants, while permitting
    /// Windows' standard CREATOR OWNER InheritOnly ACE.
    /// </summary>
    WindowsProgramFilesRoot,

    /// <summary>
    /// Windows-managed ProgramData root (e.g., C:\ProgramData).
    /// Requires trusted owner and blocks untrusted delete, delete-child, DACL, ownership, or generic
    /// write/all grants, while permitting Windows' standard CREATOR OWNER InheritOnly ACE and
    /// BUILTIN\Users non-destructive child creation rights (0x00000116) on the root itself.
    /// </summary>
    WindowsProgramDataRoot,

    /// <summary>
    /// Windows system drive root (e.g., C:\).
    /// Requires trusted owner and blocks untrusted delete, delete-child, DACL, ownership, or
    /// generic-all grants on the root directory itself, while permitting Windows' standard
    /// InheritOnly ACEs and Authenticated Users non-destructive AppendData (0x00000004).
    /// </summary>
    WindowsDriveRoot
}

public sealed record SecurityDescriptorAce(
    string? PrincipalSid,
    uint AccessMask,
    bool IsAllowAce,
    bool IsInheritOnly,
    bool IsUnsupportedAllowAceType = false);

public sealed record SecurityDescriptorSnapshot(
    bool IsReadable,
    string? OwnerSid,
    bool HasDacl,
    IReadOnlyList<SecurityDescriptorAce> Aces,
    string? ReadError = null);

public sealed record SecurityDescriptorEvaluationResult(
    bool IsTrusted,
    string? FailureReason = null);

/// <summary>
/// Centralized trusted-principal ownership and NTFS DACL policy shared across
/// Vergil.Infrastructure (deployment validation), Vergil.Elevated (servicing output &amp; token validation),
/// and mirrored in native Vergil.Launcher (LauncherSecurity.cpp) and Install-Vergil.ps1.
/// Replaces incomplete principal denylists with an explicit trusted-principal allowlist.
/// </summary>
public static class TrustedPrincipalPolicy
{
    public const string BuiltinAdministratorsSid = "S-1-5-32-544";
    public const string LocalSystemSid = "S-1-5-18";
    public const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    public const string CreatorOwnerSid = "S-1-3-0";
    public const string BuiltinUsersSid = "S-1-5-32-545";
    public const string AuthenticatedUsersSid = "S-1-5-11";

    /// <summary>
    /// Atomic write, append, extended-attribute write, delete-child, attribute write, delete,
    /// WRITE_DAC, WRITE_OWNER, GENERIC_WRITE, and GENERIC_ALL bits (0x500D0156).
    /// Deliberately excludes Read, Execute, ReadPermissions, and Synchronize bits.
    /// </summary>
    public const uint ForbiddenUnprivilegedWriteMask =
        0x00000002u   // FILE_WRITE_DATA / CreateFiles
        | 0x00000004u // FILE_APPEND_DATA / CreateDirectories
        | 0x00000010u // FILE_WRITE_EA
        | 0x00000040u // FILE_DELETE_CHILD
        | 0x00000100u // FILE_WRITE_ATTRIBUTES
        | 0x00010000u // DELETE
        | 0x00040000u // WRITE_DAC
        | 0x00080000u // WRITE_OWNER
        | 0x40000000u // GENERIC_WRITE
        | 0x10000000u;// GENERIC_ALL

    /// <summary>
    /// Destructive, ACL-modifying, ownership-modifying, or generic write/all bits (0x500D0040)
    /// that must never be granted to untrusted principals even on C:\ProgramData.
    /// </summary>
    public const uint ProgramDataForbiddenMask =
        0x00000040u   // FILE_DELETE_CHILD
        | 0x00010000u // DELETE
        | 0x00040000u // WRITE_DAC
        | 0x00080000u // WRITE_OWNER
        | 0x40000000u // GENERIC_WRITE
        | 0x10000000u;// GENERIC_ALL

    /// <summary>
    /// Destructive, security-control, or generic write/all bits (0x500D0040) that must never be
    /// granted directly to untrusted principals on the system drive root (C:\).
    /// </summary>
    public const uint DriveRootForbiddenMask =
        0x00000040u   // FILE_DELETE_CHILD
        | 0x00010000u // DELETE
        | 0x00040000u // WRITE_DAC
        | 0x00080000u // WRITE_OWNER
        | 0x40000000u // GENERIC_WRITE
        | 0x10000000u;// GENERIC_ALL

    /// <summary>
    /// Standard Windows non-destructive creation mask granted to BUILTIN\Users on C:\ProgramData (0x00000116):
    /// FILE_WRITE_DATA | FILE_APPEND_DATA | FILE_WRITE_EA | FILE_WRITE_ATTRIBUTES.
    /// </summary>
    public const uint WindowsProgramDataUsersCreateMask = 0x00000116u;

    /// <summary>
    /// Standard Windows non-destructive directory creation bit granted to Authenticated Users on C:\ (0x00000004).
    /// </summary>
    public const uint WindowsDriveRootAuthenticatedUsersAppendBit = 0x00000004u;

    public static readonly IReadOnlySet<string> TrustedPrincipalSids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        BuiltinAdministratorsSid,
        LocalSystemSid,
        TrustedInstallerSid
    };

    public static bool IsTrustedPrincipalSid(string? sid) =>
        !string.IsNullOrWhiteSpace(sid) && TrustedPrincipalSids.Contains(sid.Trim());

    public static bool HasForbiddenUnprivilegedWriteMask(uint accessMask) =>
        (accessMask & ForbiddenUnprivilegedWriteMask) != 0;

    public static SecurityDescriptorEvaluationResult Evaluate(
        SecurityDescriptorSnapshot? snapshot,
        SecurityDescriptorScope scope,
        string pathLabel)
    {
        if (snapshot is null || !snapshot.IsReadable)
        {
            return new SecurityDescriptorEvaluationResult(
                false,
                $"Unable to inspect security descriptor for '{pathLabel}': {snapshot?.ReadError ?? "unreadable descriptor"}.");
        }

        if (string.IsNullOrWhiteSpace(snapshot.OwnerSid))
        {
            return new SecurityDescriptorEvaluationResult(
                false,
                $"Security descriptor for '{pathLabel}' has no resolvable owner SID.");
        }

        if (!IsTrustedPrincipalSid(snapshot.OwnerSid))
        {
            return new SecurityDescriptorEvaluationResult(
                false,
                $"Untrusted owner SID '{snapshot.OwnerSid}' on '{pathLabel}' (expected Administrators, SYSTEM, or TrustedInstaller).");
        }

        if (!snapshot.HasDacl || snapshot.Aces is null)
        {
            return new SecurityDescriptorEvaluationResult(
                false,
                $"Security descriptor for '{pathLabel}' has a null or missing DACL.");
        }

        if (snapshot.Aces.Count == 0)
        {
            return new SecurityDescriptorEvaluationResult(
                false,
                $"Security descriptor for '{pathLabel}' has an empty DACL (0 ACEs).");
        }

        foreach (SecurityDescriptorAce ace in snapshot.Aces)
        {
            if (ace.IsUnsupportedAllowAceType)
            {
                return new SecurityDescriptorEvaluationResult(
                    false,
                    $"Unsupported or ambiguous allow ACE type on '{pathLabel}'.");
            }

            if (!ace.IsAllowAce)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(ace.PrincipalSid))
            {
                return new SecurityDescriptorEvaluationResult(
                    false,
                    $"Unresolvable principal SID in allow ACE on '{pathLabel}'.");
            }

            if (IsTrustedPrincipalSid(ace.PrincipalSid))
            {
                continue;
            }

            if (!HasForbiddenUnprivilegedWriteMask(ace.AccessMask))
            {
                continue;
            }

            if (IsPermittedWindowsAncestorAce(scope, ace))
            {
                continue;
            }

            return new SecurityDescriptorEvaluationResult(
                false,
                $"Untrusted principal '{ace.PrincipalSid}' has forbidden rights 0x{ace.AccessMask:X8} on '{pathLabel}' (scope={scope}).");
        }

        return new SecurityDescriptorEvaluationResult(true);
    }

    /// <summary>
    /// Evaluates the security descriptor of an IPC bootstrap token file or its parent directory.
    /// Owner MUST be callerSid, Administrators, or SYSTEM; DACL MUST be non-null and MUST NOT grant
    /// ANY allow permission (read or write) to any principal outside {callerSid, Administrators, SYSTEM}.
    /// </summary>
    public static SecurityDescriptorEvaluationResult EvaluateBootstrapTokenDescriptor(
        SecurityDescriptorSnapshot? snapshot,
        string callerSid,
        string pathLabel)
    {
        if (string.IsNullOrWhiteSpace(callerSid))
        {
            return new SecurityDescriptorEvaluationResult(false, "Caller SID is missing.");
        }

        if (snapshot is null || !snapshot.IsReadable)
        {
            return new SecurityDescriptorEvaluationResult(
                false,
                $"Unable to inspect token security descriptor for '{pathLabel}': {snapshot?.ReadError ?? "unreadable descriptor"}.");
        }

        if (string.IsNullOrWhiteSpace(snapshot.OwnerSid))
        {
            return new SecurityDescriptorEvaluationResult(false, $"Token object '{pathLabel}' has no owner SID.");
        }

        bool ownerAllowed = snapshot.OwnerSid.Equals(callerSid, StringComparison.OrdinalIgnoreCase)
            || snapshot.OwnerSid.Equals(BuiltinAdministratorsSid, StringComparison.OrdinalIgnoreCase)
            || snapshot.OwnerSid.Equals(LocalSystemSid, StringComparison.OrdinalIgnoreCase);

        if (!ownerAllowed)
        {
            return new SecurityDescriptorEvaluationResult(
                false,
                $"Token object '{pathLabel}' has untrusted owner SID '{snapshot.OwnerSid}'.");
        }

        if (!snapshot.HasDacl || snapshot.Aces is null)
        {
            return new SecurityDescriptorEvaluationResult(false, $"Token object '{pathLabel}' has a null or missing DACL.");
        }

        if (snapshot.Aces.Count == 0)
        {
            return new SecurityDescriptorEvaluationResult(false, $"Token object '{pathLabel}' has an empty DACL (0 ACEs).");
        }

        foreach (SecurityDescriptorAce ace in snapshot.Aces)
        {
            if (ace.IsUnsupportedAllowAceType)
            {
                return new SecurityDescriptorEvaluationResult(false, $"Token object '{pathLabel}' contains an unsupported allow ACE type.");
            }

            if (!ace.IsAllowAce)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(ace.PrincipalSid))
            {
                return new SecurityDescriptorEvaluationResult(false, $"Token object '{pathLabel}' contains an unresolvable allow ACE principal.");
            }

            bool principalAllowed = ace.PrincipalSid.Equals(callerSid, StringComparison.OrdinalIgnoreCase)
                || ace.PrincipalSid.Equals(BuiltinAdministratorsSid, StringComparison.OrdinalIgnoreCase)
                || ace.PrincipalSid.Equals(LocalSystemSid, StringComparison.OrdinalIgnoreCase);

            if (!principalAllowed)
            {
                return new SecurityDescriptorEvaluationResult(
                    false,
                    $"Token object '{pathLabel}' grants access to unauthorized principal '{ace.PrincipalSid}' (mask=0x{ace.AccessMask:X8}).");
            }
        }

        return new SecurityDescriptorEvaluationResult(true);
    }

    private static bool IsPermittedWindowsAncestorAce(SecurityDescriptorScope scope, SecurityDescriptorAce ace)
    {
        switch (scope)
        {
            case SecurityDescriptorScope.ApplicationOwned:
                // Never relax write/delete/ACL/ownership checks on application-owned paths.
                return false;

            case SecurityDescriptorScope.WindowsProgramFilesRoot:
                // Windows legitimately places an INHERIT_ONLY CREATOR OWNER ACE on C:\Program Files.
                return ace.IsInheritOnly
                    && CreatorOwnerSid.Equals(ace.PrincipalSid, StringComparison.OrdinalIgnoreCase);

            case SecurityDescriptorScope.WindowsProgramDataRoot:
                if (ace.IsInheritOnly
                    && CreatorOwnerSid.Equals(ace.PrincipalSid, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                // Windows legitimately grants BUILTIN\Users non-destructive create rights (0x00000116)
                // on C:\ProgramData itself without DELETE, FILE_DELETE_CHILD, WRITE_DAC, WRITE_OWNER,
                // GENERIC_WRITE, or GENERIC_ALL.
                if (BuiltinUsersSid.Equals(ace.PrincipalSid, StringComparison.OrdinalIgnoreCase)
                    && (ace.AccessMask & ProgramDataForbiddenMask) == 0
                    && ((ace.AccessMask & ForbiddenUnprivilegedWriteMask) & ~WindowsProgramDataUsersCreateMask) == 0)
                {
                    return true;
                }

                return false;

            case SecurityDescriptorScope.WindowsDriveRoot:
                // InheritOnly ACEs on C:\ do not grant rights to C:\ itself; child directories like
                // Program Files and ProgramData are validated independently.
                if (ace.IsInheritOnly)
                {
                    return true;
                }

                // Windows legitimately grants Authenticated Users FILE_APPEND_DATA (0x00000004) on C:\.
                if (AuthenticatedUsersSid.Equals(ace.PrincipalSid, StringComparison.OrdinalIgnoreCase)
                    && (ace.AccessMask & DriveRootForbiddenMask) == 0
                    && ((ace.AccessMask & ForbiddenUnprivilegedWriteMask) & ~WindowsDriveRootAuthenticatedUsersAppendBit) == 0)
                {
                    return true;
                }

                return false;

            default:
                return false;
        }
    }
}
