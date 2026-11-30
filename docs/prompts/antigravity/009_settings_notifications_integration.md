# VERGIL — Task 009: Settings, Notifications & System Integration

## Objective

Complete application settings, English/Italian localization, notifications and Windows desktop integration.

Reuse existing architecture and UI. Implement directly. Read only relevant project files.

## 1. Persistent settings

Implement versioned, validated local application preferences under LocalApplicationData\VERGIL.

Use atomic writes, safe defaults, schema migration and graceful recovery from corrupted settings.

Implement:

- English (default) and Italian language selection.
- Decimal units (KB, MB, GB, TB) and binary units (KiB, MiB, GiB, TiB).
- Configurable monitoring intervals: 2, 5 and 10 seconds, default 2.
- Start with Windows.
- Start minimized.
- Minimize to system tray on close.
- Notification preferences and thresholds.

Apply settings immediately where practical.

Keep persisted telemetry units and existing database records consistent. Convert values correctly for display rather than merely replacing unit labels.

Advanced Monitoring must never be enabled automatically after startup or restart. Require explicit user authorization through the existing UAC workflow.

## 2. Localization

Implement centralized English and Italian translation resources across the entire application:

- Navigation and Dashboard.
- Hardware.
- Diagnostics.
- Maintenance.
- Security & Updates.
- Activity Log.
- Settings.
- Confirmation dialogs.
- Notifications.
- Error and status messages.

Translate dynamically generated event descriptions through stable identifiers and parameters where practical. Preserve original Windows command output and technical identifiers.

Use locale-aware dates, times and number formatting.

Avoid duplicated page implementations or scattered hardcoded translations.

## 3. Windows startup and system tray

Implement optional standard-user Windows startup registration using a supported per-user mechanism.

Only register startup for a stable, installed application path. Never register temporary build paths.

Implement a native system tray icon using the VERGIL visual identity.

Provide:

- Open VERGIL.
- Current monitoring mode.
- Show notifications.
- Exit VERGIL.

Support minimize-to-tray and start-minimized preferences.

Prevent duplicate application instances.

Keep all startup and background features disabled by default.

Explicit Exit must perform graceful shutdown, database flushing and privileged helper cleanup.

Preserve detached Windows servicing and installer lifecycle protections.

No permanent services, scheduled privilege escalation or automatic UAC prompts.

## 4. Notifications

Implement local notifications for:

- Supported CPU and GPU temperature thresholds.
- SSD temperature and supported SMART warnings.
- Low disk space.
- Low battery while disconnected from AC.
- Monitoring provider errors and recovery.
- Diagnostic, maintenance and update operation completion.

Provide configurable thresholds, enable/disable controls, cooldowns and hysteresis to prevent repeated notifications.

Never generate temperature or SMART alerts from unavailable, stale or invalid measurements.

Use conservative configurable defaults, clearly described as notification thresholds rather than universal hardware safety limits.

Implement the existing notification bell and a local notification center with read/unread states and dismissal.

Integrate relevant events with Activity Log without duplicate event spam.

Notifications must never automatically initiate maintenance, repairs, scans, updates, shutdown or hardware control.

## 5. Settings UI

Complete the existing General, Monitoring, Notifications, Data & Storage and About tabs.

Preserve the working SQLite data management functions.

About must show application version, technology stack, local-first architecture, third-party notices and the fact that VERGIL was developed through AI-assisted vibe coding.

Remove obsolete PawnIO installation recommendations. Clearly describe unavailable sensors without suggesting unsupported kernel access.

## 6. Verification

Add focused tests for:

- Settings persistence and corruption recovery.
- Unit conversions and localization completeness.
- Monitoring interval changes.
- Notification thresholds, hysteresis and deduplication.
- Startup registration validation.
- Graceful tray exit and privileged helper shutdown.
- Standard-mode startup enforcement.

Build the complete solution and run all regression tests.

Perform standard-user runtime verification of settings persistence, language switching, notification center and system tray behavior.

Use mocked startup registration and notification conditions during automated tests. Do not enable actual startup registration automatically.

Update only directly affected documentation.

## Constraints

- No changes to the established privilege architecture.
- No new administrative operations.
- No automatic elevation, repair, scans or updates.
- No additional drivers or PawnIO.
- No cloud storage, accounts or external telemetry.
- No antivirus configuration changes.
- No broad repository review.
- No parallel subagents.
- No unrelated refactoring.
- No commits or pushes.

Deliver functional settings, localization, notifications and desktop integration with concise build, test and runtime verification results.