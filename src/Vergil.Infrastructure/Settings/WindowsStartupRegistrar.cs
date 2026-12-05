using System.IO;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Vergil.Core.Persistence;
using Vergil.Core.Settings;

namespace Vergil.Infrastructure.Settings;

public sealed record StartupRegistryValueSnapshot(
    string? StringValue,
    StartupRegistryValueKind Kind);

/// <summary>
/// Abstraction over HKCU\Software\Microsoft\Windows\CurrentVersion\Run so tests never modify
/// the user's actual Windows startup registry entries.
/// </summary>
public interface IStartupRunKeyBackend
{
    string? GetValue(string valueName);
    void SetValue(string valueName, string commandLine);
    void DeleteValue(string valueName);

    StartupRegistryValueSnapshot GetValueWithKind(string valueName)
    {
        string? val = GetValue(valueName);
        if (val is null)
        {
            return new StartupRegistryValueSnapshot(null, StartupRegistryValueKind.None);
        }
        return val.StartsWith("<non-string:", StringComparison.Ordinal)
            ? new StartupRegistryValueSnapshot(val, StartupRegistryValueKind.Other)
            : new StartupRegistryValueSnapshot(val, StartupRegistryValueKind.String);
    }

    void SetValueWithKind(string valueName, string commandLine, StartupRegistryValueKind kind) =>
        SetValue(valueName, commandLine);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsHkcuRunKeyBackend : IStartupRunKeyBackend
{
    public const string RunSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public string? GetValue(string valueName) => GetValueWithKind(valueName).StringValue;

    public StartupRegistryValueSnapshot GetValueWithKind(string valueName)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: false);
        if (key is null)
        {
            return new StartupRegistryValueSnapshot(null, StartupRegistryValueKind.None);
        }

        object? raw = key.GetValue(valueName, defaultValue: null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (raw is null)
        {
            return new StartupRegistryValueSnapshot(null, StartupRegistryValueKind.None);
        }

        RegistryValueKind winKind = key.GetValueKind(valueName);
        StartupRegistryValueKind mappedKind = winKind switch
        {
            RegistryValueKind.String => StartupRegistryValueKind.String,
            RegistryValueKind.ExpandString => StartupRegistryValueKind.ExpandString,
            _ => StartupRegistryValueKind.Other
        };

        if (raw is string s && mappedKind is StartupRegistryValueKind.String or StartupRegistryValueKind.ExpandString)
        {
            return new StartupRegistryValueSnapshot(s, mappedKind);
        }

        return new StartupRegistryValueSnapshot($"<non-string:{winKind}>", StartupRegistryValueKind.Other);
    }

    public void SetValue(string valueName, string commandLine) =>
        SetValueWithKind(valueName, commandLine, StartupRegistryValueKind.String);

    public void SetValueWithKind(string valueName, string commandLine, StartupRegistryValueKind kind)
    {
        RegistryValueKind winKind = kind == StartupRegistryValueKind.ExpandString
            ? RegistryValueKind.ExpandString
            : RegistryValueKind.String;
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunSubKeyPath, writable: true)
            ?? throw new InvalidOperationException("Unable to open HKCU Run registry key.");
        key.SetValue(valueName, commandLine, winKind);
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

    private readonly object _mutationSync = new();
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
        return BuildStatus(eligible, reason, resolvedPath, out _);
    }

    private StartupRegistrationStatus BuildStatus(
        bool eligible,
        string? ineligibleReason,
        string resolvedPath,
        out StartupRegistryValueSnapshot rawSnapshot)
    {
        rawSnapshot = new StartupRegistryValueSnapshot(null, StartupRegistryValueKind.None);
        StartupEntryOwnership ownership = StartupEntryOwnership.NotPresent;
        bool? isRegistered = false;
        bool? registeredStartMinimized = null;
        bool hasUnrelatedEntry = false;
        string? readError = null;

        try
        {
            rawSnapshot = _registryBackend.GetValueWithKind(RegistryValueName);
            if (rawSnapshot.Kind == StartupRegistryValueKind.Other)
            {
                ownership = StartupEntryOwnership.UnrelatedEntry;
                hasUnrelatedEntry = true;
            }
            else if (rawSnapshot.StringValue is not null)
            {
                if (IsOwnedByCurrentVergil(rawSnapshot.StringValue, resolvedPath, out bool hasMinimizedFlag))
                {
                    ownership = StartupEntryOwnership.OwnedByCurrentVergil;
                    isRegistered = true;
                    registeredStartMinimized = hasMinimizedFlag;
                }
                else
                {
                    ownership = StartupEntryOwnership.UnrelatedEntry;
                    hasUnrelatedEntry = true;
                }
            }
        }
        catch (Exception ex)
        {
            isRegistered = null;
            ownership = StartupEntryOwnership.Unreadable;
            readError = ex.Message;
        }

        return new StartupRegistrationStatus(
            IsRegistered: isRegistered,
            IsCurrentPathEligible: eligible,
            CurrentExecutablePath: resolvedPath,
            IneligibleReason: eligible ? null : ineligibleReason,
            EntryOwnership: ownership,
            RegisteredStartMinimized: registeredStartMinimized,
            HasUnrelatedEntry: hasUnrelatedEntry,
            HasStateDiscrepancy: hasUnrelatedEntry || readError is not null,
            DiscrepancyMessage: hasUnrelatedEntry
                ? "An unrelated HKCU Run startup entry named 'VERGIL' exists and will not be overwritten or removed."
                : (readError is not null ? $"Unable to read Windows startup registry entry: {readError}" : null),
            RegistryReadError: readError);
    }

    /// <summary>
    /// Serializes VERGIL-originated startup changes, validates strict ownership before modification,
    /// and re-reads to verify the final observed registry state before reporting success (V-29 / R-011B-05).
    /// Note: Standard Windows HKCU Registry APIs do not provide atomic cross-process compare-and-swap
    /// against arbitrary external writers; serialization + pre-write revalidation + post-write verification
    /// detect and mitigate concurrent modifications conservatively without blind retries.
    /// </summary>
    public StartupRegistrationUpdateResult Apply(bool enable, bool startMinimized)
    {
        lock (_mutationSync)
        {
            (bool eligible, string? reason, string resolvedPath) = ValidateExecutablePath(_currentExecutablePath);
            StartupRegistrationStatus beforeStatus = BuildStatus(eligible, reason, resolvedPath, out StartupRegistryValueSnapshot beforeSnap);
            string? existingValue = beforeSnap.StringValue;
            StartupRegistryValueKind existingKind = beforeSnap.Kind;

            if (beforeStatus.EntryOwnership == StartupEntryOwnership.Unreadable)
            {
                return new StartupRegistrationUpdateResult(
                    Succeeded: false,
                    Status: beforeStatus,
                    ErrorMessage: $"Unable to inspect existing Windows startup registration before modification: {beforeStatus.RegistryReadError}",
                    PreviousRegistryValue: null,
                    AppliedRegistryValue: null,
                    RegistryModified: false,
                    FinalStateVerified: false,
                    PreviousValueKind: StartupRegistryValueKind.None,
                    AppliedValueKind: StartupRegistryValueKind.None);
            }

            if (!enable)
            {
                if (beforeStatus.EntryOwnership == StartupEntryOwnership.NotPresent)
                {
                    return new StartupRegistrationUpdateResult(
                        Succeeded: true,
                        Status: beforeStatus,
                        ErrorMessage: null,
                        PreviousRegistryValue: null,
                        AppliedRegistryValue: null,
                        RegistryModified: false,
                        FinalStateVerified: true,
                        PreviousValueKind: StartupRegistryValueKind.None,
                        AppliedValueKind: StartupRegistryValueKind.None);
                }

                if (beforeStatus.EntryOwnership != StartupEntryOwnership.OwnedByCurrentVergil)
                {
                    return new StartupRegistrationUpdateResult(
                        Succeeded: false,
                        Status: beforeStatus,
                        ErrorMessage: "Cannot disable Windows startup: the existing HKCU Run entry named 'VERGIL' is not owned by this VERGIL installation and was left untouched.",
                        PreviousRegistryValue: existingValue,
                        AppliedRegistryValue: existingValue,
                        RegistryModified: false,
                        FinalStateVerified: false,
                        PreviousValueKind: existingKind,
                        AppliedValueKind: existingKind);
                }

                try
                {
                    _registryBackend.DeleteValue(RegistryValueName);
                }
                catch (Exception ex)
                {
                    StartupRegistrationStatus afterErrStatus = BuildStatus(eligible, reason, resolvedPath, out _);
                    return new StartupRegistrationUpdateResult(
                        Succeeded: false,
                        Status: afterErrStatus,
                        ErrorMessage: $"Failed to remove Windows startup registration: {ex.Message}",
                        PreviousRegistryValue: existingValue,
                        AppliedRegistryValue: existingValue,
                        RegistryModified: false,
                        FinalStateVerified: false,
                        PreviousValueKind: existingKind,
                        AppliedValueKind: existingKind);
                }

                // R-011B-05: Verify actual final registry state after delete; never report success unless verified.
                StartupRegistrationStatus afterDeleteStatus = BuildStatus(eligible, reason, resolvedPath, out StartupRegistryValueSnapshot afterDeleteSnap);
                bool deleteVerified = afterDeleteStatus.EntryOwnership == StartupEntryOwnership.NotPresent
                    && afterDeleteStatus.IsRegistered == false;

                if (!deleteVerified)
                {
                    string mismatchMsg = "Windows startup removal was sent, but post-write verification observed that an HKCU Run entry named 'VERGIL' is still present or unreadable. No additional overwrite was performed.";
                    StartupRegistrationStatus flagged = afterDeleteStatus with
                    {
                        HasStateDiscrepancy = true,
                        DiscrepancyMessage = mismatchMsg
                    };
                    return new StartupRegistrationUpdateResult(
                        Succeeded: false,
                        Status: flagged,
                        ErrorMessage: mismatchMsg,
                        PreviousRegistryValue: existingValue,
                        AppliedRegistryValue: afterDeleteSnap.StringValue,
                        RegistryModified: true,
                        FinalStateVerified: false,
                        PreviousValueKind: existingKind,
                        AppliedValueKind: afterDeleteSnap.Kind);
                }

                _ = _activitySink?.TryRecordEvent(new ActivityEventCreateRequest(
                    ActivityCategory.System,
                    ActivitySeverity.Info,
                    "startup:disabled",
                    "Windows startup disabled",
                    "Removed VERGIL per-user startup registration from HKCU Run.",
                    ActivityResult.Success));

                return new StartupRegistrationUpdateResult(
                    Succeeded: true,
                    Status: afterDeleteStatus,
                    ErrorMessage: null,
                    PreviousRegistryValue: existingValue,
                    AppliedRegistryValue: null,
                    RegistryModified: true,
                    FinalStateVerified: true,
                    PreviousValueKind: existingKind,
                    AppliedValueKind: StartupRegistryValueKind.None);
            }

            if (!eligible)
            {
                return new StartupRegistrationUpdateResult(
                    Succeeded: false,
                    Status: beforeStatus,
                    ErrorMessage: reason,
                    PreviousRegistryValue: existingValue,
                    AppliedRegistryValue: existingValue,
                    RegistryModified: false,
                    FinalStateVerified: false,
                    PreviousValueKind: existingKind,
                    AppliedValueKind: existingKind);
            }

            // V-29: Never overwrite an unrelated same-name registry entry!
            if (beforeStatus.EntryOwnership == StartupEntryOwnership.UnrelatedEntry)
            {
                return new StartupRegistrationUpdateResult(
                    Succeeded: false,
                    Status: beforeStatus,
                    ErrorMessage: "Cannot enable Windows startup: an unrelated HKCU Run entry named 'VERGIL' already exists and will not be overwritten.",
                    PreviousRegistryValue: existingValue,
                    AppliedRegistryValue: existingValue,
                    RegistryModified: false,
                    FinalStateVerified: false,
                    PreviousValueKind: existingKind,
                    AppliedValueKind: existingKind);
            }

            string commandLine = BuildOwnedCommandLine(resolvedPath, startMinimized);

            // Idempotent no-op when the exact owned entry is already present.
            if (beforeStatus.EntryOwnership == StartupEntryOwnership.OwnedByCurrentVergil
                && string.Equals(existingValue?.Trim(), commandLine, StringComparison.OrdinalIgnoreCase))
            {
                return new StartupRegistrationUpdateResult(
                    Succeeded: true,
                    Status: beforeStatus,
                    ErrorMessage: null,
                    PreviousRegistryValue: existingValue,
                    AppliedRegistryValue: existingValue,
                    RegistryModified: false,
                    FinalStateVerified: true,
                    PreviousValueKind: existingKind,
                    AppliedValueKind: existingKind);
            }

            try
            {
                _registryBackend.SetValueWithKind(RegistryValueName, commandLine, StartupRegistryValueKind.String);
            }
            catch (Exception ex)
            {
                StartupRegistrationStatus afterErrStatus = BuildStatus(eligible, reason, resolvedPath, out _);
                return new StartupRegistrationUpdateResult(
                    Succeeded: false,
                    Status: afterErrStatus,
                    ErrorMessage: $"Failed to register Windows startup entry: {ex.Message}",
                    PreviousRegistryValue: existingValue,
                    AppliedRegistryValue: existingValue,
                    RegistryModified: false,
                    FinalStateVerified: false,
                    PreviousValueKind: existingKind,
                    AppliedValueKind: existingKind);
            }

            // R-011B-05: Verify actual final observed registry state matches the intended command line & flags.
            StartupRegistrationStatus afterEnableStatus = BuildStatus(eligible, reason, resolvedPath, out StartupRegistryValueSnapshot afterEnableSnap);
            bool enableVerified = afterEnableStatus.EntryOwnership == StartupEntryOwnership.OwnedByCurrentVergil
                && afterEnableStatus.IsRegistered == true
                && afterEnableStatus.RegisteredStartMinimized == startMinimized
                && string.Equals(afterEnableSnap.StringValue?.Trim(), commandLine, StringComparison.OrdinalIgnoreCase);

            if (!enableVerified)
            {
                string mismatchMsg = "Windows startup registration write completed, but post-write verification observed a different or unreadable HKCU Run value (possible concurrent external modification). No additional overwrite was performed.";
                StartupRegistrationStatus flagged = afterEnableStatus with
                {
                    HasStateDiscrepancy = true,
                    DiscrepancyMessage = mismatchMsg
                };
                return new StartupRegistrationUpdateResult(
                    Succeeded: false,
                    Status: flagged,
                    ErrorMessage: mismatchMsg,
                    PreviousRegistryValue: existingValue,
                    AppliedRegistryValue: afterEnableSnap.StringValue,
                    RegistryModified: true,
                    FinalStateVerified: false,
                    PreviousValueKind: existingKind,
                    AppliedValueKind: afterEnableSnap.Kind);
            }

            _ = _activitySink?.TryRecordEvent(new ActivityEventCreateRequest(
                ActivityCategory.System,
                ActivitySeverity.Info,
                "startup:enabled",
                "Windows startup enabled",
                startMinimized
                    ? $"Registered installed VERGIL executable for per-user startup (minimized): {resolvedPath}"
                    : $"Registered installed VERGIL executable for per-user startup: {resolvedPath}",
                ActivityResult.Success));

            return new StartupRegistrationUpdateResult(
                Succeeded: true,
                Status: afterEnableStatus,
                ErrorMessage: null,
                PreviousRegistryValue: existingValue,
                AppliedRegistryValue: afterEnableSnap.StringValue,
                RegistryModified: true,
                FinalStateVerified: true,
                PreviousValueKind: existingKind,
                AppliedValueKind: afterEnableSnap.Kind);
        }
    }

    public StartupRegistrationCompensationResult Compensate(string? expectedCurrentValue, string? valueToRestore) =>
        Compensate(
            expectedCurrentValue,
            expectedCurrentValue is null ? StartupRegistryValueKind.None : StartupRegistryValueKind.String,
            valueToRestore,
            valueToRestore is null ? StartupRegistryValueKind.None : StartupRegistryValueKind.String);

    public StartupRegistrationCompensationResult Compensate(
        string? expectedCurrentValue,
        string? valueToRestore,
        StartupRegistryValueKind valueToRestoreKind) =>
        Compensate(
            expectedCurrentValue,
            expectedCurrentValue is null ? StartupRegistryValueKind.None : StartupRegistryValueKind.String,
            valueToRestore,
            valueToRestoreKind);

    public StartupRegistrationCompensationResult Compensate(
        string? expectedCurrentValue,
        StartupRegistryValueKind expectedCurrentValueKind,
        string? valueToRestore,
        StartupRegistryValueKind valueToRestoreKind)
    {
        lock (_mutationSync)
        {
            (bool eligible, string? reason, string resolvedPath) = ValidateExecutablePath(_currentExecutablePath);
            StartupRegistryValueSnapshot liveSnap;
            try
            {
                liveSnap = _registryBackend.GetValueWithKind(RegistryValueName);
            }
            catch (Exception ex)
            {
                return new StartupRegistrationCompensationResult(
                    Compensated: false,
                    SkippedDueToConcurrentModification: false,
                    Status: BuildStatus(eligible, reason, resolvedPath, out _),
                    ErrorMessage: $"Unable to inspect HKCU Run entry during rollback: {ex.Message}",
                    FinalStateVerified: false);
            }

            if (liveSnap.Kind == StartupRegistryValueKind.Other)
            {
                return new StartupRegistrationCompensationResult(
                    Compensated: false,
                    SkippedDueToConcurrentModification: true,
                    Status: BuildStatus(eligible, reason, resolvedPath, out _),
                    ErrorMessage: "HKCU Run entry is a non-string foreign value; rollback was skipped to preserve external data.",
                    FinalStateVerified: false);
            }

            // V-29 / R-011B-05 / R-011B-05-R2: Compare BOTH string content AND registry value kind before rollback!
            // An independent external change from REG_SZ to REG_EXPAND_SZ retaining the same string MUST be detected and skipped.
            string? liveValue = liveSnap.StringValue;
            bool liveValueMatches = string.Equals(liveValue, expectedCurrentValue, StringComparison.Ordinal);
            bool liveKindMatches = liveSnap.Kind == expectedCurrentValueKind;
            if (!liveValueMatches || !liveKindMatches)
            {
                return new StartupRegistrationCompensationResult(
                    Compensated: false,
                    SkippedDueToConcurrentModification: true,
                    Status: BuildStatus(eligible, reason, resolvedPath, out _),
                    ErrorMessage: !liveValueMatches
                        ? "Windows startup registry entry changed independently during the operation; rollback was skipped to avoid overwriting external modifications."
                        : $"Windows startup registry value type changed independently (expected {expectedCurrentValueKind}, observed {liveSnap.Kind}); rollback was skipped to avoid overwriting external modifications.",
                    FinalStateVerified: false);
            }

            StartupRegistryValueKind effectiveRestoreKind = valueToRestoreKind == StartupRegistryValueKind.ExpandString
                ? StartupRegistryValueKind.ExpandString
                : StartupRegistryValueKind.String;

            try
            {
                if (valueToRestore is null)
                {
                    if (liveValue is not null)
                    {
                        if (!IsOwnedByCurrentVergil(liveValue, resolvedPath, out _))
                        {
                            return new StartupRegistrationCompensationResult(
                                Compensated: false,
                                SkippedDueToConcurrentModification: true,
                                Status: BuildStatus(eligible, reason, resolvedPath, out _),
                                ErrorMessage: "Current HKCU Run entry is not owned by this VERGIL installation; rollback refused to delete it.",
                                FinalStateVerified: false);
                        }

                        _registryBackend.DeleteValue(RegistryValueName);
                    }
                }
                else
                {
                    if (!IsOwnedByCurrentVergil(valueToRestore, resolvedPath, out _))
                    {
                        return new StartupRegistrationCompensationResult(
                            Compensated: false,
                            SkippedDueToConcurrentModification: false,
                            Status: BuildStatus(eligible, reason, resolvedPath, out _),
                            ErrorMessage: "Previous registry value is not owned by this VERGIL installation; rollback refused to write it.",
                            FinalStateVerified: false);
                    }

                    _registryBackend.SetValueWithKind(RegistryValueName, valueToRestore, effectiveRestoreKind);
                }
            }
            catch (Exception ex)
            {
                return new StartupRegistrationCompensationResult(
                    Compensated: false,
                    SkippedDueToConcurrentModification: false,
                    Status: BuildStatus(eligible, reason, resolvedPath, out _),
                    ErrorMessage: $"Failed to roll back HKCU Run entry: {ex.Message}",
                    FinalStateVerified: false);
            }

            // R-011B-05 / R-011B-05-R2: Require exact post-compensation verification (string AND value kind)!
            StartupRegistrationStatus afterCompStatus = BuildStatus(eligible, reason, resolvedPath, out StartupRegistryValueSnapshot afterCompSnap);
            bool restorationVerified = valueToRestore is null
                ? (afterCompStatus.EntryOwnership == StartupEntryOwnership.NotPresent && afterCompStatus.IsRegistered == false && afterCompSnap.Kind == StartupRegistryValueKind.None)
                : (afterCompStatus.EntryOwnership == StartupEntryOwnership.OwnedByCurrentVergil
                    && string.Equals(afterCompSnap.StringValue, valueToRestore, StringComparison.Ordinal)
                    && afterCompSnap.Kind == effectiveRestoreKind);

            if (!restorationVerified)
            {
                string mismatchErr = "Startup registry rollback write completed, but post-rollback verification observed a different value, registry type, or unreadable HKCU Run entry.";
                return new StartupRegistrationCompensationResult(
                    Compensated: false,
                    SkippedDueToConcurrentModification: false,
                    Status: afterCompStatus with { HasStateDiscrepancy = true, DiscrepancyMessage = mismatchErr },
                    ErrorMessage: mismatchErr,
                    FinalStateVerified: false);
            }

            return new StartupRegistrationCompensationResult(
                Compensated: true,
                SkippedDueToConcurrentModification: false,
                Status: afterCompStatus,
                ErrorMessage: null,
                FinalStateVerified: true);
        }
    }

    internal static string BuildOwnedCommandLine(string resolvedPath, bool startMinimized) =>
        startMinimized
            ? $"\"{resolvedPath}\" {MinimizedArgument}"
            : $"\"{resolvedPath}\"";

    internal static bool IsOwnedByCurrentVergil(string commandLine, string expectedResolvedExePath, out bool hasMinimizedFlag)
    {
        hasMinimizedFlag = false;
        if (string.IsNullOrWhiteSpace(commandLine) || string.IsNullOrWhiteSpace(expectedResolvedExePath))
        {
            return false;
        }

        if (!TryParseStartupCommandLine(commandLine, out string parsedExe, out string remainder))
        {
            return false;
        }

        string expectedCanonical = SafeGetFullPath(expectedResolvedExePath);
        string actualCanonical = SafeGetFullPath(parsedExe);
        if (!string.Equals(actualCanonical, expectedCanonical, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string trimmedArgs = remainder.Trim();
        if (trimmedArgs.Length == 0)
        {
            hasMinimizedFlag = false;
            return true;
        }

        if (string.Equals(trimmedArgs, MinimizedArgument, StringComparison.OrdinalIgnoreCase))
        {
            hasMinimizedFlag = true;
            return true;
        }

        // Unexpected/extra arguments -> do not claim ownership!
        return false;
    }

    internal static bool TryParseStartupCommandLine(string commandLine, out string executablePath, out string argumentsRemainder)
    {
        executablePath = string.Empty;
        argumentsRemainder = string.Empty;

        string trimmed = commandLine.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (trimmed[0] == '"')
        {
            int endQuote = trimmed.IndexOf('"', 1);
            if (endQuote <= 1)
            {
                return false;
            }

            executablePath = trimmed.Substring(1, endQuote - 1);
            argumentsRemainder = endQuote + 1 < trimmed.Length ? trimmed[(endQuote + 1)..] : string.Empty;
            return !string.IsNullOrWhiteSpace(executablePath);
        }

        int space = trimmed.IndexOf(' ');
        if (space > 0)
        {
            executablePath = trimmed.Substring(0, space);
            argumentsRemainder = trimmed[(space + 1)..];
        }
        else
        {
            executablePath = trimmed;
            argumentsRemainder = string.Empty;
        }

        return !string.IsNullOrWhiteSpace(executablePath);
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
