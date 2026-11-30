using System.IO;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Vergil.Core.Persistence;
using Vergil.Core.Settings;

namespace Vergil.Infrastructure.Settings;

/// <summary>
/// Abstraction over HKCU\Software\Microsoft\Windows\CurrentVersion\Run so tests never modify
/// the user's actual Windows startup registry entries.
/// </summary>
public interface IStartupRunKeyBackend
{
    string? GetValue(string valueName);
    void SetValue(string valueName, string commandLine);
    void DeleteValue(string valueName);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsHkcuRunKeyBackend : IStartupRunKeyBackend
{
    public const string RunSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public string? GetValue(string valueName)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: false);
        return key?.GetValue(valueName) as string;
    }

    public void SetValue(string valueName, string commandLine)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunSubKeyPath, writable: true)
            ?? throw new InvalidOperationException("Unable to open HKCU Run registry key.");
        key.SetValue(valueName, commandLine, RegistryValueKind.String);
    }

    public void DeleteValue(string valueName)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: true);
        if (key?.GetValue(valueName) is not null)
        {
            key.DeleteValue(valueName, throwOnMissingValue: false);
        }
    }
}

/// <summary>
/// Manages optional standard-user Windows startup registration (HKCU Run) strictly for stable,
/// installed Vergil.Desktop.exe locations. Rejects temporary, build output, and reparse-point paths.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsStartupRegistrar : IWindowsStartupRegistrar
{
    public const string RegistryValueName = "VERGIL";
    public const string ExpectedExecutableName = "Vergil.Desktop.exe";
    public const string MinimizedArgument = "--minimized";

    private static readonly string[] DisallowedPathSegments =
    [
        @"\bin\",
        @"\obj\",
        @"\debug\",
        @"\release\",
        @"\temp\",
        @"\tmp\",
        @"\.git\",
        @"\artifacts\",
        @"\downloads\",
        @"\publish\"
    ];

    private readonly string _currentExecutablePath;
    private readonly IStartupRunKeyBackend _registryBackend;
    private readonly IReadOnlyList<string> _approvedInstallRoots;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, bool> _containsReparsePoint;
    private readonly IActivityEventSink? _activitySink;

    public WindowsStartupRegistrar(
        string? currentExecutablePath = null,
        IStartupRunKeyBackend? registryBackend = null,
        IReadOnlyList<string>? approvedInstallRoots = null,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? containsReparsePoint = null,
        IActivityEventSink? activitySink = null)
    {
        _currentExecutablePath = string.IsNullOrWhiteSpace(currentExecutablePath)
            ? ResolveCurrentProcessPath()
            : currentExecutablePath;
        _registryBackend = registryBackend ?? new WindowsHkcuRunKeyBackend();
        _approvedInstallRoots = approvedInstallRoots ?? GetDefaultApprovedInstallRoots();
        _fileExists = fileExists ?? File.Exists;
        _containsReparsePoint = containsReparsePoint ?? HasAnyReparsePointInPath;
        _activitySink = activitySink;
    }

    public static IReadOnlyList<string> GetDefaultApprovedInstallRoots()
    {
        var roots = new List<string>();

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            roots.Add(NormalizeDirRoot(Path.Combine(programFiles, "VERGIL")));
        }

        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(programFilesX86))
        {
            roots.Add(NormalizeDirRoot(Path.Combine(programFilesX86, "VERGIL")));
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            roots.Add(NormalizeDirRoot(Path.Combine(localAppData, "Programs", "VERGIL")));
        }

        return roots;
    }

    public StartupRegistrationStatus GetStatus()
    {
        (bool eligible, string? reason, string resolvedPath) = ValidateExecutablePath(_currentExecutablePath);

        bool isRegistered = false;
        try
        {
            string? regValue = _registryBackend.GetValue(RegistryValueName);
            if (!string.IsNullOrWhiteSpace(regValue))
            {
                string registeredExe = ExtractExecutableFromCommandLine(regValue);
                isRegistered = !string.IsNullOrWhiteSpace(registeredExe)
                    && string.Equals(
                        SafeGetFullPath(registeredExe),
                        resolvedPath,
                        StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            isRegistered = false;
        }

        return new StartupRegistrationStatus(
            IsRegistered: isRegistered,
            IsCurrentPathEligible: eligible,
            CurrentExecutablePath: resolvedPath,
            IneligibleReason: eligible ? null : reason);
    }

    public StartupRegistrationUpdateResult Apply(bool enable, bool startMinimized)
    {
        if (!enable)
        {
            try
            {
                _registryBackend.DeleteValue(RegistryValueName);
                _activitySink?.RecordEvent(new ActivityEventCreateRequest(
                    ActivityCategory.System,
                    ActivitySeverity.Info,
                    "startup:disabled",
                    "Windows startup disabled",
                    "Removed VERGIL per-user startup registration from HKCU Run.",
                    ActivityResult.Success));

                return new StartupRegistrationUpdateResult(true, GetStatus());
            }
            catch (Exception ex)
            {
                return new StartupRegistrationUpdateResult(
                    false,
                    GetStatus(),
                    $"Failed to remove Windows startup registration: {ex.Message}");
            }
        }

        (bool eligible, string? reason, string resolvedPath) = ValidateExecutablePath(_currentExecutablePath);
        if (!eligible)
        {
            return new StartupRegistrationUpdateResult(
                false,
                new StartupRegistrationStatus(false, false, resolvedPath, reason),
                reason);
        }

        string commandLine = startMinimized
            ? $"\"{resolvedPath}\" {MinimizedArgument}"
            : $"\"{resolvedPath}\"";

        try
        {
            _registryBackend.SetValue(RegistryValueName, commandLine);
            _activitySink?.RecordEvent(new ActivityEventCreateRequest(
                ActivityCategory.System,
                ActivitySeverity.Info,
                "startup:enabled",
                "Windows startup enabled",
                startMinimized
                    ? $"Registered installed VERGIL executable for per-user startup (minimized): {resolvedPath}"
                    : $"Registered installed VERGIL executable for per-user startup: {resolvedPath}",
                ActivityResult.Success));

            return new StartupRegistrationUpdateResult(true, GetStatus());
        }
        catch (Exception ex)
        {
            return new StartupRegistrationUpdateResult(
                false,
                GetStatus(),
                $"Failed to register Windows startup entry: {ex.Message}");
        }
    }

    public (bool IsEligible, string? Reason, string ResolvedPath) ValidateExecutablePath(string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return (false, "Current executable path could not be determined.", string.Empty);
        }

        if (candidatePath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return (false, "Network or UNC paths cannot be registered for Windows startup.", candidatePath);
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidatePath.Trim());
        }
        catch
        {
            return (false, "Current executable path is malformed.", candidatePath);
        }

        if (!Path.IsPathRooted(fullPath))
        {
            return (false, "Startup registration requires an absolute local path.", fullPath);
        }

        string fileName = Path.GetFileName(fullPath);
        if (!string.Equals(fileName, ExpectedExecutableName, StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"Startup registration is restricted to {ExpectedExecutableName}.", fullPath);
        }

        if (!_fileExists(fullPath))
        {
            return (false, "Executable file does not exist at the expected path.", fullPath);
        }

        if (_containsReparsePoint(fullPath))
        {
            return (false, "Paths containing symbolic links, junctions, or reparse points cannot be registered for Windows startup.", fullPath);
        }

        // Reject temporary directories explicitly.
        string tempRoot = NormalizeDirRoot(Path.GetTempPath());
        if (fullPath.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Temporary locations cannot be registered for Windows startup. Install VERGIL to Program Files or LocalAppData\\Programs\\VERGIL.", fullPath);
        }

        // Reject build output and workspace directories.
        string normalizedLower = fullPath.Replace('/', '\\').ToLowerInvariant();
        foreach (string segment in DisallowedPathSegments)
        {
            if (normalizedLower.Contains(segment, StringComparison.Ordinal))
            {
                return (false, "Development, build output, or temporary directories cannot be registered for Windows startup. Deploy VERGIL to a stable installation folder (e.g. Program Files\\VERGIL or LocalAppData\\Programs\\VERGIL).", fullPath);
            }
        }

        bool underApprovedRoot = false;
        foreach (string root in _approvedInstallRoots)
        {
            string normalizedRoot = NormalizeDirRoot(root);
            if (fullPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                underApprovedRoot = true;
                break;
            }
        }

        if (!underApprovedRoot)
        {
            return (false, "Startup registration is only allowed from a stable installation directory (Program Files\\VERGIL or %LOCALAPPDATA%\\Programs\\VERGIL).", fullPath);
        }

        return (true, null, fullPath);
    }

    internal static string ExtractExecutableFromCommandLine(string commandLine)
    {
        string trimmed = commandLine.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        if (trimmed[0] == '"')
        {
            int endQuote = trimmed.IndexOf('"', 1);
            return endQuote > 1 ? trimmed.Substring(1, endQuote - 1) : string.Empty;
        }

        int space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed.Substring(0, space) : trimmed;
    }

    private static string ResolveCurrentProcessPath()
    {
        return Environment.ProcessPath
            ?? Path.Combine(AppContext.BaseDirectory, ExpectedExecutableName);
    }

    private static string NormalizeDirRoot(string dir)
    {
        string full = Path.GetFullPath(dir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full + Path.DirectorySeparatorChar;
    }

    private static string SafeGetFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch
        {
            return path.Trim();
        }
    }

    private static bool HasAnyReparsePointInPath(string fullPath)
    {
        try
        {
            if (File.Exists(fullPath))
            {
                FileAttributes fileAttr = File.GetAttributes(fullPath);
                if ((fileAttr & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }

            DirectoryInfo? dir = Directory.GetParent(fullPath);
            while (dir is not null)
            {
                if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
                dir = dir.Parent;
            }
        }
        catch
        {
            return true;
        }

        return false;
    }
}
