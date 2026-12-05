using System.Text.Json.Serialization;

namespace Vergil.Core.Settings;

/// <summary>
/// Supported UI languages for VERGIL.
/// </summary>
public static class SupportedLanguages
{
    public const string English = "en";
    public const string Italian = "it";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        English,
        Italian
    };

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return English;
        }

        string trimmed = value.Trim().ToLowerInvariant();
        if (trimmed == Italian || trimmed.StartsWith("it-", StringComparison.Ordinal))
        {
            return Italian;
        }

        return English;
    }
}

/// <summary>
/// Supported display unit systems. Persisted telemetry always preserves its canonical units;
/// display conversion is applied mathematically in the presentation layer.
/// </summary>
public static class SupportedUnitSystems
{
    public const string Binary = "binary";
    public const string Decimal = "decimal";

    public static string Normalize(string? value)
    {
        if (string.Equals(value?.Trim(), Decimal, StringComparison.OrdinalIgnoreCase))
        {
            return Decimal;
        }

        return Binary;
    }
}

/// <summary>
/// Configurable local notification preferences and conservative thresholds.
/// Thresholds are user-configurable notification triggers, not universal hardware safety limits.
/// </summary>
public sealed record NotificationSettings(
    [property: JsonPropertyName("enabled")] bool Enabled = true,
    [property: JsonPropertyName("cpuTempEnabled")] bool CpuTempEnabled = true,
    [property: JsonPropertyName("cpuTempThresholdC")] int CpuTempThresholdC = 85,
    [property: JsonPropertyName("gpuTempEnabled")] bool GpuTempEnabled = true,
    [property: JsonPropertyName("gpuTempThresholdC")] int GpuTempThresholdC = 85,
    [property: JsonPropertyName("ssdTempEnabled")] bool SsdTempEnabled = true,
    [property: JsonPropertyName("ssdTempThresholdC")] int SsdTempThresholdC = 60,
    [property: JsonPropertyName("smartWarningsEnabled")] bool SmartWarningsEnabled = true,
    [property: JsonPropertyName("lowDiskSpaceEnabled")] bool LowDiskSpaceEnabled = true,
    [property: JsonPropertyName("lowDiskSpaceThresholdPercent")] int LowDiskSpaceThresholdPercent = 10,
    [property: JsonPropertyName("lowBatteryEnabled")] bool LowBatteryEnabled = true,
    [property: JsonPropertyName("lowBatteryThresholdPercent")] int LowBatteryThresholdPercent = 20,
    [property: JsonPropertyName("monitoringErrorsEnabled")] bool MonitoringErrorsEnabled = true,
    [property: JsonPropertyName("operationCompletionsEnabled")] bool OperationCompletionsEnabled = true,
    [property: JsonPropertyName("cooldownSeconds")] int CooldownSeconds = 300)
{
    public static NotificationSettings Default { get; } = new();
}

/// <summary>
/// Versioned local application preferences persisted under %LOCALAPPDATA%\VERGIL\settings.json.
/// Advanced Monitoring is intentionally excluded and can never be auto-enabled at startup.
/// </summary>
public sealed record AppSettings(
    int SchemaVersion = AppSettings.CurrentSchemaVersion,
    string Language = SupportedLanguages.English,
    string UnitSystem = SupportedUnitSystems.Binary,
    int MonitoringIntervalSeconds = 2,
    bool StartWithWindows = false,
    bool StartMinimized = false,
    bool MinimizeToTrayOnClose = false,
    NotificationSettings? Notifications = null)
{
    public const int CurrentSchemaVersion = 1;
    public static readonly int[] AllowedMonitoringIntervalsSeconds = [2, 5, 10];

    public static AppSettings Default { get; } = new(
        SchemaVersion: CurrentSchemaVersion,
        Language: SupportedLanguages.English,
        UnitSystem: SupportedUnitSystems.Binary,
        MonitoringIntervalSeconds: 2,
        StartWithWindows: false,
        StartMinimized: false,
        MinimizeToTrayOnClose: false,
        Notifications: NotificationSettings.Default);

    public NotificationSettings EffectiveNotifications => Notifications ?? NotificationSettings.Default;
}

/// <summary>
/// Ownership classification of the HKCU Run value named "VERGIL" (V-29).
/// </summary>
public enum StartupEntryOwnership
{
    NotPresent,
    OwnedByCurrentVergil,
    UnrelatedEntry,
    Unreadable
}

/// <summary>
/// Validated startup registration state for the current executable path.
/// </summary>
public sealed record StartupRegistrationStatus(
    bool? IsRegistered,
    bool IsCurrentPathEligible,
    string CurrentExecutablePath,
    string? IneligibleReason = null,
    StartupEntryOwnership EntryOwnership = StartupEntryOwnership.NotPresent,
    bool? RegisteredStartMinimized = null,
    bool HasUnrelatedEntry = false,
    bool HasStateDiscrepancy = false,
    string? DiscrepancyMessage = null,
    string? RegistryReadError = null);

public enum StartupRegistryValueKind
{
    None = 0,
    String = 1,
    ExpandString = 2,
    Other = 3
}

/// <summary>
/// Result of applying or updating Windows startup registration (V-29 / R-011B-05).
/// Distinguishes registry modification from verified final state.
/// </summary>
public sealed record StartupRegistrationUpdateResult(
    bool Succeeded,
    StartupRegistrationStatus Status,
    string? ErrorMessage = null,
    string? PreviousRegistryValue = null,
    string? AppliedRegistryValue = null,
    bool RegistryModified = false,
    bool FinalStateVerified = false,
    StartupRegistryValueKind PreviousValueKind = StartupRegistryValueKind.None,
    StartupRegistryValueKind AppliedValueKind = StartupRegistryValueKind.None);

/// <summary>
/// Result of safely compensating (rolling back) a startup registry change after a settings save failure (V-29 / R-011B-05).
/// </summary>
public sealed record StartupRegistrationCompensationResult(
    bool Compensated,
    bool SkippedDueToConcurrentModification,
    StartupRegistrationStatus Status,
    string? ErrorMessage = null,
    bool FinalStateVerified = false);

/// <summary>
/// Full settings payload returned to the UI host bridge.
/// </summary>
public sealed record SettingsStatePayload(
    AppSettings Settings,
    StartupRegistrationStatus StartupStatus,
    bool RecoveredFromCorruption,
    string? WarningMessage = null);

/// <summary>
/// Partial/full update request received from the Settings UI.
/// </summary>
public sealed record AppSettingsUpdateRequest(
    [property: JsonPropertyName("language")] string? Language = null,
    [property: JsonPropertyName("unitSystem")] string? UnitSystem = null,
    [property: JsonPropertyName("monitoringIntervalSeconds")] int? MonitoringIntervalSeconds = null,
    [property: JsonPropertyName("startWithWindows")] bool? StartWithWindows = null,
    [property: JsonPropertyName("startMinimized")] bool? StartMinimized = null,
    [property: JsonPropertyName("minimizeToTrayOnClose")] bool? MinimizeToTrayOnClose = null,
    [property: JsonPropertyName("notifications")] NotificationSettings? Notifications = null);

/// <summary>
/// Strict schema validator and normalizer for VERGIL local settings.
/// </summary>
public static class AppSettingsValidator
{
    public const int MinCpuGpuTempC = 55;
    public const int MaxCpuGpuTempC = 105;
    public const int MinSsdTempC = 45;
    public const int MaxSsdTempC = 85;
    public const int MinLowDiskPercent = 3;
    public const int MaxLowDiskPercent = 40;
    public const int MinLowBatteryPercent = 5;
    public const int MaxLowBatteryPercent = 50;
    public const int MinCooldownSeconds = 60;
    public const int MaxCooldownSeconds = 3600;

    public static bool IsAllowedMonitoringInterval(int seconds) =>
        seconds is 2 or 5 or 10;

    public static AppSettings Sanitize(AppSettings? raw)
    {
        if (raw is null)
        {
            return AppSettings.Default;
        }

        string language = SupportedLanguages.Normalize(raw.Language);
        string unitSystem = SupportedUnitSystems.Normalize(raw.UnitSystem);
        int interval = IsAllowedMonitoringInterval(raw.MonitoringIntervalSeconds)
            ? raw.MonitoringIntervalSeconds
            : AppSettings.Default.MonitoringIntervalSeconds;

        NotificationSettings notif = SanitizeNotifications(raw.Notifications);

        return new AppSettings(
            SchemaVersion: AppSettings.CurrentSchemaVersion,
            Language: language,
            UnitSystem: unitSystem,
            MonitoringIntervalSeconds: interval,
            StartWithWindows: raw.StartWithWindows,
            StartMinimized: raw.StartMinimized,
            MinimizeToTrayOnClose: raw.MinimizeToTrayOnClose,
            Notifications: notif);
    }

    public static NotificationSettings SanitizeNotifications(NotificationSettings? raw)
    {
        if (raw is null)
        {
            return NotificationSettings.Default;
        }

        return new NotificationSettings(
            Enabled: raw.Enabled,
            CpuTempEnabled: raw.CpuTempEnabled,
            CpuTempThresholdC: Math.Clamp(raw.CpuTempThresholdC, MinCpuGpuTempC, MaxCpuGpuTempC),
            GpuTempEnabled: raw.GpuTempEnabled,
            GpuTempThresholdC: Math.Clamp(raw.GpuTempThresholdC, MinCpuGpuTempC, MaxCpuGpuTempC),
            SsdTempEnabled: raw.SsdTempEnabled,
            SsdTempThresholdC: Math.Clamp(raw.SsdTempThresholdC, MinSsdTempC, MaxSsdTempC),
            SmartWarningsEnabled: raw.SmartWarningsEnabled,
            LowDiskSpaceEnabled: raw.LowDiskSpaceEnabled,
            LowDiskSpaceThresholdPercent: Math.Clamp(raw.LowDiskSpaceThresholdPercent, MinLowDiskPercent, MaxLowDiskPercent),
            LowBatteryEnabled: raw.LowBatteryEnabled,
            LowBatteryThresholdPercent: Math.Clamp(raw.LowBatteryThresholdPercent, MinLowBatteryPercent, MaxLowBatteryPercent),
            MonitoringErrorsEnabled: raw.MonitoringErrorsEnabled,
            OperationCompletionsEnabled: raw.OperationCompletionsEnabled,
            CooldownSeconds: Math.Clamp(raw.CooldownSeconds, MinCooldownSeconds, MaxCooldownSeconds));
    }

    public static AppSettings Merge(AppSettings current, AppSettingsUpdateRequest update)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(update);

        var merged = current with
        {
            Language = update.Language ?? current.Language,
            UnitSystem = update.UnitSystem ?? current.UnitSystem,
            MonitoringIntervalSeconds = update.MonitoringIntervalSeconds ?? current.MonitoringIntervalSeconds,
            StartWithWindows = update.StartWithWindows ?? current.StartWithWindows,
            StartMinimized = update.StartMinimized ?? current.StartMinimized,
            MinimizeToTrayOnClose = update.MinimizeToTrayOnClose ?? current.MinimizeToTrayOnClose,
            Notifications = update.Notifications ?? current.EffectiveNotifications
        };

        return Sanitize(merged);
    }
}

public interface IAppSettingsStore
{
    string SettingsPath { get; }
    bool RecoveredFromCorruption { get; }
    string? RecoveryWarning { get; }

    AppSettings GetCurrent();
    AppSettings Save(AppSettings settings);
}

public interface IWindowsStartupRegistrar
{
    StartupRegistrationStatus GetStatus();
    StartupRegistrationUpdateResult Apply(bool enable, bool startMinimized);

    /// <summary>
    /// Safely rolls back a startup registry modification if and only if the live registry value
    /// still matches expectedCurrentValue (never overwriting independent external changes).
    /// </summary>
    StartupRegistrationCompensationResult Compensate(string? expectedCurrentValue, string? valueToRestore) =>
        new(false, false, GetStatus(), "Compensation is not supported by this startup registrar.");

    /// <summary>
    /// Overload preserving the original registry value kind (e.g., REG_SZ vs REG_EXPAND_SZ) during compensation (R-011B-05).
    /// </summary>
    StartupRegistrationCompensationResult Compensate(
        string? expectedCurrentValue,
        string? valueToRestore,
        StartupRegistryValueKind valueToRestoreKind) =>
        Compensate(expectedCurrentValue, valueToRestore);

    /// <summary>
    /// Overload verifying BOTH expected applied string value AND expected applied registry value kind
    /// before performing compensation (R-011B-05-R2).
    /// </summary>
    StartupRegistrationCompensationResult Compensate(
        string? expectedCurrentValue,
        StartupRegistryValueKind expectedCurrentValueKind,
        string? valueToRestore,
        StartupRegistryValueKind valueToRestoreKind) =>
        Compensate(expectedCurrentValue, valueToRestore, valueToRestoreKind);
}
