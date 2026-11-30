using Vergil.Core.Settings;
using Vergil.Core.Telemetry;

namespace Vergil.Core.Notifications;

public enum NotificationCategory
{
    Thermal,
    Storage,
    Battery,
    Monitoring,
    Operation
}

public enum NotificationSeverity
{
    Info,
    Warning,
    Critical
}

/// <summary>
/// A local notification item with stable message/title keys and structured parameters
/// so the UI can render localized English or Italian text while preserving technical identifiers.
/// </summary>
public sealed record AppNotification(
    long Id,
    string NotificationKey,
    string TitleKey,
    string MessageKey,
    IReadOnlyDictionary<string, string> Parameters,
    NotificationCategory Category,
    NotificationSeverity Severity,
    string Title,
    string Message,
    DateTimeOffset CreatedAtUtc,
    bool IsRead,
    bool IsDismissed);

/// <summary>
/// Snapshot of active notifications for the top-bar Notification Bell and Notification Center.
/// </summary>
public sealed record NotificationCenterSnapshot(
    int UnreadCount,
    IReadOnlyList<AppNotification> Items);

/// <summary>
/// Local notification evaluator and manager.
/// Notifications are strictly informational and never automatically trigger repairs, scans, updates, or shutdown.
/// </summary>
public interface INotificationService
{
    event EventHandler<NotificationCenterSnapshot>? NotificationsChanged;

    NotificationCenterSnapshot GetSnapshot();

    void ApplySettings(NotificationSettings settings);

    void EvaluateTelemetry(TelemetrySnapshotEnvelope snapshot);

    void NotifyOperationCompleted(
        string notificationKey,
        string titleKey,
        string messageKey,
        IReadOnlyDictionary<string, string> parameters,
        string fallbackTitle,
        string fallbackMessage,
        NotificationSeverity severity = NotificationSeverity.Info,
        bool recordActivity = false);

    NotificationCenterSnapshot MarkRead(long? notificationId = null);

    NotificationCenterSnapshot Dismiss(long notificationId);

    NotificationCenterSnapshot ClearAll();
}
