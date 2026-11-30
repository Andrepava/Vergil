using System.IO;
using System.Text;
using System.Text.Json;
using Vergil.Core.Persistence;
using Vergil.Core.Settings;

namespace Vergil.Infrastructure.Settings;

/// <summary>
/// Persists versioned, validated VERGIL settings under %LOCALAPPDATA%\VERGIL\settings.json
/// with atomic write-and-replace, schema migration, and graceful recovery from corrupted files.
/// </summary>
public sealed class JsonAppSettingsStore : IAppSettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions DeserializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 8
    };

    private readonly object _sync = new();
    private readonly string _settingsPath;
    private readonly IActivityEventSink? _activitySink;
    private AppSettings _current;
    private bool _recoveredFromCorruption;
    private string? _recoveryWarning;

    public JsonAppSettingsStore(string? settingsPath = null, IActivityEventSink? activitySink = null)
    {
        _settingsPath = string.IsNullOrWhiteSpace(settingsPath)
            ? GetDefaultSettingsPath()
            : Path.GetFullPath(settingsPath);
        _activitySink = activitySink;
        _current = LoadOrRecoverLocked();
    }

    public static string GetDefaultSettingsPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VERGIL",
            "settings.json");

    public string SettingsPath => _settingsPath;

    public bool RecoveredFromCorruption
    {
        get
        {
            lock (_sync) { return _recoveredFromCorruption; }
        }
    }

    public string? RecoveryWarning
    {
        get
        {
            lock (_sync) { return _recoveryWarning; }
        }
    }

    public AppSettings GetCurrent()
    {
        lock (_sync)
        {
            return _current;
        }
    }

    public AppSettings Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_sync)
        {
            AppSettings sanitized = AppSettingsValidator.Sanitize(settings);
            WriteAtomic(_settingsPath, sanitized);
            _current = sanitized;
            _recoveredFromCorruption = false;
            _recoveryWarning = null;
            return _current;
        }
    }

    private AppSettings LoadOrRecoverLocked()
    {
        if (!File.Exists(_settingsPath))
        {
            return AppSettings.Default;
        }

        try
        {
            string rawJson = File.ReadAllText(_settingsPath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(rawJson))
            {
                throw new JsonException("Settings file is empty.");
            }

            using var doc = JsonDocument.Parse(rawJson, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                MaxDepth = 8
            });

            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("Settings root must be a JSON object.");
            }

            AppSettings? parsed = JsonSerializer.Deserialize<AppSettings>(rawJson, DeserializerOptions);
            if (parsed is null)
            {
                throw new JsonException("Settings deserialized to null.");
            }

            bool needsMigration = parsed.SchemaVersion != AppSettings.CurrentSchemaVersion;
            AppSettings migrated = MigrateAndSanitize(parsed);

            if (needsMigration)
            {
                try
                {
                    WriteAtomic(_settingsPath, migrated);
                }
                catch
                {
                    // Non-fatal if settings directory is temporarily read-only.
                }
            }

            return migrated;
        }
        catch (Exception ex)
        {
            string? backupPath = TryBackupCorruptedFile(_settingsPath);
            _recoveredFromCorruption = true;
            _recoveryWarning = backupPath is not null
                ? $"Corrupted settings file was backed up to '{Path.GetFileName(backupPath)}' and reset to safe defaults."
                : "Corrupted settings file was reset to safe defaults.";

            try
            {
                WriteAtomic(_settingsPath, AppSettings.Default);
            }
            catch
            {
                // Keep safe defaults in memory even if disk write fails.
            }

            try
            {
                _activitySink?.RecordEvent(new ActivityEventCreateRequest(
                    ActivityCategory.System,
                    ActivitySeverity.Warning,
                    "settings:recovered",
                    "Settings recovered from corruption",
                    _recoveryWarning,
                    ActivityResult.Warning,
                    ex.Message));
            }
            catch
            {
                // Ignore activity logging faults during recovery.
            }

            return AppSettings.Default;
        }
    }

    private static AppSettings MigrateAndSanitize(AppSettings parsed)
    {
        // Schema v0 (unversioned) -> v1 simply applies strict validation and safe defaults.
        // Future versions can perform targeted field transforms before sanitizing.
        return AppSettingsValidator.Sanitize(parsed);
    }

    private static void WriteAtomic(string destinationPath, AppSettings settings)
    {
        string? directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = Path.Combine(
            directory ?? AppContext.BaseDirectory,
            $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");

        string json = JsonSerializer.Serialize(settings, SerializerOptions);
        byte[] bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }

            throw;
        }
    }

    private static string? TryBackupCorruptedFile(string sourcePath)
    {
        try
        {
            if (!File.Exists(sourcePath))
            {
                return null;
            }

            string dir = Path.GetDirectoryName(sourcePath) ?? AppContext.BaseDirectory;
            string backupName = $"settings.corrupt-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.json";
            string backupPath = Path.Combine(dir, backupName);
            File.Copy(sourcePath, backupPath, overwrite: true);
            return backupPath;
        }
        catch
        {
            return null;
        }
    }
}
