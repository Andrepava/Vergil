using System.Collections;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

namespace Vergil.Infrastructure.Privilege;

public sealed record TrustedDeploymentCheckResult(
    bool IsTrusted,
    string? ResolvedExecutablePath,
    string Reason);

public sealed record LaunchEnvironmentCheckResult(
    bool IsSafe,
    IReadOnlyList<string> BlockedVariables,
    string Reason);

public interface ITrustedDeploymentPolicy
{
    TrustedDeploymentCheckResult ValidateElevatedExecutable(string candidatePath);
}

public interface ILaunchEnvironmentPolicy
{
    LaunchEnvironmentCheckResult ValidateLaunchEnvironment();
}

/// <summary>
/// Enforces the mandatory guardrail prohibiting UAC elevation of binaries residing in
/// untrusted or unprivileged-user-writable locations, and verifies pre-Main .NET startup
/// isolation (self-contained runtime, disabled startup hooks, recursive NTFS ACLs, and
/// absence of CLR/loader injection variables in the current process or HKCU\Environment).
/// </summary>
public sealed class TrustedDeploymentValidator : ITrustedDeploymentPolicy, ILaunchEnvironmentPolicy
{
    public const string LauncherFileName = "Vergil.Launcher.exe";
    public const string WorkerFileName = "Vergil.Elevated.exe";
    public const string RecommendedInstallDir = @"C:\Program Files\VERGIL\Elevated";
    public const string RecommendedInstallPath = @"C:\Program Files\VERGIL\Elevated\Vergil.Launcher.exe";
    public const string RecommendedWorkerPath = @"C:\Program Files\VERGIL\Elevated\Vergil.Elevated.exe";

    public static string ResolveDefaultHelperPath()
    {
        string localCandidate = Path.Combine(AppContext.BaseDirectory, LauncherFileName);
        if (File.Exists(localCandidate) && IsInsideProtectedProgramFilesRoot(Path.GetFullPath(localCandidate)))
        {
            return Path.GetFullPath(localCandidate);
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            string elevatedSubdirPath = Path.Combine(programFiles, "VERGIL", "Elevated", LauncherFileName);
            if (File.Exists(elevatedSubdirPath))
            {
                return elevatedSubdirPath;
            }

            string rootInstallPath = Path.Combine(programFiles, "VERGIL", LauncherFileName);
            if (File.Exists(rootInstallPath))
            {
                return rootInstallPath;
            }

            return elevatedSubdirPath;
        }

        return localCandidate;
    }

    // Atomic write/delete/ACL/ownership rights + raw Win32 GENERIC_WRITE (0x40000000) / GENERIC_ALL (0x10000000).
    // IMPORTANT: Never OR composite FileSystemRights.Modify (0x001301BF) or FileSystemRights.FullControl (0x001F01FF)
    // into a bitmask check, because those composite flags include ReadAndExecute (0x001200A9) and Synchronize (0x00100000),
    // which would falsely reject legitimate BUILTIN\Users ReadAndExecute ACEs.
    internal const uint UnprivilegedForbiddenAccessMask =
        (uint)FileSystemRights.WriteData                      // 0x00000002 (CreateFiles)
        | (uint)FileSystemRights.AppendData                   // 0x00000004 (CreateDirectories)
        | (uint)FileSystemRights.WriteExtendedAttributes      // 0x00000010
        | (uint)FileSystemRights.DeleteSubdirectoriesAndFiles // 0x00000040
        | (uint)FileSystemRights.WriteAttributes              // 0x00000100
        | (uint)FileSystemRights.Delete                       // 0x00010000
        | (uint)FileSystemRights.ChangePermissions            // 0x00040000 (WRITE_DAC)
        | (uint)FileSystemRights.TakeOwnership                // 0x00080000 (WRITE_OWNER)
        | 0x40000000u                                         // GENERIC_WRITE
        | 0x10000000u;                                        // GENERIC_ALL

    internal static bool HasForbiddenUnprivilegedWriteMask(FileSystemRights rights) =>
        HasForbiddenUnprivilegedWriteMask(unchecked((uint)rights));

    internal static bool HasForbiddenUnprivilegedWriteMask(uint accessMask) =>
        (accessMask & UnprivilegedForbiddenAccessMask) != 0;

    public TrustedDeploymentCheckResult ValidateElevatedExecutable(string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return new TrustedDeploymentCheckResult(false, null, "Elevated helper path is empty.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidatePath);
        }
        catch
        {
            return new TrustedDeploymentCheckResult(false, null, "Elevated helper path is malformed.");
        }

        if (!Path.GetFileName(fullPath).Equals(LauncherFileName, StringComparison.OrdinalIgnoreCase))
        {
            return new TrustedDeploymentCheckResult(
                false,
                fullPath,
                $"Elevation blocked: direct elevation of '{Path.GetFileName(fullPath)}' is not permitted. Elevated monitoring must launch exclusively through native '{LauncherFileName}'.");
        }

        if (!File.Exists(fullPath))
        {
            return new TrustedDeploymentCheckResult(
                false,
                fullPath,
                $"{LauncherFileName} was not found at '{fullPath}'. Deploy the protected VERGIL launcher and helper bundle to '{RecommendedInstallDir}'.");
        }

        // Reject reparse points / symbolic links / junctions anywhere along the executable or its directory tree.
        if (HasReparsePointInPath(fullPath))
        {
            return new TrustedDeploymentCheckResult(
                false,
                fullPath,
                "Elevation blocked: executable path contains a symbolic link, junction, or reparse point.");
        }

        // Must reside inside an OS-protected Program Files root.
        if (!IsInsideProtectedProgramFilesRoot(fullPath))
        {
            return new TrustedDeploymentCheckResult(
                false,
                fullPath,
                $"Elevation blocked: '{Path.GetDirectoryName(fullPath)}' is outside OS-protected Program Files directories. Deploy VERGIL to '{RecommendedInstallDir}' before enabling Advanced Monitoring.");
        }

        // Verify NTFS ACLs do not allow unprivileged users to modify intermediate Program Files subdirectories,
        // the deployment directory, or the launcher binary.
        string? directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return new TrustedDeploymentCheckResult(false, fullPath, "Elevation blocked: unable to resolve helper directory.");
        }

        if (!HasRestrictiveParentDirectories(directory, out string? parentAclDetail))
        {
            return new TrustedDeploymentCheckResult(
                false,
                fullPath,
                $"Elevation blocked: parent directory NTFS permissions allow non-administrator modification ({parentAclDetail}).");
        }

        string? exeAclDetail = null;
        if (!HasRestrictiveAcl(directory, isDirectory: true, out string? dirAclDetail)
            || !HasRestrictiveAcl(fullPath, isDirectory: false, out exeAclDetail))
        {
            string detail = dirAclDetail ?? exeAclDetail ?? "unprivileged write permission detected";
            return new TrustedDeploymentCheckResult(
                false,
                fullPath,
                $"Elevation blocked: NTFS permissions on {LauncherFileName} or its directory allow non-administrator modification ({detail}).");
        }

        string workerExe = Path.Combine(directory, WorkerFileName);
        if (!File.Exists(workerExe))
        {
            return new TrustedDeploymentCheckResult(
                false,
                fullPath,
                $"Elevation blocked: sibling worker '{WorkerFileName}' is missing from '{directory}'.");
        }

        string depsJson = Path.Combine(directory, "Vergil.Elevated.deps.json");
        string runtimeConfigJson = Path.Combine(directory, "Vergil.Elevated.runtimeconfig.json");
        if (!File.Exists(depsJson) || !File.Exists(runtimeConfigJson))
        {
            return new TrustedDeploymentCheckResult(
                false,
                fullPath,
                "Elevation blocked: required runtime configuration files (Vergil.Elevated.deps.json / runtimeconfig.json) are missing from the protected directory.");
        }

        // Enforce self-contained local .NET host/runtime binaries inside the ACL-protected directory
        // so the apphost never consults DOTNET_ROOT / external shared frameworks before managed Main.
        string[] requiredSelfContainedBinaries = ["hostfxr.dll", "hostpolicy.dll", "coreclr.dll"];
        foreach (string requiredBin in requiredSelfContainedBinaries)
        {
            string binPath = Path.Combine(directory, requiredBin);
            if (!File.Exists(binPath))
            {
                return new TrustedDeploymentCheckResult(
                    false,
                    fullPath,
                    $"Elevation blocked: Vergil.Elevated must be deployed self-contained (missing '{requiredBin}' in protected directory) to prevent DOTNET_ROOT / shared-framework hijacking.");
            }
        }

        // Verify runtimeconfig.json is strictly self-contained and explicitly disables DOTNET_STARTUP_HOOKS.
        if (!ValidateRuntimeConfigJson(runtimeConfigJson, out string runtimeConfigReason))
        {
            return new TrustedDeploymentCheckResult(false, fullPath, runtimeConfigReason);
        }

        // Recursively verify every subdirectory and file in the protected deployment directory has no reparse points
        // and cannot be modified by non-administrators.
        try
        {
            foreach (string subDir in Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories))
            {
                if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0
                    || !HasRestrictiveAcl(subDir, isDirectory: true))
                {
                    return new TrustedDeploymentCheckResult(
                        false,
                        fullPath,
                        $"Elevation blocked: subdirectory '{Path.GetRelativePath(directory, subDir)}' is a reparse point or writable by non-administrators.");
                }
            }

            foreach (string depFile in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                if ((File.GetAttributes(depFile) & FileAttributes.ReparsePoint) != 0
                    || !HasRestrictiveAcl(depFile, isDirectory: false))
                {
                    return new TrustedDeploymentCheckResult(
                        false,
                        fullPath,
                        $"Elevation blocked: deployed file '{Path.GetRelativePath(directory, depFile)}' is a reparse point or writable by non-administrators.");
                }
            }
        }
        catch
        {
            return new TrustedDeploymentCheckResult(
                false,
                fullPath,
                "Elevation blocked: unable to verify NTFS permissions on deployed helper directory tree.");
        }

        return new TrustedDeploymentCheckResult(
            true,
            fullPath,
            "Trusted read-only self-contained deployment location, runtime configuration, and dependencies verified.");
    }

    /// <summary>
    /// Validates Vergil.Elevated.runtimeconfig.json to ensure:
    /// 1. Self-contained deployment (no external 'framework' / 'frameworks' or 'additionalProbingPaths').
    /// 2. Startup hooks explicitly disabled ('System.StartupHookProvider.IsSupported' == false).
    /// 3. No injected STARTUP_HOOKS, ADDITIONAL_DEPS, or PROBING_DIRECTORIES config properties.
    /// </summary>
    public static bool ValidateRuntimeConfigJson(string runtimeConfigPath, out string reason)
    {
        try
        {
            using FileStream stream = File.OpenRead(runtimeConfigPath);
            using JsonDocument doc = JsonDocument.Parse(stream);
            return ValidateRuntimeConfigJsonContent(doc.RootElement, out reason);
        }
        catch (Exception ex)
        {
            reason = $"Elevation blocked: unable to parse Vergil.Elevated.runtimeconfig.json ({ex.Message}).";
            return false;
        }
    }

    public static bool ValidateRuntimeConfigJsonContent(JsonElement root, out string reason)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("runtimeOptions", out JsonElement runtimeOptions)
            || runtimeOptions.ValueKind != JsonValueKind.Object)
        {
            reason = "Elevation blocked: Vergil.Elevated.runtimeconfig.json is missing a valid 'runtimeOptions' section.";
            return false;
        }

        if (runtimeOptions.TryGetProperty("framework", out _) || runtimeOptions.TryGetProperty("frameworks", out _))
        {
            reason = "Elevation blocked: Vergil.Elevated.runtimeconfig.json references an external shared framework. Deploy self-contained to prevent DOTNET_ROOT / DOTNET_ADDITIONAL_DEPS hijacking.";
            return false;
        }

        if (runtimeOptions.TryGetProperty("additionalProbingPaths", out _))
        {
            reason = "Elevation blocked: Vergil.Elevated.runtimeconfig.json declares 'additionalProbingPaths'.";
            return false;
        }

        if (!runtimeOptions.TryGetProperty("configProperties", out JsonElement configProps)
            || configProps.ValueKind != JsonValueKind.Object)
        {
            reason = "Elevation blocked: Vergil.Elevated.runtimeconfig.json is missing 'configProperties' with StartupHookProvider disabled.";
            return false;
        }

        if (!configProps.TryGetProperty("System.StartupHookProvider.IsSupported", out JsonElement startupHookProp)
            || startupHookProp.ValueKind != JsonValueKind.False)
        {
            reason = "Elevation blocked: Vergil.Elevated.runtimeconfig.json must explicitly set 'System.StartupHookProvider.IsSupported' to false to block DOTNET_STARTUP_HOOKS.";
            return false;
        }

        foreach (JsonProperty prop in configProps.EnumerateObject())
        {
            if (prop.Name.Equals("STARTUP_HOOKS", StringComparison.OrdinalIgnoreCase)
                || prop.Name.Equals("ADDITIONAL_DEPS", StringComparison.OrdinalIgnoreCase)
                || prop.Name.Equals("PROBING_DIRECTORIES", StringComparison.OrdinalIgnoreCase))
            {
                reason = $"Elevation blocked: Vergil.Elevated.runtimeconfig.json contains forbidden config property '{prop.Name}'.";
                return false;
            }
        }

        reason = "Runtime configuration verified (self-contained, startup hooks disabled).";
        return true;
    }

    private static readonly string[] BlockedEnvPrefixes =
    [
        "DOTNET_ROOT",
        "CORECLR_",
        "COR_",
        "COMPlus_",
        "DOTNET_PROFILER",
        "DOTNET_AltJit"
    ];

    private static readonly HashSet<string> BlockedEnvExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "DOTNET_STARTUP_HOOKS",
        "DOTNET_ADDITIONAL_DEPS",
        "DOTNET_SHARED_STORE",
        "DOTNET_MULTILEVEL_LOOKUP",
        "DOTNET_BUNDLE_EXTRACT_BASE_DIR",
        "DOTNET_ENABLE_PROFILING",
        "DOTNET_DiagnosticPorts",
        "DOTNET_DefaultDiagnosticPortSuspend",
        "DOTNET_JitName",
        "DOTNET_GCName",
        "DOTNET_ROLL_FORWARD",
        "DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX",
        "DOTNET_ROLL_FORWARD_TO_PRERELEASE"
    };

    /// <summary>
    /// Checks both the current process environment and persistent HKCU\Environment (which Windows AppInfo
    /// merges into elevated split-token processes launched via ShellExecuteEx "runas") for pre-Main CLR,
    /// runtime-resolution, startup-hook, profiler, JIT/GC override, or diagnostic-port variables.
    /// </summary>
    public LaunchEnvironmentCheckResult ValidateLaunchEnvironment()
    {
        var processVars = new List<KeyValuePair<string, string?>>();
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key)
            {
                processVars.Add(new KeyValuePair<string, string?>(key, entry.Value?.ToString()));
            }
        }

        LaunchEnvironmentCheckResult procCheck = ValidateEnvironmentVariables(processVars, "process environment");
        if (!procCheck.IsSafe)
        {
            return procCheck;
        }

        var hkcuVars = new List<KeyValuePair<string, string?>>();
        try
        {
            using RegistryKey? envKey = Registry.CurrentUser.OpenSubKey("Environment", writable: false);
            if (envKey is not null)
            {
                foreach (string name in envKey.GetValueNames())
                {
                    hkcuVars.Add(new KeyValuePair<string, string?>(name, envKey.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString()));
                }
            }
        }
        catch
        {
            return new LaunchEnvironmentCheckResult(
                false,
                Array.Empty<string>(),
                "Elevation blocked: unable to inspect HKCU\\Environment for pre-Main .NET/CLR override variables.");
        }

        return ValidateEnvironmentVariables(hkcuVars, @"HKCU\Environment");
    }

    public static LaunchEnvironmentCheckResult ValidateEnvironmentVariables(
        IEnumerable<KeyValuePair<string, string?>> variables,
        string sourceLabel)
    {
        var blocked = new List<string>();

        foreach (var (name, rawValue) in variables)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(rawValue))
            {
                continue;
            }

            if (IsDangerousPreMainVariable(name, rawValue))
            {
                blocked.Add(name);
            }
        }

        if (blocked.Count > 0)
        {
            var distinct = blocked.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            return new LaunchEnvironmentCheckResult(
                false,
                distinct,
                $"Elevation blocked: unsafe .NET/CLR pre-Main override variable(s) detected in {sourceLabel}: {string.Join(", ", distinct)}. Remove these variables before enabling Advanced Monitoring.");
        }

        return new LaunchEnvironmentCheckResult(true, Array.Empty<string>(), $"Launch {sourceLabel} verified clean of pre-Main CLR overrides.");
    }

    private static bool IsDangerousPreMainVariable(string name, string value)
    {
        if (name.Equals("DOTNET_EnableDiagnostics", StringComparison.OrdinalIgnoreCase)
            || name.Equals("DOTNET_MULTILEVEL_LOOKUP", StringComparison.OrdinalIgnoreCase))
        {
            // Explicitly setting =0 disables diagnostics or multi-level lookup (benign); any other non-empty value is rejected.
            return !value.Trim().Equals("0", StringComparison.Ordinal);
        }

        if (name.StartsWith("DOTNET_ROOT", StringComparison.OrdinalIgnoreCase))
        {
            // Permit only the OS-protected Program Files\dotnet root (set legitimately by dotnet CLI/installers);
            // block any user-writable, relative, malformed, or reparse-pointed DOTNET_ROOT override.
            return !IsTrustedDotNetRoot(value);
        }

        if (BlockedEnvExactNames.Contains(name))
        {
            return true;
        }

        foreach (string prefix in BlockedEnvPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTrustedDotNetRoot(string rawPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(rawPath) || !Path.IsPathFullyQualified(rawPath))
            {
                return false;
            }

            string fullPath = Path.GetFullPath(rawPath).TrimEnd(Path.DirectorySeparatorChar);
            string[] allowedRoots =
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet")
            ];

            bool matchesProgramFilesDotnet = allowedRoots.Any(r =>
                !string.IsNullOrWhiteSpace(r)
                && fullPath.Equals(Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase));

            if (!matchesProgramFilesDotnet)
            {
                return false;
            }

            return !Directory.Exists(fullPath) || !HasReparsePointInPath(fullPath);
        }
        catch
        {
            return false;
        }
    }

    public static (bool Installed, string? Version) ProbePawnIoRegistryReadOnly()
    {
        const string subKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO";
        foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = baseKey.OpenSubKey(subKey, writable: false);
                string? val = key?.GetValue("DisplayVersion")?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    return (true, val);
                }
            }
            catch
            {
                // Ignore inaccessible registry view.
            }
        }
        return (false, null);
    }

    private static bool IsInsideProtectedProgramFilesRoot(string fullPath)
    {
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        ];

        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            string normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (fullPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasReparsePointInPath(string fullPath)
    {
        try
        {
            if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }

            DirectoryInfo? dir = new FileInfo(fullPath).Directory;
            while (dir is not null)
            {
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
                dir = dir.Parent;
            }
        }
        catch
        {
            return true; // Fail closed on attribute read failure.
        }

        return false;
    }

    private static bool HasRestrictiveParentDirectories(string directory, out string? failureDetail)
    {
        failureDetail = null;
        try
        {
            DirectoryInfo? parent = new DirectoryInfo(directory).Parent;
            while (parent is not null && IsStrictlyInsideProtectedProgramFilesRoot(parent.FullName))
            {
                if (!HasRestrictiveAcl(parent.FullName, isDirectory: true, out failureDetail))
                {
                    return false;
                }
                parent = parent.Parent;
            }
            return true;
        }
        catch
        {
            failureDetail = "unable to inspect parent directory ACL";
            return false;
        }
    }

    private static bool IsStrictlyInsideProtectedProgramFilesRoot(string fullDirPath)
    {
        string normalizedDir = Path.GetFullPath(fullDirPath).TrimEnd(Path.DirectorySeparatorChar);
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        ];

        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            string normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            if (normalizedDir.Length > normalizedRoot.Length
                && normalizedDir.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasRestrictiveAcl(string path, bool isDirectory) =>
        HasRestrictiveAcl(path, isDirectory, out _);

    private static bool HasRestrictiveAcl(string path, bool isDirectory, out string? failureDetail)
    {
        failureDetail = null;
        try
        {
            FileSystemSecurity security = isDirectory
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Access);

            var disallowedSids = new HashSet<SecurityIdentifier>
            {
                new(WellKnownSidType.WorldSid, null),
                new(WellKnownSidType.AuthenticatedUserSid, null),
                new(WellKnownSidType.BuiltinUsersSid, null),
                new(WellKnownSidType.InteractiveSid, null)
            };

            SecurityIdentifier? currentUserSid = WindowsIdentity.GetCurrent().User;
            bool isCurrentAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
            if (!isCurrentAdmin && currentUserSid is not null)
            {
                disallowedSids.Add(currentUserSid);
            }

            AuthorizationRuleCollection rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            foreach (AuthorizationRule rule in rules)
            {
                if (rule is not FileSystemAccessRule fsRule || fsRule.AccessControlType != AccessControlType.Allow)
                {
                    continue;
                }

                if (fsRule.IdentityReference is SecurityIdentifier sid && disallowedSids.Contains(sid))
                {
                    if (HasForbiddenUnprivilegedWriteMask(fsRule.FileSystemRights))
                    {
                        failureDetail = $"{path} grants {sid.Value} mask 0x{unchecked((uint)fsRule.FileSystemRights):X8}";
                        return false;
                    }
                }
            }

            return true;
        }
        catch
        {
            failureDetail = $"unable to read DACL for {path}";
            return false; // Fail closed.
        }
    }
}
