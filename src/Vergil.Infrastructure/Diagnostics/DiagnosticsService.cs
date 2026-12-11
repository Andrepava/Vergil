using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Vergil.Core.Contracts;
using Vergil.Core.Diagnostics;
using Vergil.Core.Notifications;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Settings;
using Vergil.Core.Telemetry;
using Vergil.Infrastructure.Maintenance;

namespace Vergil.Infrastructure.Diagnostics;

/// <summary>
/// Orchestrates strictly read-only Windows diagnostics across System, Storage, Windows Integrity,
/// and Battery & Power domains. Standard-user checks execute locally; administrative integrity
/// and storage checks delegate through the authenticated Vergil.Elevated helper.
/// </summary>
public sealed class DiagnosticsService : IDiagnosticsService
{
    private const int MaxStoredRecentResults = 50;
    private const int MaxRawOutputExcerptChars = 12_000;
    private const int MaxEventLogRecordsPerLog = 150;
    private const int MaxRetainedBatteryReports = 10;

    private readonly IHardwareMonitoringService _monitoringService;
    private readonly IElevatedDiagnosticsClient _elevatedClient;
    private readonly IPersistenceStore? _persistenceStore;
    private readonly IActivityEventSink? _activitySink;
    private readonly INotificationService? _notificationService;
    private readonly IServicingOperationCoordinator _servicingCoordinator;
    private readonly Func<int> _storageTempAdvisoryThresholdProvider;
    private readonly string _reportsDirectory;

    private readonly object _stateLock = new();
    private readonly Dictionary<string, DiagnosticCheckResult> _latestByCheckId = new(StringComparer.Ordinal);
    private readonly List<DiagnosticCheckResult> _recentResults = new();

    private CancellationTokenSource? _activeRunCts;
    private Task? _activeRunTask;
    private string? _activeElevatedJobId;
    private DiagnosticRunProgress _progress = IdleProgress();
    private string? _latestBatteryReportPath;
    private bool _disposed;

    public DiagnosticsService(
        IHardwareMonitoringService monitoringService,
        IElevatedDiagnosticsClient elevatedClient,
        IPersistenceStore? persistenceStore = null,
        IActivityEventSink? activitySink = null,
        string? reportsDirectory = null,
        INotificationService? notificationService = null,
        IServicingOperationCoordinator? servicingCoordinator = null,
        Func<int>? storageTempAdvisoryThresholdProvider = null)
    {
        _monitoringService = monitoringService ?? throw new ArgumentNullException(nameof(monitoringService));
        _elevatedClient = elevatedClient ?? throw new ArgumentNullException(nameof(elevatedClient));
        _persistenceStore = persistenceStore;
        _activitySink = activitySink;
        _notificationService = notificationService;
        _servicingCoordinator = servicingCoordinator ?? new ServicingOperationCoordinator(persistenceStore);
        _storageTempAdvisoryThresholdProvider = storageTempAdvisoryThresholdProvider
            ?? (() => NotificationSettings.Default.SsdTempThresholdC);
        _reportsDirectory = string.IsNullOrWhiteSpace(reportsDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VERGIL",
                "reports")
            : reportsDirectory;

        HydrateFromPersistence();
    }

    public DiagnosticsStateSnapshot GetStateSnapshot()
    {
        lock (_stateLock)
        {
            return new DiagnosticsStateSnapshot(
                Catalog: DiagnosticCatalog.Definitions,
                Progress: _progress,
                LatestByCheckId: new Dictionary<string, DiagnosticCheckResult>(_latestByCheckId, StringComparer.Ordinal),
                RecentResults: _recentResults.ToList());
        }
    }

    public DiagnosticRunStartResponse StartChecks(DiagnosticRunStartRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.CheckIds is null || request.CheckIds.Count == 0)
        {
            return new DiagnosticRunStartResponse(false, null, "Select at least one diagnostic check to run.");
        }

        var orderedChecks = new List<DiagnosticCheckDefinition>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string rawId in request.CheckIds)
        {
            if (string.IsNullOrWhiteSpace(rawId) || !DiagnosticCheckIds.AllAllowed.Contains(rawId))
            {
                return new DiagnosticRunStartResponse(false, null, $"Diagnostic check '{rawId}' is not in the VERGIL read-only allowlist.");
            }

            if (seen.Add(rawId))
            {
                DiagnosticCheckDefinition? def = DiagnosticCatalog.Find(rawId);
                if (def is not null)
                {
                    orderedChecks.Add(def);
                }
            }
        }

        if (orderedChecks.Count == 0)
        {
            return new DiagnosticRunStartResponse(false, null, "No valid diagnostic checks were selected.");
        }

        string? normalizedVolume = null;
        bool requiresVolume = orderedChecks.Any(c => c.RequiresVolumeSelection);
        if (requiresVolume)
        {
            if (!DiagnosticCatalog.TryNormalizeVolumeLetter(request.VolumeLetter, out string drive))
            {
                return new DiagnosticRunStartResponse(false, null, "A valid local drive letter (for example C:) must be selected for read-only CHKDSK.");
            }

            if (!IsExistingFixedDrive(drive))
            {
                return new DiagnosticRunStartResponse(false, null, $"Volume '{drive}' is not a mounted local fixed volume.");
            }

            normalizedVolume = drive;
        }
        else if (!string.IsNullOrWhiteSpace(request.VolumeLetter))
        {
            if (!DiagnosticCatalog.TryNormalizeVolumeLetter(request.VolumeLetter, out string drive))
            {
                return new DiagnosticRunStartResponse(false, null, "Invalid volume letter parameter.");
            }
            normalizedVolume = drive;
        }

        bool includesServicingCheck = orderedChecks.Any(c => c.IsServicingOperation);
        IDisposable? servicingLease = null;
        if (includesServicingCheck)
        {
            string firstServicingCheck = orderedChecks.First(c => c.IsServicingOperation).CheckId;
            if (!_servicingCoordinator.TryReserveServicing("diagnostics", firstServicingCheck, out servicingLease, out string? blockReason))
            {
                return new DiagnosticRunStartResponse(
                    false,
                    null,
                    blockReason ?? "Windows servicing diagnostics (SFC/DISM) are blocked while another servicing operation is active or pending reconciliation.");
            }
        }

        try
        {
            lock (_stateLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_progress.IsRunning)
                {
                    servicingLease?.Dispose();
                    return new DiagnosticRunStartResponse(false, _progress.ActiveRunGroupId, "A diagnostic run is already in progress. Wait for it to finish or cancel it first.");
                }

                string runGroupId = Guid.NewGuid().ToString("N")[..12];
                var cts = new CancellationTokenSource();
                _activeRunCts = cts;
                _activeElevatedJobId = null;
                _progress = new DiagnosticRunProgress(
                    IsRunning: true,
                    ActiveRunGroupId: runGroupId,
                    ActiveCheckId: orderedChecks[0].CheckId,
                    ActiveCheckName: orderedChecks[0].DisplayName,
                    ActiveCheckIsServicing: orderedChecks[0].IsServicingOperation,
                    CancellationRequested: false,
                    CompletedCount: 0,
                    TotalCount: orderedChecks.Count,
                    StatusMessage: $"Starting {orderedChecks.Count} diagnostic check(s)...",
                    StartedAtUtc: DateTimeOffset.UtcNow);

                _activeRunTask = Task.Run(() => ExecuteRunAsync(runGroupId, orderedChecks, normalizedVolume, servicingLease, cts.Token));
                return new DiagnosticRunStartResponse(true, runGroupId, $"Started {orderedChecks.Count} diagnostic check(s).");
            }
        }
        catch
        {
            servicingLease?.Dispose();
            throw;
        }
    }

    public DiagnosticCancelResponse CancelActiveRun()
    {
        string? elevatedJobId;
        bool isServicing;
        lock (_stateLock)
        {
            if (!_progress.IsRunning)
            {
                return new DiagnosticCancelResponse(false, false, "No diagnostic run is currently active.");
            }

            _activeRunCts?.Cancel();
            elevatedJobId = _activeElevatedJobId;
            isServicing = _progress.ActiveCheckIsServicing;
            _progress = _progress with
            {
                CancellationRequested = true,
                StatusMessage = isServicing
                    ? "Cancellation requested: waiting for active Windows servicing operation to finish safely; remaining checks skipped."
                    : "Cancellation requested..."
            };
        }

        if (!string.IsNullOrWhiteSpace(elevatedJobId))
        {
            if (_elevatedClient.TryCancelDiagnosticJob(elevatedJobId, out ElevatedDiagnosticCancelPayload? payload, out _)
                && payload is not null)
            {
                return new DiagnosticCancelResponse(true, payload.DeferredForServicing, payload.Message);
            }
        }

        if (isServicing)
        {
            return new DiagnosticCancelResponse(
                true,
                true,
                "Windows servicing operations (SFC/DISM) are never forcibly terminated. The current check will finish safely and remaining checks will be skipped.");
        }

        return new DiagnosticCancelResponse(true, false, "Cancellation requested for the active diagnostic run.");
    }

    public string? GetLatestBatteryReportPath()
    {
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(_latestBatteryReportPath) && File.Exists(_latestBatteryReportPath))
            {
                return _latestBatteryReportPath;
            }

            if (_latestByCheckId.TryGetValue(DiagnosticCheckIds.PowerBatteryReport, out DiagnosticCheckResult? res)
                && !string.IsNullOrWhiteSpace(res.ReportFilePath)
                && File.Exists(res.ReportFilePath))
            {
                _latestBatteryReportPath = res.ReportFilePath;
                return _latestBatteryReportPath;
            }
        }

        return null;
    }

    private async Task ExecuteRunAsync(
        string runGroupId,
        IReadOnlyList<DiagnosticCheckDefinition> checks,
        string? volumeLetter,
        IDisposable? servicingLease,
        CancellationToken ct)
    {
        int completed = 0;
        bool elevationPromptedAndFailed = false;
        string? elevationFailureReason = null;

        try
        {
            for (int i = 0; i < checks.Count; i++)
            {
                DiagnosticCheckDefinition def = checks[i];

                if (ct.IsCancellationRequested)
                {
                    DiagnosticCheckResult cancelledResult = CreateSimpleResult(
                        runGroupId,
                        def,
                        DiagnosticCheckStatus.Cancelled,
                        DateTimeOffset.UtcNow,
                        DateTimeOffset.UtcNow,
                        usedElevation: false,
                        exitCode: null,
                        dataSource: "VERGIL Diagnostics",
                        summary: "Skipped because the diagnostic run was cancelled before this check started.",
                        findings: Array.Empty<DiagnosticFinding>());
                    RecordCheckResult(cancelledResult);
                    completed++;
                    UpdateProgress(def, completed, checks.Count, "Remaining checks skipped after cancellation.");
                    continue;
                }

                UpdateProgress(def, completed, checks.Count, $"Running {def.DisplayName}...");

                DiagnosticCheckResult result;
                if (def.RequiresElevation)
                {
                    if (elevationPromptedAndFailed)
                    {
                        DateTimeOffset now = DateTimeOffset.UtcNow;
                        result = CreateSimpleResult(
                            runGroupId,
                            def,
                            DiagnosticCheckStatus.Unavailable,
                            now,
                            now,
                            usedElevation: false,
                            exitCode: null,
                            dataSource: "Vergil.Elevated",
                            summary: $"Skipped because administrative elevation was unavailable: {elevationFailureReason}",
                            findings:
                            [
                                new DiagnosticFinding(
                                    "Elevation required",
                                    elevationFailureReason ?? "Administrative privileges were not granted.",
                                    "Info",
                                    "Approve the UAC prompt or ensure Vergil.Elevated is deployed in Program Files\\VERGIL\\Elevated to run this check.")
                            ]);
                    }
                    else
                    {
                        result = await RunElevatedCheckAsync(runGroupId, def, volumeLetter, ct).ConfigureAwait(false);
                        if (result.Status == DiagnosticCheckStatus.Unavailable && !result.UsedElevation)
                        {
                            elevationPromptedAndFailed = true;
                            elevationFailureReason = result.Summary;
                        }
                    }
                }
                else
                {
                    result = RunStandardUserCheck(runGroupId, def, ct);
                }

                RecordCheckResult(result);
                completed++;
                UpdateProgress(def, completed, checks.Count, $"Completed {def.DisplayName} ({result.Status}).");
            }
        }
        catch (Exception ex)
        {
            RecordActivity(
                ActivityCategory.Diagnostics,
                ActivitySeverity.Critical,
                "diagnostics:failed",
                "Diagnostic run encountered an unexpected error",
                ex.Message,
                ActivityResult.Failed);
        }
        finally
        {
            servicingLease?.Dispose();
            lock (_stateLock)
            {
                _activeElevatedJobId = null;
                _activeRunCts?.Dispose();
                _activeRunCts = null;
                _progress = new DiagnosticRunProgress(
                    IsRunning: false,
                    ActiveRunGroupId: runGroupId,
                    ActiveCheckId: null,
                    ActiveCheckName: null,
                    ActiveCheckIsServicing: false,
                    CancellationRequested: false,
                    CompletedCount: completed,
                    TotalCount: checks.Count,
                    StatusMessage: ct.IsCancellationRequested
                        ? $"Diagnostic run cancelled after {completed}/{checks.Count} check(s)."
                        : $"Completed {completed}/{checks.Count} diagnostic check(s).",
                    StartedAtUtc: _progress.StartedAtUtc);
            }

            if (completed > 0)
            {
                _notificationService?.NotifyOperationCompleted(
                    notificationKey: $"diagnostics:run:{runGroupId}",
                    titleKey: "notif.op.diagnostics.title",
                    messageKey: ct.IsCancellationRequested ? "notif.op.diagnostics.cancelled" : "notif.op.diagnostics.completed",
                    parameters: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["completed"] = completed.ToString(CultureInfo.InvariantCulture),
                        ["total"] = checks.Count.ToString(CultureInfo.InvariantCulture)
                    },
                    fallbackTitle: "Windows Diagnostics completed",
                    fallbackMessage: ct.IsCancellationRequested
                        ? $"Diagnostic run cancelled after {completed}/{checks.Count} check(s)."
                        : $"Completed {completed}/{checks.Count} diagnostic check(s).",
                    severity: ct.IsCancellationRequested ? NotificationSeverity.Warning : NotificationSeverity.Info,
                    recordActivity: false);
            }
        }
    }

    private DiagnosticCheckResult RunStandardUserCheck(string runGroupId, DiagnosticCheckDefinition def, CancellationToken ct)
    {
        DateTimeOffset started = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();

        try
        {
            ct.ThrowIfCancellationRequested();

            return def.CheckId switch
            {
                DiagnosticCheckIds.SystemInfo => RunSystemInfoCheck(runGroupId, def, started, sw),
                DiagnosticCheckIds.SystemPendingRestart => RunPendingRestartCheck(runGroupId, def, started, sw),
                DiagnosticCheckIds.SystemStartupApps => RunStartupAppsCheck(runGroupId, def, started, sw),
                DiagnosticCheckIds.SystemEventErrors => RunSystemEventErrorsCheck(runGroupId, def, started, sw, ct),
                DiagnosticCheckIds.StorageHealthSmart => RunStorageHealthSmartCheck(runGroupId, def, started, sw),
                DiagnosticCheckIds.StorageCapacityAndFs => RunStorageCapacityAndFsCheck(runGroupId, def, started, sw, ct),
                DiagnosticCheckIds.PowerBatteryHealth => RunBatteryHealthCheck(runGroupId, def, started, sw),
                DiagnosticCheckIds.PowerBatteryReport => RunBatteryReportCheck(runGroupId, def, started, sw, ct),
                DiagnosticCheckIds.PowerDiagnosticEvents => RunPowerEventsCheck(runGroupId, def, started, sw, ct),
                _ => CreateSimpleResult(
                    runGroupId, def, DiagnosticCheckStatus.Failed, started, DateTimeOffset.UtcNow, false, null,
                    "VERGIL Diagnostics", $"Unhandled standard-user check '{def.CheckId}'.", Array.Empty<DiagnosticFinding>())
            };
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return CreateSimpleResult(
                runGroupId, def, DiagnosticCheckStatus.Cancelled, started, DateTimeOffset.UtcNow, false, null,
                "VERGIL Diagnostics", $"{def.DisplayName} was cancelled.", Array.Empty<DiagnosticFinding>(), durationMsOverride: sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return CreateSimpleResult(
                runGroupId, def, DiagnosticCheckStatus.Failed, started, DateTimeOffset.UtcNow, false, null,
                "VERGIL Diagnostics", $"Check failed: {ex.Message}",
                [new DiagnosticFinding("Execution error", ex.Message, "Error")],
                durationMsOverride: sw.ElapsedMilliseconds);
        }
    }

    // -------------------------------------------------------------------------
    // 1. System Diagnostics (Standard User)
    // -------------------------------------------------------------------------

    private DiagnosticCheckResult RunSystemInfoCheck(
        string runGroupId, DiagnosticCheckDefinition def, DateTimeOffset started, Stopwatch sw)
    {
        var findings = new List<DiagnosticFinding>();
        string caption = Environment.OSVersion.VersionString;
        string displayVersion = string.Empty;
        string editionId = string.Empty;
        string buildNumber = Environment.OSVersion.Version.Build.ToString(CultureInfo.InvariantCulture);
        string ubr = string.Empty;
        string architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString();
        DateTimeOffset? installDateUtc = null;
        DateTimeOffset? lastBootUtc = null;

        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", writable: false);
            if (key is not null)
            {
                displayVersion = key.GetValue("DisplayVersion")?.ToString()
                    ?? key.GetValue("ReleaseId")?.ToString()
                    ?? string.Empty;
                editionId = key.GetValue("EditionID")?.ToString() ?? string.Empty;
                buildNumber = key.GetValue("CurrentBuildNumber")?.ToString() ?? buildNumber;
                ubr = key.GetValue("UBR")?.ToString() ?? string.Empty;
                string? regProduct = key.GetValue("ProductName")?.ToString();
                if (!string.IsNullOrWhiteSpace(regProduct))
                {
                    caption = regProduct;
                }

                if (key.GetValue("InstallDate") is int unixSec && unixSec > 0)
                {
                    installDateUtc = DateTimeOffset.FromUnixTimeSeconds(unixSec);
                }
                else if (key.GetValue("InstallDate") is long unixSecLong && unixSecLong > 0)
                {
                    installDateUtc = DateTimeOffset.FromUnixTimeSeconds(unixSecLong);
                }
            }
        }
        catch
        {
            // Fallback to WMI/Environment below.
        }

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Caption, Version, OSArchitecture, InstallDate, LastBootUpTime FROM Win32_OperatingSystem");
            foreach (ManagementObject obj in searcher.Get())
            {
                using (obj)
                {
                    string? wmiCaption = obj["Caption"]?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(wmiCaption))
                    {
                        caption = wmiCaption;
                    }

                    string? wmiArch = obj["OSArchitecture"]?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(wmiArch))
                    {
                        architecture = wmiArch;
                    }

                    if (installDateUtc is null && obj["InstallDate"] is string dmtfInstall)
                    {
                        try { installDateUtc = ManagementDateTimeConverter.ToDateTime(dmtfInstall).ToUniversalTime(); } catch { }
                    }

                    if (obj["LastBootUpTime"] is string dmtfBoot)
                    {
                        try { lastBootUtc = ManagementDateTimeConverter.ToDateTime(dmtfBoot).ToUniversalTime(); } catch { }
                    }
                    break;
                }
            }
        }
        catch
        {
            // Registry + Environment still provide accurate version & uptime.
        }

        TimeSpan uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        string fullBuild = string.IsNullOrWhiteSpace(ubr) ? buildNumber : $"{buildNumber}.{ubr}";
        string versionSummary = string.IsNullOrWhiteSpace(displayVersion)
            ? $"{caption} (Build {fullBuild})"
            : $"{caption} {displayVersion} (Build {fullBuild})";

        findings.Add(new DiagnosticFinding("Operating System", versionSummary, "Info"));
        findings.Add(new DiagnosticFinding("Edition & Architecture", $"{(string.IsNullOrWhiteSpace(editionId) ? "Standard" : editionId)} / {architecture}", "Info"));
        findings.Add(new DiagnosticFinding(
            "Windows Installation Date",
            installDateUtc.HasValue
                ? installDateUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : "Unavailable",
            "Info"));
        findings.Add(new DiagnosticFinding(
            "System Uptime",
            $"{(int)uptime.TotalDays}d {uptime.Hours}h {uptime.Minutes}m"
            + (lastBootUtc.HasValue ? $" (Last boot: {lastBootUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm})" : string.Empty),
            "Info"));

        sw.Stop();
        return CreateSimpleResult(
            runGroupId, def, DiagnosticCheckStatus.Passed, started, DateTimeOffset.UtcNow,
            usedElevation: false, exitCode: 0, dataSource: "Registry CurrentVersion + WMI Win32_OperatingSystem",
            summary: $"{versionSummary} — uptime {(int)uptime.TotalDays}d {uptime.Hours}h {uptime.Minutes}m.",
            findings: findings, durationMsOverride: sw.ElapsedMilliseconds);
    }

    internal enum RegistryIndicatorState
    {
        ObservedAbsent,
        ObservedPresent,
        ObservationFailed
    }

    internal sealed record RegistryIndicatorObservation(
        string Name,
        RegistryIndicatorState State,
        string? Detail = null,
        string? Error = null);

    internal sealed record PendingRestartObservation(
        RegistryIndicatorObservation CbsRebootPending,
        RegistryIndicatorObservation CbsRebootInProgress,
        RegistryIndicatorObservation WindowsUpdateRebootRequired,
        RegistryIndicatorObservation ComputerRename,
        RegistryIndicatorObservation PendingFileRenameOperations,
        int PendingFileRenameCount = 0);

    private DiagnosticCheckResult RunPendingRestartCheck(
        string runGroupId, DiagnosticCheckDefinition def, DateTimeOffset started, Stopwatch sw)
    {
        PendingRestartObservation observation = ObservePendingRestartIndicators();
        var (status, summary, findings) = EvaluatePendingRestartObservation(observation);

        sw.Stop();
        return CreateSimpleResult(
            runGroupId, def, status, started, DateTimeOffset.UtcNow,
            usedElevation: false, exitCode: 0, dataSource: "Windows Registry (Read-Only)",
            summary: summary, findings: findings, durationMsOverride: sw.ElapsedMilliseconds);
    }

    private static PendingRestartObservation ObservePendingRestartIndicators()
    {
        static RegistryIndicatorObservation ProbeSubKey(string indicatorName, string path)
        {
            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(path, writable: false);
                return key is not null
                    ? new RegistryIndicatorObservation(indicatorName, RegistryIndicatorState.ObservedPresent, $"HKLM\\{path} is present.")
                    : new RegistryIndicatorObservation(indicatorName, RegistryIndicatorState.ObservedAbsent);
            }
            catch (Exception ex)
            {
                return new RegistryIndicatorObservation(indicatorName, RegistryIndicatorState.ObservationFailed, Error: ex.Message);
            }
        }

        RegistryIndicatorObservation cbsPending = ProbeSubKey(
            "Windows Servicing (CBS) RebootPending",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");

        RegistryIndicatorObservation cbsInProgress = ProbeSubKey(
            "Windows Servicing (CBS) RebootInProgress",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootInProgress");

        RegistryIndicatorObservation wuRequired = ProbeSubKey(
            "Windows Update RebootRequired",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");

        RegistryIndicatorObservation renameObs;
        try
        {
            using RegistryKey? activeKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\ComputerName\ActiveComputerName", writable: false);
            using RegistryKey? pendingKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\ComputerName\ComputerName", writable: false);
            string? activeName = activeKey?.GetValue("ComputerName") as string;
            string? pendingName = pendingKey?.GetValue("ComputerName") as string;
            if (activeKey is null || pendingKey is null || string.IsNullOrWhiteSpace(activeName) || string.IsNullOrWhiteSpace(pendingName))
            {
                renameObs = new RegistryIndicatorObservation(
                    "ComputerName rename comparison",
                    RegistryIndicatorState.ObservationFailed,
                    Error: "ActiveComputerName or ComputerName registry value could not be read.");
            }
            else if (!activeName.Equals(pendingName, StringComparison.OrdinalIgnoreCase))
            {
                renameObs = new RegistryIndicatorObservation(
                    "ComputerName rename comparison",
                    RegistryIndicatorState.ObservedPresent,
                    $"Active name '{activeName}' differs from configured name '{pendingName}'.");
            }
            else
            {
                renameObs = new RegistryIndicatorObservation("ComputerName rename comparison", RegistryIndicatorState.ObservedAbsent);
            }
        }
        catch (Exception ex)
        {
            renameObs = new RegistryIndicatorObservation(
                "ComputerName rename comparison",
                RegistryIndicatorState.ObservationFailed,
                Error: ex.Message);
        }

        RegistryIndicatorObservation pfroObs;
        int pendingRenameCount = 0;
        try
        {
            using RegistryKey? smKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager", writable: false);
            if (smKey is null)
            {
                pfroObs = new RegistryIndicatorObservation(
                    "Session Manager PendingFileRenameOperations",
                    RegistryIndicatorState.ObservationFailed,
                    Error: "HKLM\\SYSTEM\\CurrentControlSet\\Control\\Session Manager key could not be opened.");
            }
            else
            {
                (pfroObs, pendingRenameCount) = ReadPendingFileRenames(smKey.Handle);
            }
        }
        catch (Exception ex)
        {
            pfroObs = new RegistryIndicatorObservation(
                "Session Manager PendingFileRenameOperations",
                RegistryIndicatorState.ObservationFailed,
                Error: ex.Message);
        }

        return new PendingRestartObservation(cbsPending, cbsInProgress, wuRequired, renameObs, pfroObs, pendingRenameCount);
    }

    // RegQueryValueEx returns the original type, byte count and status. RegistryKey.GetValue
    // normalizes ill-terminated string data, losing the distinction between malformed and empty.
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, IntPtr reserved,
        out RegistryValueKind type, [Out] byte[]? data, ref uint size);

    private static (RegistryIndicatorObservation, int) ReadPendingFileRenames(SafeRegistryHandle key)
    {
        const string name = "PendingFileRenameOperations";
        uint size = 0;
        int status = RegQueryValueExW(key, name, IntPtr.Zero, out var type, null, ref size);
        if (status != 0 || type != RegistryValueKind.MultiString || size == 0)
            return ClassifyPendingFileRenames(status, type, []);

        var data = new byte[size];
        status = RegQueryValueExW(key, name, IntPtr.Zero, out type, data, ref size);
        return ClassifyPendingFileRenames(status, type, status == 0 ? data.AsSpan(0, checked((int)size)) : []);
    }

    internal static (RegistryIndicatorObservation, int) ClassifyPendingFileRenames(
        int status, RegistryValueKind type, ReadOnlySpan<byte> data)
    {
        const string name = "Session Manager PendingFileRenameOperations";
        static (RegistryIndicatorObservation, int) Failed(string error) =>
            (new(name, RegistryIndicatorState.ObservationFailed, Error: error), 0);
        if (status == 2) // ERROR_FILE_NOT_FOUND querying the value in an already opened key
            return (new(name, RegistryIndicatorState.ObservedAbsent, "Registry value absent."), 0);
        if (status != 0)
            return Failed($"Registry value query failed (Windows error {status}).");
        if (type != RegistryValueKind.MultiString)
            return Failed("Unexpected registry value type. Expected REG_MULTI_SZ.");

        const string malformed = "Malformed REG_MULTI_SZ rename/delete data.";
        if (data.IsEmpty || data.Length % 2 != 0) return Failed(malformed);
        string text;
        try { text = new UnicodeEncoding(false, false, true).GetString(data); }
        catch (DecoderFallbackException) { return Failed(malformed); }
        if (text is "\0" or "\0\0")
            return (new(name, RegistryIndicatorState.ObservedAbsent, "Empty REG_MULTI_SZ."), 0);
        if (!text.EndsWith("\0\0", StringComparison.Ordinal)) return Failed(malformed);

        // MoveFileEx encodes source/destination pairs, including an empty destination for deletion.
        // Consume pairs before interpreting a final NUL so an embedded deletion cannot truncate the list.
        int pathCount = 0;
        int offset = 0;
        while (offset < text.Length - 1)
        {
            int sourceEnd = text.IndexOf('\0', offset);
            if (sourceEnd < offset || text.AsSpan(offset, sourceEnd - offset).IsWhiteSpace()) return Failed(malformed);
            int destinationStart = sourceEnd + 1;
            int destinationEnd = text.IndexOf('\0', destinationStart);
            if (destinationEnd < 0) return Failed(malformed);
            if (destinationEnd > destinationStart && text.AsSpan(destinationStart, destinationEnd - destinationStart).IsWhiteSpace())
                return Failed(malformed);
            pathCount += destinationEnd == destinationStart ? 1 : 2;
            offset = destinationEnd + 1;
        }
        return (new(name, RegistryIndicatorState.ObservedPresent, $"{pathCount} queued path entries."), pathCount);
    }

    /// <summary>
    /// V-22: Evaluates pending-restart registry observations tracking observation coverage separately
    /// from detected findings. Failed/inaccessible registry observations never produce Passed;
    /// confirmed abnormal indicators remain FindingsDetected even when other observations failed.
    /// </summary>
    internal static (DiagnosticCheckStatus Status, string Summary, IReadOnlyList<DiagnosticFinding> Findings)
        EvaluatePendingRestartObservation(PendingRestartObservation obs)
    {
        var findings = new List<DiagnosticFinding>();
        int strongIndicators = 0;
        var failedObservations = new List<RegistryIndicatorObservation>();

        void RecordStrong(RegistryIndicatorObservation item, string title, string defaultDetail, string recommendation)
        {
            if (item.State == RegistryIndicatorState.ObservedPresent)
            {
                strongIndicators++;
                findings.Add(new DiagnosticFinding(title, item.Detail ?? defaultDetail, "Warning", recommendation));
            }
            else if (item.State == RegistryIndicatorState.ObservationFailed)
            {
                failedObservations.Add(item);
            }
        }

        RecordStrong(
            obs.CbsRebootPending,
            "Windows Servicing (CBS) restart pending",
            "HKLM\\...\\Component Based Servicing\\RebootPending is present.",
            "Restart Windows at your convenience to finalize pending servicing updates.");

        RecordStrong(
            obs.CbsRebootInProgress,
            "Windows Servicing reboot in progress flag",
            "HKLM\\...\\Component Based Servicing\\RebootInProgress is present.",
            "Restart Windows before running additional Windows servicing operations.");

        RecordStrong(
            obs.WindowsUpdateRebootRequired,
            "Windows Update restart required",
            "HKLM\\...\\WindowsUpdate\\Auto Update\\RebootRequired is present.",
            "Restart Windows to finish installing downloaded Windows updates.");

        RecordStrong(
            obs.ComputerRename,
            "Pending computer rename",
            "Active computer name differs from configured pending computer name.",
            "Restart Windows to apply the pending computer name change.");

        if (obs.PendingFileRenameOperations.State == RegistryIndicatorState.ObservedPresent && obs.PendingFileRenameCount > 0)
        {
            findings.Add(new DiagnosticFinding(
                "PendingFileRenameOperations entries present",
                $"{obs.PendingFileRenameCount} path entry/entries queued for rename/delete on next boot. Routine background updaters frequently populate this key without requiring an immediate restart.",
                "Info"));
        }
        else if (obs.PendingFileRenameOperations.State == RegistryIndicatorState.ObservationFailed)
        {
            failedObservations.Add(obs.PendingFileRenameOperations);
        }

        if (failedObservations.Count > 0)
        {
            string failedDetails = string.Join("; ", failedObservations.Select(f =>
                string.IsNullOrWhiteSpace(f.Error) ? f.Name : $"{f.Name} ({f.Error})"));
            findings.Add(new DiagnosticFinding(
                $"Incomplete registry observation coverage ({failedObservations.Count} indicator(s) unreadable)",
                $"One or more Windows registry restart indicators could not be observed: {failedDetails}. Unreadable keys are not treated as clear.",
                "Warning",
                "Verify registry read permissions or re-run the check when the Windows registry path is accessible."));
        }

        if (findings.Count == 0)
        {
            findings.Add(new DiagnosticFinding(
                "No pending restart indicators detected",
                "All checked Windows Servicing (CBS), Windows Update, computer rename, and PendingFileRenameOperations registry indicators were observed clear.",
                "Info"));
        }

        DiagnosticCheckStatus status = strongIndicators > 0
            ? DiagnosticCheckStatus.FindingsDetected
            : failedObservations.Count > 0
                ? DiagnosticCheckStatus.Inconclusive
                : DiagnosticCheckStatus.Passed;

        string summary = strongIndicators > 0
            ? (failedObservations.Count > 0
                ? $"{strongIndicators} Windows restart indicator(s) detected (partial coverage: {failedObservations.Count} registry indicator(s) could not be read)."
                : $"{strongIndicators} Windows restart indicator(s) detected.")
            : failedObservations.Count > 0
                ? $"Pending restart check is inconclusive: {failedObservations.Count} of 5 registry indicator(s) could not be observed, so a clear restart state cannot be confirmed."
                : obs.PendingFileRenameCount > 0
                    ? $"No Windows Update/CBS restart required ({obs.PendingFileRenameCount} routine PendingFileRenameOperations entries present; all registry indicators observed)."
                    : "No pending system restart detected (all registry indicators observed clear).";

        return (status, summary, findings);
    }

    private DiagnosticCheckResult RunStartupAppsCheck(
        string runGroupId, DiagnosticCheckDefinition def, DateTimeOffset started, Stopwatch sw)
    {
        var items = new List<(string Name, string Location, string State, string Command)>();

        var hkcuApprovedRun = ReadStartupApprovedMap(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run");
        var hkcuApprovedFolder = ReadStartupApprovedMap(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder");
        var hklmApprovedRun64 = ReadStartupApprovedMap(RegistryHive.LocalMachine, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run");
        var hklmApprovedRun32 = ReadStartupApprovedMap(RegistryHive.LocalMachine, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32");
        var hklmApprovedFolder = ReadStartupApprovedMap(RegistryHive.LocalMachine, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder");

        ReadRunKey(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Run", "HKCU\\Run", hkcuApprovedRun, items);
        ReadRunKey(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", "HKCU\\RunOnce", null, items);
        ReadRunKey(RegistryHive.LocalMachine, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Run", "HKLM\\Run (64-bit)", hklmApprovedRun64, items);
        ReadRunKey(RegistryHive.LocalMachine, RegistryView.Registry32, @"Software\Microsoft\Windows\CurrentVersion\Run", "HKLM\\Run (32-bit)", hklmApprovedRun32, items);
        ReadRunKey(RegistryHive.LocalMachine, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", "HKLM\\RunOnce", null, items);

        ReadStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "User Startup Folder", hkcuApprovedFolder, items);
        ReadStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "Common Startup Folder", hklmApprovedFolder, items);

        int enabledCount = items.Count(i => i.State.Equals("Enabled", StringComparison.OrdinalIgnoreCase));
        int disabledCount = items.Count(i => i.State.Equals("Disabled", StringComparison.OrdinalIgnoreCase));

        var findings = new List<DiagnosticFinding>();
        if (items.Count == 0)
        {
            findings.Add(new DiagnosticFinding("No startup applications found", "No entries were found in standard Run keys or Startup folders.", "Info"));
        }
        else
        {
            foreach (var item in items.Take(40))
            {
                string trimmedCmd = item.Command.Length > 180 ? item.Command[..180] + "..." : item.Command;
                findings.Add(new DiagnosticFinding(
                    $"{item.Name} [{item.State}]",
                    $"{item.Location} — {trimmedCmd}",
                    "Info"));
            }

            if (items.Count > 40)
            {
                findings.Add(new DiagnosticFinding(
                    "Additional startup items truncated",
                    $"{items.Count - 40} additional startup entries exist beyond the 40 displayed.",
                    "Info"));
            }
        }

        sw.Stop();
        return CreateSimpleResult(
            runGroupId, def, DiagnosticCheckStatus.Passed, started, DateTimeOffset.UtcNow,
            usedElevation: false, exitCode: 0, dataSource: "Windows Registry Run Keys & Startup Folders (Read-Only)",
            summary: $"Found {items.Count} startup entries ({enabledCount} enabled, {disabledCount} disabled by StartupApproved).",
            findings: findings, durationMsOverride: sw.ElapsedMilliseconds);
    }

    private DiagnosticCheckResult RunSystemEventErrorsCheck(
        string runGroupId, DiagnosticCheckDefinition def, DateTimeOffset started, Stopwatch sw, CancellationToken ct)
    {
        const long SevenDaysMs = 7L * 24 * 60 * 60 * 1000;
        string xpath = $"*[System[(Level=1 or Level=2) and TimeCreated[timediff(@SystemTime) <= {SevenDaysMs}]]]";

        var unexpectedShutdowns = new List<(DateTimeOffset TimeUtc, string Provider, int EventId, string Message)>();
        var hardwareErrors = new List<(DateTimeOffset TimeUtc, string Provider, int EventId, string Message)>();
        var recurringCounts = new Dictionary<string, (string Log, string Provider, int EventId, int Count, DateTimeOffset LatestUtc)>(StringComparer.OrdinalIgnoreCase);

        int totalSystemErrors = 0;
        int totalAppErrors = 0;
        var readWarnings = new List<string>();

        foreach (string logName in new[] { "System", "Application" })
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var query = new EventLogQuery(logName, PathType.LogName, xpath)
                {
                    ReverseDirection = true
                };
                using var reader = new EventLogReader(query);
                int count = 0;
                while (count < MaxEventLogRecordsPerLog)
                {
                    ct.ThrowIfCancellationRequested();
                    using EventRecord? rec = reader.ReadEvent();
                    if (rec is null) break;

                    count++;
                    if (logName == "System") totalSystemErrors++; else totalAppErrors++;

                    string provider = rec.ProviderName ?? "Unknown";
                    int eventId = rec.Id;
                    DateTimeOffset timeUtc = rec.TimeCreated.HasValue
                        ? new DateTimeOffset(rec.TimeCreated.Value.ToUniversalTime(), TimeSpan.Zero)
                        : DateTimeOffset.UtcNow;

                    string? desc = SafeFormatEventDescription(rec);

                    if (logName == "System" && IsUnexpectedShutdownEvent(provider, eventId))
                    {
                        unexpectedShutdowns.Add((timeUtc, provider, eventId, desc ?? $"Event ID {eventId}"));
                    }
                    else if (logName == "System" && IsHardwareOrStorageErrorProvider(provider))
                    {
                        hardwareErrors.Add((timeUtc, provider, eventId, desc ?? $"Event ID {eventId}"));
                    }

                    string key = $"{logName}|{provider}|{eventId}";
                    if (recurringCounts.TryGetValue(key, out var existing))
                    {
                        recurringCounts[key] = (existing.Log, existing.Provider, existing.EventId, existing.Count + 1,
                            timeUtc > existing.LatestUtc ? timeUtc : existing.LatestUtc);
                    }
                    else
                    {
                        recurringCounts[key] = (logName, provider, eventId, 1, timeUtc);
                    }
                }
            }
            catch (EventLogNotFoundException)
            {
                readWarnings.Add($"Event log '{logName}' was not found on this system.");
            }
            catch (UnauthorizedAccessException)
            {
                readWarnings.Add($"Standard user lacked read permission for '{logName}' Event Log.");
            }
            catch (EventLogException ex)
            {
                readWarnings.Add($"Unable to read '{logName}' Event Log: {ex.Message}");
            }
        }

        var findings = new List<DiagnosticFinding>();
        foreach (string warn in readWarnings)
        {
            findings.Add(new DiagnosticFinding("Event Log access note", warn, "Info"));
        }

        if (unexpectedShutdowns.Count > 0)
        {
            var latest = unexpectedShutdowns[0];
            findings.Add(new DiagnosticFinding(
                $"Unexpected shutdown or crash events ({unexpectedShutdowns.Count} in last 7 days)",
                $"Latest: {latest.TimeUtc.ToLocalTime():yyyy-MM-dd HH:mm} — {latest.Provider} (Event {latest.EventId}): {TruncateSingleLine(latest.Message, 220)}",
                "Warning",
                "Review recent power loss, driver updates, or thermal/storage diagnostics if unexpected restarts recur."));
        }

        if (hardwareErrors.Count > 0)
        {
            var latest = hardwareErrors[0];
            findings.Add(new DiagnosticFinding(
                $"Hardware or storage error events ({hardwareErrors.Count} in last 7 days)",
                $"Latest: {latest.TimeUtc.ToLocalTime():yyyy-MM-dd HH:mm} — {latest.Provider} (Event {latest.EventId}): {TruncateSingleLine(latest.Message, 220)}",
                "Warning",
                "Run Physical Drive Health & SMART and check system cooling/drivers if WHEA or storage errors persist."));
        }

        foreach (var group in recurringCounts.Values.OrderByDescending(g => g.Count).Take(8))
        {
            findings.Add(new DiagnosticFinding(
                $"[{group.Log}] {group.Provider} (Event {group.EventId}) — {group.Count}x",
                $"Most recent: {group.LatestUtc.ToLocalTime():yyyy-MM-dd HH:mm}. Routine Windows errors do not automatically indicate a critical system fault.",
                "Info"));
        }

        if (findings.Count == 0)
        {
            findings.Add(new DiagnosticFinding(
                "No Critical or Error events recorded in the last 7 days",
                "Both System and Application Event Logs had zero Critical/Error records in the inspected 7-day window.",
                "Info"));
        }

        sw.Stop();
        bool hasActionableFindings = unexpectedShutdowns.Count > 0 || hardwareErrors.Count > 0;
        DiagnosticCheckStatus status = readWarnings.Count == 2
            ? DiagnosticCheckStatus.Unavailable
            : hasActionableFindings
                ? DiagnosticCheckStatus.FindingsDetected
                : (readWarnings.Count > 0 ? DiagnosticCheckStatus.Inconclusive : DiagnosticCheckStatus.Passed);

        string partialNote = readWarnings.Count == 1 ? " (partial coverage: one Event Log was inaccessible)" : string.Empty;
        string summary = hasActionableFindings
            ? $"Inspected {totalSystemErrors} System and {totalAppErrors} Application Critical/Error events (last 7d){partialNote}: {unexpectedShutdowns.Count} unexpected shutdown(s), {hardwareErrors.Count} hardware/storage error(s)."
            : $"Inspected {totalSystemErrors} System and {totalAppErrors} Application Critical/Error events (last 7d){partialNote}: no unexpected shutdowns or hardware/storage errors detected.";

        return CreateSimpleResult(
            runGroupId, def, status, started, DateTimeOffset.UtcNow,
            usedElevation: false, exitCode: 0, dataSource: "Windows Event Log (System & Application, 7 days)",
            summary: summary, findings: findings, durationMsOverride: sw.ElapsedMilliseconds);
    }

    // -------------------------------------------------------------------------
    // 2. Storage Diagnostics
    // -------------------------------------------------------------------------

    private DiagnosticCheckResult RunStorageHealthSmartCheck(
        string runGroupId, DiagnosticCheckDefinition def, DateTimeOffset started, Stopwatch sw)
    {
        TelemetrySnapshotEnvelope? snap = _monitoringService.GetLatestSnapshot();
        IReadOnlyList<PhysicalDriveTelemetry>? drives = snap?.Storage.PhysicalDrives;

        if (drives is null || drives.Count == 0)
        {
            sw.Stop();
            return CreateSimpleResult(
                runGroupId, def, DiagnosticCheckStatus.Unavailable, started, DateTimeOffset.UtcNow,
                usedElevation: false, exitCode: null, dataSource: "VERGIL Hardware Monitoring",
                summary: "No physical drives are currently available in telemetry.",
                findings: [new DiagnosticFinding("Storage inventory pending", "Wait a few seconds for hardware discovery to finish and re-run.", "Info")],
                durationMsOverride: sw.ElapsedMilliseconds);
        }

        var findings = new List<DiagnosticFinding>();
        int warningCount = 0;
        int tempAdvisoryOnlyCount = 0;
        int smartUnavailableCount = 0;
        int partialCoverageCount = 0;
        bool usedElevatedSmart = false;
        int advisoryTempThresholdC = Math.Clamp(_storageTempAdvisoryThresholdProvider(), 40, 100);

        foreach (PhysicalDriveTelemetry drive in drives)
        {
            bool driveWarning = false;
            bool driveCritical = false;
            bool driveTempAdvisory = false;
            bool nvmeTempCritical = false;
            bool drivePartialCoverage = false;
            bool hasSmartCoverage = drive.SmartAvailability == MetricAvailabilityState.Available;
            if (!hasSmartCoverage)
            {
                smartUnavailableCount++;
            }

            string osHealth = drive.WindowsHealthStatus ?? "Unavailable";
            var details = new List<string>
            {
                $"Media: {drive.MediaType}",
                hasSmartCoverage
                    ? $"Windows OS Health: {osHealth}"
                    : $"Windows OS Health: {osHealth} (OS indicator only — full SMART telemetry unavailable)"
            };

            bool hasTemperature = drive.Temperature.Availability == MetricAvailabilityState.Available
                && drive.Temperature.Value is > 0 and <= 150;
            if (hasTemperature)
            {
                details.Add($"Temp: {drive.Temperature.Value:F0} °C ({drive.Temperature.DataSource})");
                if (drive.Temperature.DataSource.Contains("Elevated", StringComparison.OrdinalIgnoreCase)
                    || drive.Temperature.DataSource.Contains("IOCTL", StringComparison.OrdinalIgnoreCase))
                {
                    usedElevatedSmart = true;
                }
            }

            if (drive.OperatingHours.Availability == MetricAvailabilityState.Available && drive.OperatingHours.Value.HasValue)
            {
                details.Add($"Power-on hours: {drive.OperatingHours.Value.Value:F0} h");
            }

            if (drive.HealthSummary.Contains("Unhealthy", StringComparison.OrdinalIgnoreCase)
                || drive.HealthSummary.Contains("Warning", StringComparison.OrdinalIgnoreCase)
                || drive.HealthSummary.Contains("Degraded", StringComparison.OrdinalIgnoreCase))
            {
                driveWarning = true;
                if (drive.HealthSummary.Contains("Unhealthy", StringComparison.OrdinalIgnoreCase))
                {
                    driveCritical = true;
                }
            }

            // V-11: Evaluate typed NVMe health evidence directly whenever available (never relying on ReadErrorsTotal or invented spare thresholds).
            if (drive.NvmeHealth is NvmeHealthTelemetry nvme)
            {
                usedElevatedSmart = true;
                foreach (var attr in drive.SmartAttributes.Where(a => a.Id is "RERR" or "WERR"
                    && a.Availability == MetricAvailabilityState.Available && a.Value > 0))
                {
                    driveWarning = true;
                    details.Add($"{attr.Name} = {attr.Value:F0}");
                }

                if (nvme.CriticalWarningAvailability == MetricAvailabilityState.Available && nvme.CriticalWarning.HasValue)
                {
                    byte cw = nvme.CriticalWarning.Value;
                    if (cw != 0)
                    {
                        driveWarning = true;
                        driveCritical = true;
                        nvmeTempCritical = (cw & 0x02) != 0;
                        details.Add($"NVMe Critical Warning = 0x{cw:X2} ({DescribeNvmeCriticalWarningBits(cw)})");
                    }
                    else
                    {
                        details.Add("NVMe Critical Warning = 0x00");
                    }
                }
                else
                {
                    drivePartialCoverage = true;
                    details.Add("NVMe Critical Warning: unavailable");
                }

                if (nvme.MediaErrorsAvailability == MetricAvailabilityState.Available && nvme.MediaErrors.HasValue)
                {
                    if (nvme.MediaErrors.Value > 0)
                    {
                        driveWarning = true;
                        driveCritical = true;
                        bool approx = nvme.MediaErrorsIsApproximate || nvme.MediaErrors.Value > NvmeHealthTelemetry.MaxExactDoubleInteger;
                        details.Add(approx
                            ? $"NVMe Media Errors ≈ {nvme.MediaErrors.Value.ToString("G6", CultureInfo.InvariantCulture)} (approximate 128-bit counter exceeding exact double integer precision; nonzero fault confirmed)"
                            : $"NVMe Media Errors = {nvme.MediaErrors.Value:F0}");
                    }
                    else
                    {
                        details.Add("NVMe Media Errors = 0");
                    }
                }
                else
                {
                    drivePartialCoverage = true;
                    details.Add("NVMe Media Errors: unavailable");
                }

                if (nvme.AvailableSpareAvailability == MetricAvailabilityState.Available
                    && nvme.AvailableSparePercent.HasValue
                    && nvme.AvailableSpareThresholdAvailability == MetricAvailabilityState.Available
                    && nvme.AvailableSpareThresholdPercent.HasValue)
                {
                    double spare = nvme.AvailableSparePercent.Value;
                    double thr = nvme.AvailableSpareThresholdPercent.Value;
                    if (spare < thr)
                    {
                        driveWarning = true;
                        driveCritical = true;
                        details.Add($"NVMe Available Spare = {spare:F0}% (below controller threshold {thr:F0}%)");
                    }
                    else
                    {
                        details.Add($"NVMe Available Spare = {spare:F0}% (controller threshold {thr:F0}%)");
                    }
                }
                else
                {
                    drivePartialCoverage = true;
                    if (nvme.AvailableSpareAvailability == MetricAvailabilityState.Available && nvme.AvailableSparePercent.HasValue)
                    {
                        details.Add($"NVMe Available Spare = {nvme.AvailableSparePercent.Value:F0}% (controller threshold unavailable)");
                    }
                    else
                    {
                        details.Add("NVMe Available Spare / Threshold: unavailable");
                    }
                }

                if (nvme.PercentageUsedAvailability == MetricAvailabilityState.Available && nvme.PercentageUsed.HasValue)
                {
                    double used = nvme.PercentageUsed.Value;
                    if (used >= 100.0)
                    {
                        // V-11: Per Microsoft NVME_HEALTH_INFO_LOG docs, PercentageUsed >= 100 (including 120, 255)
                        // is an endurance-consumption estimate, NOT proof of confirmed device failure.
                        driveWarning = true;
                        details.Add($"NVMe Percentage Used = {used:F0}% (estimated endurance reached/exceeded; endurance estimate — does not by itself confirm device failure)");
                    }
                    else if (used >= 90.0)
                    {
                        driveWarning = true;
                        details.Add($"NVMe Percentage Used = {used:F0}% (high estimated endurance consumption)");
                    }
                    else
                    {
                        details.Add($"NVMe Percentage Used = {used:F0}%");
                    }
                }
                else
                {
                    drivePartialCoverage = true;
                    details.Add("NVMe Percentage Used: unavailable");
                }

                if (nvme.IsPartialCoverage)
                {
                    drivePartialCoverage = true;
                    if (!string.IsNullOrWhiteSpace(nvme.CoverageNote))
                    {
                        details.Add($"NVMe coverage note: {nvme.CoverageNote}");
                    }
                }
            }
            else
            {
                if (drive.IsNvme)
                {
                    drivePartialCoverage = true;
                    details.Add("NVMe controller health log unavailable.");
                }
                // Independent Windows reliability evidence remains actionable.
                bool hasNonTempHealthIndicator = false;

                if (drive.Health.Availability == MetricAvailabilityState.Available && drive.Health.Value.HasValue)
                {
                    hasNonTempHealthIndicator = true;
                    details.Add($"Remaining life: {drive.Health.Value.Value:F0}%");
                    if (drive.Health.Value.Value <= 15) driveWarning = true;
                }

                foreach (SmartAttributeTelemetry attr in drive.SmartAttributes)
                {
                    if (attr.Availability != MetricAvailabilityState.Available || !attr.Value.HasValue) continue;
                    if (attr.Id is "WEAR" or "RERR" or "WERR" or "NVME_CW" or "NVME_MEDIA_ERR" or "NVME_SPARE" or "NVME_USED")
                    {
                        hasNonTempHealthIndicator = true;
                    }
                    if (attr.Name.Contains("Critical Warning", StringComparison.OrdinalIgnoreCase) && attr.Value.Value > 0)
                    {
                        driveWarning = true;
                        driveCritical = true;
                        details.Add($"SMART Critical Warning = {attr.Value.Value:F0}");
                    }
                    else if (attr.Name.Contains("Media", StringComparison.OrdinalIgnoreCase)
                             && attr.Name.Contains("Error", StringComparison.OrdinalIgnoreCase)
                             && attr.Value.Value > 0)
                    {
                        driveWarning = true;
                        driveCritical = true;
                        details.Add($"{attr.Name} = {attr.Value.Value:F0}");
                    }
                    else if (attr.Id is "RERR" or "WERR" && attr.Value.Value > 0)
                    {
                        driveWarning = true;
                        details.Add($"{attr.Name} = {attr.Value.Value:F0}");
                    }
                }

                if (hasSmartCoverage && !hasNonTempHealthIndicator)
                {
                    drivePartialCoverage = true;
                    details.Add("Partial SMART coverage: only drive temperature/operating counters were available; health wear and error counters were unavailable.");
                }
            }

            // R4 (V-11 & V-28): Preserve an indicative elevated storage-temperature advisory reusing the
            // configured storage temperature threshold, without classifying the drive as failed or critical
            // unless a verified controller-reported thermal warning (e.g. NVMe CriticalWarning 0x02) is present.
            if (!nvmeTempCritical
                && hasTemperature
                && drive.Temperature.Value >= advisoryTempThresholdC)
            {
                driveTempAdvisory = true;
                details.Add($"Temperature advisory: {drive.Temperature.Value:F0} °C meets or exceeds configured indicative threshold ({advisoryTempThresholdC} °C; indicative advisory only, not a verified device-specific failure limit)");
            }

            if (drive.SmartAvailability != MetricAvailabilityState.Available && !string.IsNullOrWhiteSpace(drive.SmartAvailabilityReason))
            {
                details.Add($"SMART note: {drive.SmartAvailabilityReason}");
            }

            bool hasHealthWarning = driveWarning;
            bool hasAnyFinding = driveWarning || driveTempAdvisory;
            if (hasAnyFinding) warningCount++;
            if (driveTempAdvisory && !hasHealthWarning) tempAdvisoryOnlyCount++;
            if (drivePartialCoverage && hasSmartCoverage) partialCoverageCount++;

            string? recommendation = hasHealthWarning
                ? "Back up important data and review full SMART attributes in the Storage section."
                : (driveTempAdvisory
                    ? "Check enclosure airflow, heatsink contact, and the drive manufacturer's operating temperature specification. This indicative advisory does not by itself indicate drive failure."
                    : null);

            findings.Add(new DiagnosticFinding(
                $"Disk {drive.DriveIndex}: {drive.Model}",
                string.Join(" | ", details),
                driveCritical ? "Error" : (hasAnyFinding ? "Warning" : "Info"),
                recommendation));
        }

        sw.Stop();
        DiagnosticCheckStatus finalStatus = warningCount > 0
            ? DiagnosticCheckStatus.FindingsDetected
            : (smartUnavailableCount > 0 || partialCoverageCount > 0
                ? DiagnosticCheckStatus.Inconclusive
                : DiagnosticCheckStatus.Passed);

        string finalSummary = warningCount > 0
            ? (tempAdvisoryOnlyCount == warningCount
                ? $"Inspected {drives.Count} physical drive(s): {tempAdvisoryOnlyCount} drive(s) triggered an indicative elevated-temperature advisory (no confirmed SMART/NVMe failure reported)."
                : (smartUnavailableCount > 0 || partialCoverageCount > 0
                    ? $"Inspected {drives.Count} physical drive(s): {warningCount} drive(s) reported health, SMART, or temperature findings (with partial coverage on {smartUnavailableCount + partialCoverageCount} drive(s))."
                    : $"Inspected {drives.Count} physical drive(s): {warningCount} drive(s) reported health, SMART, or temperature findings."))
            : (smartUnavailableCount > 0 || partialCoverageCount > 0)
                ? $"Inspected {drives.Count} physical drive(s): no warnings were reported among observed indicators, but full SMART/NVMe health coverage was incomplete for {smartUnavailableCount + partialCoverageCount} drive(s) (partial coverage — does not confirm full health verification)."
                : $"Inspected {drives.Count} physical drive(s): supported storage health indicators reported normal status.";

        return CreateSimpleResult(
            runGroupId, def,
            finalStatus,
            started, DateTimeOffset.UtcNow,
            usedElevation: usedElevatedSmart,
            exitCode: 0,
            dataSource: usedElevatedSmart ? "Windows Storage APIs + Elevated NVMe/SMART IOCTL" : "Windows Storage APIs (Standard User)",
            summary: finalSummary,
            findings: findings, durationMsOverride: sw.ElapsedMilliseconds);
    }

    private static string DescribeNvmeCriticalWarningBits(byte cw)
    {
        var flags = new List<string>();
        if ((cw & 0x01) != 0) flags.Add("Available spare below threshold");
        if ((cw & 0x02) != 0) flags.Add("Controller-reported temperature threshold condition (over or under temperature)");
        if ((cw & 0x04) != 0) flags.Add("NVM subsystem reliability degraded");
        if ((cw & 0x08) != 0) flags.Add("Media in read-only mode");
        if ((cw & 0x10) != 0) flags.Add("Volatile memory backup device failed");
        if ((cw & 0xE0) != 0) flags.Add($"Vendor/reserved bits 0x{cw & 0xE0:X2}");
        return flags.Count > 0 ? string.Join(", ", flags) : $"0x{cw:X2}";
    }

    private DiagnosticCheckResult RunStorageCapacityAndFsCheck(
        string runGroupId, DiagnosticCheckDefinition def, DateTimeOffset started, Stopwatch sw, CancellationToken ct)
    {
        TelemetrySnapshotEnvelope? snap = _monitoringService.GetLatestSnapshot();
        var volumes = new List<(string DriveLetter, string Label, string FileSystem, double TotalGb, double FreeGb, double UsedPct)>();

        if (snap?.Storage.LogicalVolumes is { Count: > 0 } snapVolumes)
        {
            foreach (LogicalVolumeTelemetry v in snapVolumes)
            {
                double totalGb = v.TotalCapacity.Value ?? 0;
                double freeGb = v.AvailableSpace.Value ?? 0;
                double usedPct = v.Utilization.Value ?? (totalGb > 0 ? ((totalGb - freeGb) / totalGb) * 100.0 : 0);
                volumes.Add((v.DriveLetter, v.Label, v.FileSystem, totalGb, freeGb, usedPct));
            }
        }
        else
        {
            foreach (DriveInfo di in DriveInfo.GetDrives())
            {
                try
                {
                    if (!di.IsReady || di.DriveType != DriveType.Fixed) continue;
                    double totalGb = di.TotalSize / (1024d * 1024d * 1024d);
                    double freeGb = di.AvailableFreeSpace / (1024d * 1024d * 1024d);
                    double usedPct = totalGb > 0 ? ((totalGb - freeGb) / totalGb) * 100.0 : 0;
                    volumes.Add((di.Name.TrimEnd('\\'), di.VolumeLabel, di.DriveFormat, totalGb, freeGb, usedPct));
                }
                catch { }
            }
        }

        if (volumes.Count == 0)
        {
            sw.Stop();
            return CreateSimpleResult(
                runGroupId, def, DiagnosticCheckStatus.Unavailable, started, DateTimeOffset.UtcNow,
                usedElevation: false, exitCode: null, dataSource: "Windows Logical Volumes",
                summary: "No ready local fixed volumes were detected.",
                findings: Array.Empty<DiagnosticFinding>(), durationMsOverride: sw.ElapsedMilliseconds);
        }

        var findings = new List<DiagnosticFinding>();
        int warningCount = 0;
        bool checkedDirtyBit = false;
        bool elevatedAvailable = _elevatedClient.IsElevatedHelperConnected;

        foreach (var vol in volumes)
        {
            ct.ThrowIfCancellationRequested();
            double freePct = Math.Max(0, 100.0 - vol.UsedPct);
            string dirtyText = "Dirty-bit not queried (requires elevation)";
            bool isDirty = false;

            if (elevatedAvailable
                && DiagnosticCatalog.TryNormalizeVolumeLetter(vol.DriveLetter, out string normalizedDrive)
                && (vol.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase)
                    || vol.FileSystem.Equals("ReFS", StringComparison.OrdinalIgnoreCase)
                    || vol.FileSystem.StartsWith("FAT", StringComparison.OrdinalIgnoreCase)))
            {
                var dirtyOutcome = QueryVolumeDirtyBitViaElevated(normalizedDrive, ct);
                if (dirtyOutcome is not null)
                {
                    checkedDirtyBit = true;
                    dirtyText = dirtyOutcome.Value.Summary;
                    if (dirtyOutcome.Value.Status == DiagnosticCheckStatus.FindingsDetected)
                    {
                        isDirty = true;
                    }
                }
            }

            bool lowSpace = freePct < 10.0;
            bool criticalSpace = freePct < 5.0;
            if (lowSpace || isDirty) warningCount++;

            string severity = (criticalSpace || isDirty) ? "Warning" : lowSpace ? "Warning" : "Info";
            string? recommendation = null;
            if (isDirty)
            {
                recommendation = "Volume dirty bit is set. Consider running a read-only CHKDSK check or scheduling a standard Windows disk check manually.";
            }
            else if (lowSpace)
            {
                recommendation = "Free up disk space so Windows updates, virtual memory, and SSD wear-leveling maintain healthy headroom (at least 10-15% free).";
            }

            string labelPart = string.IsNullOrWhiteSpace(vol.Label) ? string.Empty : $" ({vol.Label})";
            findings.Add(new DiagnosticFinding(
                $"{vol.DriveLetter}{labelPart} — {vol.FileSystem}",
                $"{vol.FreeGb:F1} GB free of {vol.TotalGb:F1} GB ({freePct:F1}% free) | {dirtyText}",
                severity,
                recommendation));
        }

        if (!elevatedAvailable)
        {
            findings.Add(new DiagnosticFinding(
                "Dirty-bit check skipped in standard-user mode",
                "fsutil dirty query requires administrator privileges. Enable Advanced Monitoring or run an elevated diagnostic first to include dirty-bit status.",
                "Info"));
        }

        sw.Stop();
        return CreateSimpleResult(
            runGroupId, def,
            warningCount > 0 ? DiagnosticCheckStatus.FindingsDetected : DiagnosticCheckStatus.Passed,
            started, DateTimeOffset.UtcNow,
            usedElevation: checkedDirtyBit,
            exitCode: 0,
            dataSource: checkedDirtyBit ? "Windows Logical Volumes + Elevated fsutil dirty query" : "Windows Logical Volumes (Standard User)",
            summary: warningCount > 0
                ? $"Analyzed {volumes.Count} logical volume(s): {warningCount} volume(s) have low free space or a set dirty bit."
                : $"Analyzed {volumes.Count} logical volume(s): capacity and file systems look healthy" + (checkedDirtyBit ? " (dirty bits clean)." : "."),
            findings: findings, durationMsOverride: sw.ElapsedMilliseconds);
    }

    private (DiagnosticCheckStatus Status, string Summary)? QueryVolumeDirtyBitViaElevated(string normalizedDrive, CancellationToken ct)
    {
        if (!_elevatedClient.TryStartDiagnosticJob(PrivilegedOperations.DiagQueryVolumeDirtyBit, normalizedDrive, out var startPayload, out _)
            || startPayload is null)
        {
            return null;
        }

        var waitSw = Stopwatch.StartNew();
        while (waitSw.Elapsed < TimeSpan.FromSeconds(15))
        {
            if (ct.IsCancellationRequested) break;
            if (_elevatedClient.TryPollDiagnosticJob(startPayload.JobId, out var status, out _)
                && status is not null && status.IsCompleted)
            {
                bool? dirty = DiagnosticOutputClassifier.ClassifyFsutilDirtyQuery(status.ExitCode ?? -1, status.StdOut, status.StdErr);
                return dirty switch
                {
                    true => (DiagnosticCheckStatus.FindingsDetected, $"Dirty bit SET on {normalizedDrive}"),
                    false => (DiagnosticCheckStatus.Passed, $"Dirty bit clean on {normalizedDrive}"),
                    null => (DiagnosticCheckStatus.Inconclusive, $"Dirty bit status inconclusive on {normalizedDrive}")
                };
            }
            Thread.Sleep(150);
        }

        return null;
    }

    // -------------------------------------------------------------------------
    // 3. Battery & Power Diagnostics (Standard User)
    // -------------------------------------------------------------------------

    private DiagnosticCheckResult RunBatteryHealthCheck(
        string runGroupId, DiagnosticCheckDefinition def, DateTimeOffset started, Stopwatch sw)
    {
        TelemetrySnapshotEnvelope? snap = _monitoringService.GetLatestSnapshot();
        var (status, summary, findings) = EvaluateBatteryHealth(snap?.Battery, snap?.Inventory.Battery);
        sw.Stop();

        return CreateSimpleResult(
            runGroupId, def, status, started, DateTimeOffset.UtcNow,
            usedElevation: false, exitCode: status == DiagnosticCheckStatus.Unavailable ? null : 0,
            dataSource: "Windows Battery / ACPI Telemetry",
            summary: summary, findings: findings, durationMsOverride: sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// V-22: Evaluates battery health without classifying unavailable wear/capacity measurements as Passed.
    /// Preserves confirmed wear warnings even when partial coverage exists across multi-battery systems.
    /// </summary>
    internal static (DiagnosticCheckStatus Status, string Summary, IReadOnlyList<DiagnosticFinding> Findings)
        EvaluateBatteryHealth(BatteryTelemetry? bat, BatteryInventory? inv)
    {
        bool hasBattery = bat?.HasBattery ?? inv?.HasBattery ?? false;
        if (bat?.PresenceUnknown == true || (bat is null && (inv is null || inv.PresenceUnknown || inv.HasBattery)))
            return (DiagnosticCheckStatus.Inconclusive, "Battery presence or telemetry is unavailable.",
                [new DiagnosticFinding("Battery observation unavailable", "Windows battery evidence is pending.", "Info")]);

        if (!hasBattery || bat is null)
        {
            return (
                DiagnosticCheckStatus.Unavailable,
                "No battery hardware detected (desktop or AC-only system).",
                [new DiagnosticFinding("No battery present", "This Windows system does not expose a battery device. Battery health diagnostics apply only to portable/UPS systems.", "Info")]);
        }

        var findings = new List<DiagnosticFinding>();
        bool wearWarning = false;
        bool hasAnyWearEvidence = false;
        bool hasMissingHealthEvidence = false;

        string designText = bat.DesignCapacity.Availability == MetricAvailabilityState.Available && bat.DesignCapacity.Value.HasValue
            ? $"{bat.DesignCapacity.Value.Value:F0} {bat.DesignCapacity.Unit}"
            : (!bat.IsRelativeCapacity && inv?.DesignCapacityMWh.HasValue == true
                ? $"{inv.DesignCapacityMWh.Value:F0} mWh"
                : "Unavailable");
        string fullText = bat.FullChargeCapacity.Availability == MetricAvailabilityState.Available && bat.FullChargeCapacity.Value.HasValue
            ? $"{bat.FullChargeCapacity.Value.Value:F0} {bat.FullChargeCapacity.Unit}"
            : "Unavailable";
        string wearText = bat.BatteryWear.Availability == MetricAvailabilityState.Available && bat.BatteryWear.Value.HasValue
            ? $"{bat.BatteryWear.Value.Value:F1}%"
            : "Unavailable";
        string cyclesText = bat.ChargeCycles.Availability == MetricAvailabilityState.Available && bat.ChargeCycles.Value.HasValue
            ? $"{bat.ChargeCycles.Value.Value:F0}"
            : "Unavailable";

        // R2 (V-20 & V-22): Account for incomplete battery enumeration or unreadable packs even when
        // only 1 pack was successfully observed on a multi-battery system.
        if (bat.HasIncompleteBatteryCoverage
            || (bat.DetectedBatteryCount > 0 && bat.DetectedBatteryCount > bat.ObservedBatteryCount))
        {
            hasMissingHealthEvidence = true;
        }

        if (bat.Devices is { Count: > 0 } && (bat.Devices.Count > 1 || bat.HasIncompleteBatteryCoverage || bat.Devices.Any(d => d.ObservationFailed)))
        {
            foreach (BatteryDeviceTelemetry dev in bat.Devices)
            {
                if (dev.ObservationFailed)
                {
                    hasMissingHealthEvidence = true;
                    findings.Add(new DiagnosticFinding(
                        $"{dev.Name} ({dev.DeviceId}) — Observation failed",
                        $"Battery pack was detected but could not be queried: {dev.ObservationFailureReason ?? "device read failed"}. Unreadable packs are not treated as healthy.",
                        "Warning",
                        "Verify battery seating/ACPI firmware status or generate the Windows Battery Report to inspect all battery packs."));
                    continue;
                }

                bool devHasWear = dev.BatteryWear.Availability == MetricAvailabilityState.Available && dev.BatteryWear.Value.HasValue;
                if (devHasWear)
                {
                    hasAnyWearEvidence = true;
                    if (dev.BatteryWear.Value!.Value >= 40.0)
                    {
                        wearWarning = true;
                    }
                }
                else
                {
                    hasMissingHealthEvidence = true;
                }

                string devDesign = dev.DesignCapacity.Availability == MetricAvailabilityState.Available && dev.DesignCapacity.Value.HasValue
                    ? $"{dev.DesignCapacity.Value.Value:F0} {dev.DesignCapacity.Unit}"
                    : "Unavailable";
                string devFull = dev.FullChargeCapacity.Availability == MetricAvailabilityState.Available && dev.FullChargeCapacity.Value.HasValue
                    ? $"{dev.FullChargeCapacity.Value.Value:F0} {dev.FullChargeCapacity.Unit}"
                    : "Unavailable";
                string devWear = devHasWear ? $"{dev.BatteryWear.Value!.Value:F1}%" : "Unavailable";

                findings.Add(new DiagnosticFinding(
                    $"{dev.Name} ({dev.DeviceId})",
                    $"Design: {devDesign} | Full charge: {devFull} | Estimated wear: {devWear} | State: {dev.ChargeState}",
                    devHasWear && dev.BatteryWear.Value!.Value >= 40.0 ? "Warning" : (!devHasWear ? "Warning" : "Info"),
                    !devHasWear ? "Battery capacity/wear measurements were unavailable for this battery pack; health cannot be confirmed clear." : null));
            }
        }
        else
        {
            if (bat.BatteryWear.Availability == MetricAvailabilityState.Available && bat.BatteryWear.Value.HasValue)
            {
                hasAnyWearEvidence = true;
                if (bat.BatteryWear.Value.Value >= 40.0)
                {
                    wearWarning = true;
                }
            }
            else
            {
                hasMissingHealthEvidence = true;
            }
        }

        findings.Insert(0, new DiagnosticFinding(
            "Battery Identity & Power State",
            $"{inv?.Name ?? "System Battery"} ({inv?.Chemistry ?? "Unknown chemistry"}) — AC: {bat.AcAdapterStatus}, State: {bat.ChargeState}"
            + (bat.ChargePercent.Value.HasValue ? $" ({bat.ChargePercent.Value.Value:F0}%)" : string.Empty),
            "Info"));

        findings.Insert(1, new DiagnosticFinding(
            "Capacity & Wear",
            $"Design capacity: {designText} | Full charge capacity: {fullText} | Estimated wear: {wearText} | Cycle count: {cyclesText}",
            wearWarning || hasMissingHealthEvidence ? "Warning" : "Info",
            wearWarning
                ? "Battery full-charge capacity has degraded significantly (>= 40% wear). Generate the Windows Battery Report to inspect historical capacity decline."
                : (hasMissingHealthEvidence
                    ? "Battery design/full-charge wear measurements are unavailable or incomplete. Run the Windows Battery Report or verify ACPI battery telemetry."
                    : null)));

        DiagnosticCheckStatus status = wearWarning
            ? DiagnosticCheckStatus.FindingsDetected
            : (!hasAnyWearEvidence || hasMissingHealthEvidence)
                ? DiagnosticCheckStatus.Inconclusive
                : DiagnosticCheckStatus.Passed;

        string summary = wearWarning
            ? (hasMissingHealthEvidence
                ? $"Battery wear is elevated ({wearText}; partial coverage: health data unavailable for one or more battery packs)."
                : $"Battery wear is elevated ({wearText}; full charge {fullText} vs design {designText}).")
            : (!hasAnyWearEvidence || hasMissingHealthEvidence)
                ? $"Battery is present (AC: {bat.AcAdapterStatus}, state: {bat.ChargeState}), but battery wear/capacity health measurements are unavailable or incomplete; health verdict is inconclusive."
                : $"Battery health verified (wear: {wearText}, cycles: {cyclesText}, AC: {bat.AcAdapterStatus}).";

        return (status, summary, findings);
    }

    private DiagnosticCheckResult RunBatteryReportCheck(
        string runGroupId, DiagnosticCheckDefinition def, DateTimeOffset started, Stopwatch sw, CancellationToken ct)
    {
        TelemetrySnapshotEnvelope? snap = _monitoringService.GetLatestSnapshot();
        bool hasBattery = snap?.Battery.HasBattery ?? snap?.Inventory.Battery.HasBattery ?? false;
        if (snap is null || snap.Battery.PresenceUnknown)
        {
            sw.Stop();
            return CreateSimpleResult(runGroupId, def, DiagnosticCheckStatus.Inconclusive, started, DateTimeOffset.UtcNow,
                usedElevation: false, exitCode: null, dataSource: "Windows battery providers",
                summary: "Battery presence is currently unknown.", findings: [], durationMsOverride: sw.ElapsedMilliseconds);
        }
        if (!hasBattery)
        {
            sw.Stop();
            return CreateSimpleResult(
                runGroupId, def, DiagnosticCheckStatus.Unavailable, started, DateTimeOffset.UtcNow,
                usedElevation: false, exitCode: null, dataSource: "powercfg.exe /batteryreport",
                summary: "Battery report unavailable: no battery hardware is installed on this system.",
                findings: [new DiagnosticFinding("No battery present", "Windows powercfg /batteryreport only generates reports on systems with a battery.", "Info")],
                durationMsOverride: sw.ElapsedMilliseconds);
        }

        Directory.CreateDirectory(_reportsDirectory);
        string fileName = $"battery-report-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.html";
        string outputPath = Path.Combine(_reportsDirectory, fileName);
        string powerCfgPath = Path.Combine(Environment.SystemDirectory, "powercfg.exe");

        if (!File.Exists(powerCfgPath))
        {
            sw.Stop();
            return CreateSimpleResult(
                runGroupId, def, DiagnosticCheckStatus.Unavailable, started, DateTimeOffset.UtcNow,
                usedElevation: false, exitCode: null, dataSource: "System32\\powercfg.exe",
                summary: "Windows powercfg.exe was not found in System32.",
                findings: Array.Empty<DiagnosticFinding>(), durationMsOverride: sw.ElapsedMilliseconds);
        }

        var psi = new ProcessStartInfo
        {
            FileName = powerCfgPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = _reportsDirectory
        };
        psi.ArgumentList.Add("/batteryreport");
        psi.ArgumentList.Add("/output");
        psi.ArgumentList.Add(outputPath);

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            sw.Stop();
            return CreateSimpleResult(
                runGroupId, def, DiagnosticCheckStatus.Failed, started, DateTimeOffset.UtcNow,
                usedElevation: false, exitCode: null, dataSource: "System32\\powercfg.exe",
                summary: "Failed to start powercfg.exe.",
                findings: Array.Empty<DiagnosticFinding>(), durationMsOverride: sw.ElapsedMilliseconds);
        }

        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);

        while (!proc.WaitForExit(150))
        {
            if (ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                ct.ThrowIfCancellationRequested();
            }
            if (sw.Elapsed > TimeSpan.FromSeconds(45))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                sw.Stop();
                return CreateSimpleResult(
                    runGroupId, def, DiagnosticCheckStatus.Failed, started, DateTimeOffset.UtcNow,
                    usedElevation: false, exitCode: null, dataSource: "System32\\powercfg.exe",
                    summary: "powercfg /batteryreport timed out after 45 seconds.",
                    findings: Array.Empty<DiagnosticFinding>(), durationMsOverride: sw.ElapsedMilliseconds);
            }
        }

        string combined = CombineOutput(stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
        sw.Stop();

        if (proc.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
        {
            PruneOldBatteryReports();
            lock (_stateLock)
            {
                _latestBatteryReportPath = outputPath;
            }

            long sizeKb = Math.Max(1, new FileInfo(outputPath).Length / 1024);
            return CreateSimpleResult(
                runGroupId, def, DiagnosticCheckStatus.Passed, started, DateTimeOffset.UtcNow,
                usedElevation: false, exitCode: 0, dataSource: "System32\\powercfg.exe /batteryreport",
                summary: $"Generated Windows HTML battery report ({sizeKb} KB) in VERGIL's local reports folder.",
                findings:
                [
                    new DiagnosticFinding(
                        "Battery report generated",
                        $"Saved to {outputPath} ({sizeKb} KB). Use 'Export Battery Report' to save a copy to a location of your choice.",
                        "Info")
                ],
                rawOutput: combined,
                reportFilePath: outputPath,
                durationMsOverride: sw.ElapsedMilliseconds);
        }

        return CreateSimpleResult(
            runGroupId, def, DiagnosticCheckStatus.Failed, started, DateTimeOffset.UtcNow,
            usedElevation: false, exitCode: proc.ExitCode, dataSource: "System32\\powercfg.exe /batteryreport",
            summary: $"powercfg /batteryreport failed with exit code {proc.ExitCode}.",
            findings: [new DiagnosticFinding("Battery report failed", TruncateSingleLine(combined, 300), "Error")],
            rawOutput: combined,
            durationMsOverride: sw.ElapsedMilliseconds);
    }

    private DiagnosticCheckResult RunPowerEventsCheck(
        string runGroupId, DiagnosticCheckDefinition def, DateTimeOffset started, Stopwatch sw, CancellationToken ct)
    {
        const long SevenDaysMs = 7L * 24 * 60 * 60 * 1000;
        string xpath =
            $"*[System[Provider[@Name='Microsoft-Windows-Kernel-Power' " +
            $"or @Name='Microsoft-Windows-Power-Troubleshooter' " +
            $"or @Name='Microsoft-Windows-Kernel-Processor-Power' " +
            $"or @Name='ACPI' or @Name='Microsoft-Windows-Battery'] " +
            $"and TimeCreated[timediff(@SystemTime) <= {SevenDaysMs}]]]";

        var findings = new List<DiagnosticFinding>();
        int unexpectedPowerLossCount = 0;
        int thermalOrThrottleCount = 0;
        int sleepWakeCount = 0;
        int errorWarningCount = 0;

        try
        {
            var query = new EventLogQuery("System", PathType.LogName, xpath) { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            int inspected = 0;
            while (inspected < 100)
            {
                ct.ThrowIfCancellationRequested();
                using EventRecord? rec = reader.ReadEvent();
                if (rec is null) break;
                inspected++;

                string provider = rec.ProviderName ?? "Unknown";
                int eventId = rec.Id;
                byte level = rec.Level ?? 4;
                DateTimeOffset timeUtc = rec.TimeCreated.HasValue
                    ? new DateTimeOffset(rec.TimeCreated.Value.ToUniversalTime(), TimeSpan.Zero)
                    : DateTimeOffset.UtcNow;

                if (provider.Equals("Microsoft-Windows-Kernel-Power", StringComparison.OrdinalIgnoreCase) && eventId == 41)
                {
                    unexpectedPowerLossCount++;
                }
                else if (provider.Equals("Microsoft-Windows-Kernel-Processor-Power", StringComparison.OrdinalIgnoreCase) && eventId == 37)
                {
                    thermalOrThrottleCount++;
                }
                else if (provider.Equals("Microsoft-Windows-Power-Troubleshooter", StringComparison.OrdinalIgnoreCase) && eventId == 1)
                {
                    sleepWakeCount++;
                }

                if (level is 1 or 2 or 3)
                {
                    errorWarningCount++;
                    if (findings.Count < 8)
                    {
                        string msg = SafeFormatEventDescription(rec) ?? $"Event ID {eventId}";
                        findings.Add(new DiagnosticFinding(
                            $"{provider} (Event {eventId}) — {timeUtc.ToLocalTime():yyyy-MM-dd HH:mm}",
                            TruncateSingleLine(msg, 220),
                            level <= 2 ? "Warning" : "Info"));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            return CreateSimpleResult(
                runGroupId, def, DiagnosticCheckStatus.Unavailable, started, DateTimeOffset.UtcNow,
                usedElevation: false, exitCode: null, dataSource: "Windows Event Log (System / Power)",
                summary: $"Unable to query power diagnostic events: {ex.Message}",
                findings: Array.Empty<DiagnosticFinding>(), durationMsOverride: sw.ElapsedMilliseconds);
        }

        if (unexpectedPowerLossCount > 0)
        {
            findings.Insert(0, new DiagnosticFinding(
                $"Unexpected power loss events: {unexpectedPowerLossCount}",
                "Microsoft-Windows-Kernel-Power Event 41 indicates the system rebooted without cleanly shutting down first.",
                "Warning",
                "Check power adapter/battery health, firmware updates, and thermal conditions if unexpected power loss recurs."));
        }

        if (thermalOrThrottleCount > 0)
        {
            findings.Insert(0, new DiagnosticFinding(
                $"Firmware processor power/thermal throttling events: {thermalOrThrottleCount}",
                "Microsoft-Windows-Kernel-Processor-Power Event 37 indicates firmware limited processor speed due to power or thermal limits.",
                "Warning",
                "Review Cooling & CPU temperatures and verify AC power adapter wattage."));
        }

        findings.Add(new DiagnosticFinding(
            "Sleep / Wake transitions (last 7 days)",
            $"{sleepWakeCount} recorded resume event(s) from Microsoft-Windows-Power-Troubleshooter.",
            "Info"));

        sw.Stop();
        bool hasWarnings = unexpectedPowerLossCount > 0 || thermalOrThrottleCount > 0 || errorWarningCount > 0;
        return CreateSimpleResult(
            runGroupId, def,
            hasWarnings ? DiagnosticCheckStatus.FindingsDetected : DiagnosticCheckStatus.Passed,
            started, DateTimeOffset.UtcNow,
            usedElevation: false, exitCode: 0, dataSource: "Windows Event Log (System / Power, 7 days)",
            summary: hasWarnings
                ? $"Power events (last 7d): {unexpectedPowerLossCount} Kernel-Power 41, {thermalOrThrottleCount} firmware throttling, {errorWarningCount} warning/error event(s), {sleepWakeCount} wake transition(s)."
                : $"Power events (last 7d): no power errors detected ({sleepWakeCount} normal sleep/wake transition(s)).",
            findings: findings, durationMsOverride: sw.ElapsedMilliseconds);
    }

    // -------------------------------------------------------------------------
    // 4. Elevated Storage & Windows Integrity Checks (via Vergil.Elevated IPC)
    // -------------------------------------------------------------------------

    private async Task<DiagnosticCheckResult> RunElevatedCheckAsync(
        string runGroupId, DiagnosticCheckDefinition def, string? volumeLetter, CancellationToken ct)
    {
        DateTimeOffset started = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();

        string? operation = def.CheckId switch
        {
            DiagnosticCheckIds.StorageChkdskReadOnly => PrivilegedOperations.DiagChkdskReadOnly,
            DiagnosticCheckIds.IntegritySfcVerifyOnly => PrivilegedOperations.DiagSfcVerifyOnly,
            DiagnosticCheckIds.IntegrityDismCheckHealth => PrivilegedOperations.DiagDismCheckHealth,
            DiagnosticCheckIds.IntegrityDismScanHealth => PrivilegedOperations.DiagDismScanHealth,
            DiagnosticCheckIds.IntegrityDismAnalyzeStore => PrivilegedOperations.DiagDismAnalyzeStore,
            _ => null
        };

        if (operation is null)
        {
            sw.Stop();
            return CreateSimpleResult(
                runGroupId, def, DiagnosticCheckStatus.Failed, started, DateTimeOffset.UtcNow,
                usedElevation: false, exitCode: null, dataSource: "Vergil.Elevated",
                summary: $"Unsupported elevated diagnostic check '{def.CheckId}'.",
                findings: Array.Empty<DiagnosticFinding>(), durationMsOverride: sw.ElapsedMilliseconds);
        }

        if (!_elevatedClient.EnsureElevatedForDiagnostics(out string? elevationError))
        {
            sw.Stop();
            string reason = elevationError ?? "Administrative elevation is unavailable.";
            return CreateSimpleResult(
                runGroupId, def, DiagnosticCheckStatus.Unavailable, started, DateTimeOffset.UtcNow,
                usedElevation: false, exitCode: null, dataSource: "Vergil.Launcher / Vergil.Elevated",
                summary: reason,
                findings:
                [
                    new DiagnosticFinding(
                        "Administrative elevation unavailable",
                        reason,
                        "Info",
                        "Deploy Vergil.Launcher.exe and Vergil.Elevated.exe to Program Files\\VERGIL\\Elevated and approve the UAC prompt to run this diagnostic.")
                ],
                durationMsOverride: sw.ElapsedMilliseconds);
        }

        string? opVolume = def.RequiresVolumeSelection ? volumeLetter : null;
        if (!_elevatedClient.TryStartDiagnosticJob(operation, opVolume, out ElevatedDiagnosticJobStartPayload? job, out string? startError)
            || job is null)
        {
            sw.Stop();
            string err = startError ?? "Vergil.Elevated declined to start the diagnostic job.";
            return CreateSimpleResult(
                runGroupId, def, DiagnosticCheckStatus.Failed, started, DateTimeOffset.UtcNow,
                usedElevation: true, exitCode: null, dataSource: "Vergil.Elevated",
                summary: err,
                findings: [new DiagnosticFinding("Diagnostic start rejected", err, "Error")],
                durationMsOverride: sw.ElapsedMilliseconds);
        }

        lock (_stateLock)
        {
            _activeElevatedJobId = job.JobId;
        }

        bool cancelSent = false;
        ElevatedDiagnosticJobStatusPayload? finalStatus = null;
        string? pollError = null;

        try
        {
            while (true)
            {
                if (ct.IsCancellationRequested && !cancelSent)
                {
                    cancelSent = true;
                    _elevatedClient.TryCancelDiagnosticJob(job.JobId, out _, out _);
                }

                if (!_elevatedClient.TryPollDiagnosticJob(job.JobId, out ElevatedDiagnosticJobStatusPayload? status, out string? err)
                    || status is null)
                {
                    pollError = err ?? "Lost IPC connection to Vergil.Elevated while diagnostic was running.";
                    break;
                }

                if (status.IsCompleted)
                {
                    finalStatus = status;
                    break;
                }

                // Wait responsively without cancelling the delay when it's a servicing operation that must finish cleanly.
                await Task.Delay(500).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_stateLock)
            {
                if (_activeElevatedJobId == job.JobId)
                {
                    _activeElevatedJobId = null;
                }
            }
        }

        sw.Stop();
        DateTimeOffset completedAt = DateTimeOffset.UtcNow;

        string toolLabel = def.CheckId switch
        {
            DiagnosticCheckIds.StorageChkdskReadOnly => $"chkdsk.exe {opVolume ?? string.Empty}".Trim(),
            DiagnosticCheckIds.IntegritySfcVerifyOnly => "sfc.exe /verifyonly",
            DiagnosticCheckIds.IntegrityDismCheckHealth => "dism.exe /Online /Cleanup-Image /CheckHealth",
            DiagnosticCheckIds.IntegrityDismScanHealth => "dism.exe /Online /Cleanup-Image /ScanHealth",
            DiagnosticCheckIds.IntegrityDismAnalyzeStore => "dism.exe /Online /Cleanup-Image /AnalyzeComponentStore",
            _ => operation
        };
        string dataSource = $"Vergil.Elevated ({toolLabel})";

        if (finalStatus is null)
        {
            return CreateSimpleResult(
                runGroupId, def, DiagnosticCheckStatus.Failed, started, completedAt,
                usedElevation: true, exitCode: null, dataSource: dataSource,
                summary: pollError ?? "Elevated diagnostic did not return a completion result.",
                findings: [new DiagnosticFinding("IPC failure", pollError ?? "Helper disconnected.", "Error")],
                durationMsOverride: sw.ElapsedMilliseconds);
        }

        string combinedOutput = CombineOutput(finalStatus.StdOut ?? string.Empty, finalStatus.StdErr ?? string.Empty);

        if (finalStatus.WasCancelled)
        {
            return CreateSimpleResult(
                runGroupId, def, DiagnosticCheckStatus.Cancelled, started, completedAt,
                usedElevation: true, exitCode: finalStatus.ExitCode, dataSource: dataSource,
                summary: $"{def.DisplayName} was safely cancelled.",
                findings: [new DiagnosticFinding("Cancelled by user", "The non-servicing diagnostic process was stopped before completion.", "Info")],
                rawOutput: combinedOutput,
                durationMsOverride: sw.ElapsedMilliseconds);
        }

        if (!string.IsNullOrWhiteSpace(finalStatus.Error) && finalStatus.ExitCode is null)
        {
            return CreateSimpleResult(
                runGroupId, def, DiagnosticCheckStatus.Failed, started, completedAt,
                usedElevation: true, exitCode: null, dataSource: dataSource,
                summary: finalStatus.Error,
                findings: [new DiagnosticFinding("Execution error", finalStatus.Error, "Error")],
                rawOutput: combinedOutput,
                durationMsOverride: sw.ElapsedMilliseconds);
        }

        int exitCode = finalStatus.ExitCode ?? -1;
        ClassifiedDiagnosticOutput classified = def.CheckId switch
        {
            DiagnosticCheckIds.StorageChkdskReadOnly =>
                DiagnosticOutputClassifier.ClassifyChkdskReadOnly(opVolume ?? "?", exitCode, finalStatus.StdOut, finalStatus.StdErr),
            DiagnosticCheckIds.IntegritySfcVerifyOnly =>
                DiagnosticOutputClassifier.ClassifySfcVerifyOnly(exitCode, finalStatus.StdOut, finalStatus.StdErr),
            DiagnosticCheckIds.IntegrityDismCheckHealth =>
                DiagnosticOutputClassifier.ClassifyDismHealthCheck(isDeepScan: false, exitCode, finalStatus.StdOut, finalStatus.StdErr),
            DiagnosticCheckIds.IntegrityDismScanHealth =>
                DiagnosticOutputClassifier.ClassifyDismHealthCheck(isDeepScan: true, exitCode, finalStatus.StdOut, finalStatus.StdErr),
            DiagnosticCheckIds.IntegrityDismAnalyzeStore =>
                DiagnosticOutputClassifier.ClassifyDismAnalyzeComponentStore(exitCode, finalStatus.StdOut, finalStatus.StdErr),
            _ => new ClassifiedDiagnosticOutput(DiagnosticCheckStatus.Inconclusive, "Unclassified diagnostic output.", Array.Empty<DiagnosticFinding>())
        };

        return CreateSimpleResult(
            runGroupId, def, classified.Status, started, completedAt,
            usedElevation: true, exitCode: exitCode, dataSource: dataSource,
            summary: classified.Summary,
            findings: classified.Findings,
            rawOutput: combinedOutput,
            durationMsOverride: sw.ElapsedMilliseconds);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private void RecordCheckResult(DiagnosticCheckResult result)
    {
        lock (_stateLock)
        {
            _latestByCheckId[result.CheckId] = result;
            _recentResults.Insert(0, result);
            if (_recentResults.Count > MaxStoredRecentResults)
            {
                _recentResults.RemoveRange(MaxStoredRecentResults, _recentResults.Count - MaxStoredRecentResults);
            }
        }

        try
        {
            if (_persistenceStore is not null)
            {
                PersistenceWriteResult writeRes = _persistenceStore.TryRecordDiagnosticResult(result);
                if (!writeRes.Succeeded)
                {
                    Trace.TraceWarning($"[VERGIL] Diagnostic result persistence rejected/failed for '{result.CheckId}': {writeRes.Error}");
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[VERGIL] Diagnostic result persistence threw for '{result.CheckId}': {ex.Message}");
        }

        ActivitySeverity severity = result.Status switch
        {
            DiagnosticCheckStatus.Failed => ActivitySeverity.Critical,
            DiagnosticCheckStatus.FindingsDetected => ActivitySeverity.Warning,
            DiagnosticCheckStatus.Inconclusive => ActivitySeverity.Warning,
            _ => ActivitySeverity.Info
        };

        ActivityResult actResult = result.Status switch
        {
            DiagnosticCheckStatus.Passed => ActivityResult.Success,
            DiagnosticCheckStatus.FindingsDetected => ActivityResult.Warning,
            DiagnosticCheckStatus.Inconclusive => ActivityResult.Warning,
            DiagnosticCheckStatus.Failed => ActivityResult.Failed,
            DiagnosticCheckStatus.Cancelled => ActivityResult.Info,
            DiagnosticCheckStatus.Unavailable => ActivityResult.Info,
            _ => ActivityResult.Info
        };

        string eventType = result.Status switch
        {
            DiagnosticCheckStatus.Failed => "diagnostics:failed",
            DiagnosticCheckStatus.Cancelled => "diagnostics:cancelled",
            _ => "diagnostics:completed"
        };

        RecordActivity(
            ActivityCategory.Diagnostics,
            severity,
            eventType,
            $"{result.DisplayName}: {result.Status}",
            result.Summary,
            actResult,
            $"CheckId={result.CheckId}; DurationMs={result.DurationMs}; Elevated={result.UsedElevation}; ExitCode={result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}");
    }

    private void UpdateProgress(DiagnosticCheckDefinition activeDef, int completedCount, int totalCount, string message)
    {
        lock (_stateLock)
        {
            _progress = _progress with
            {
                ActiveCheckId = activeDef.CheckId,
                ActiveCheckName = activeDef.DisplayName,
                ActiveCheckIsServicing = activeDef.IsServicingOperation,
                CompletedCount = completedCount,
                TotalCount = totalCount,
                StatusMessage = message
            };
        }
    }

    private void HydrateFromPersistence()
    {
        if (_persistenceStore is null) return;
        try
        {
            IReadOnlyList<DiagnosticCheckResult> persisted = _persistenceStore.QueryRecentDiagnosticResults(MaxStoredRecentResults);
            lock (_stateLock)
            {
                _recentResults.Clear();
                _latestByCheckId.Clear();
                foreach (DiagnosticCheckResult item in persisted)
                {
                    _recentResults.Add(item);
                    if (!_latestByCheckId.ContainsKey(item.CheckId))
                    {
                        _latestByCheckId[item.CheckId] = item;
                    }
                    if (_latestBatteryReportPath is null
                        && item.CheckId == DiagnosticCheckIds.PowerBatteryReport
                        && !string.IsNullOrWhiteSpace(item.ReportFilePath)
                        && File.Exists(item.ReportFilePath))
                    {
                        _latestBatteryReportPath = item.ReportFilePath;
                    }
                }
            }
        }
        catch
        {
            // Non-fatal: start with empty in-memory diagnostic history.
        }
    }

    private static DiagnosticCheckResult CreateSimpleResult(
        string runGroupId,
        DiagnosticCheckDefinition def,
        DiagnosticCheckStatus status,
        DateTimeOffset started,
        DateTimeOffset completed,
        bool usedElevation,
        int? exitCode,
        string dataSource,
        string summary,
        IReadOnlyList<DiagnosticFinding> findings,
        string? rawOutput = null,
        string? reportFilePath = null,
        long? durationMsOverride = null)
    {
        string? excerpt = null;
        if (!string.IsNullOrWhiteSpace(rawOutput))
        {
            string normalized = DiagnosticOutputClassifier.NormalizeConsoleOutput(rawOutput);
            excerpt = DiagnosticOutputClassifier.TruncatePreservingHeadAndTail(normalized, MaxRawOutputExcerptChars);
        }

        long durationMs = durationMsOverride ?? Math.Max(0L, (long)(completed - started).TotalMilliseconds);
        return new DiagnosticCheckResult(
            Id: 0,
            RunGroupId: runGroupId,
            CheckId: def.CheckId,
            Domain: def.Domain,
            DisplayName: def.DisplayName,
            Status: status,
            StartedAtUtc: started,
            CompletedAtUtc: completed,
            DurationMs: durationMs,
            UsedElevation: usedElevation,
            ExitCode: exitCode,
            DataSource: dataSource,
            Summary: summary,
            Findings: findings,
            RawOutputExcerpt: excerpt,
            ReportFilePath: reportFilePath);
    }

    private static Dictionary<string, string> ReadStartupApprovedMap(RegistryHive hive, RegistryView view, string subKeyPath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? key = baseKey.OpenSubKey(subKeyPath, writable: false);
            if (key is null) return map;

            foreach (string valueName in key.GetValueNames())
            {
                if (key.GetValue(valueName) is byte[] data && data.Length >= 1)
                {
                    // Windows StartupApproved: 0x02 or 0x06 = Enabled; 0x03 or 0x07 (odd bit 0) = Disabled.
                    bool disabled = (data[0] & 0x01) != 0;
                    map[valueName] = disabled ? "Disabled" : "Enabled";
                }
            }
        }
        catch { }
        return map;
    }

    private static void ReadRunKey(
        RegistryHive hive,
        RegistryView view,
        string subKeyPath,
        string locationLabel,
        Dictionary<string, string>? approvedMap,
        List<(string Name, string Location, string State, string Command)> target)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? key = baseKey.OpenSubKey(subKeyPath, writable: false);
            if (key is null) return;

            foreach (string name in key.GetValueNames())
            {
                string command = key.GetValue(name)?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(command)) continue;
                string state = approvedMap is not null && approvedMap.TryGetValue(name, out string? s) ? s : "Enabled";
                target.Add((name, locationLabel, state, command));
            }
        }
        catch { }
    }

    private static void ReadStartupFolder(
        string folderPath,
        string locationLabel,
        Dictionary<string, string> approvedMap,
        List<(string Name, string Location, string State, string Command)> target)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        try
        {
            foreach (string file in Directory.EnumerateFiles(folderPath))
            {
                string fileName = Path.GetFileName(file);
                if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                string state = approvedMap.TryGetValue(fileName, out string? s) ? s : "Enabled";
                target.Add((fileName, locationLabel, state, file));
            }
        }
        catch { }
    }

    private static bool IsUnexpectedShutdownEvent(string provider, int eventId) =>
        (provider.Equals("Microsoft-Windows-Kernel-Power", StringComparison.OrdinalIgnoreCase) && eventId == 41)
        || (provider.Equals("EventLog", StringComparison.OrdinalIgnoreCase) && eventId == 6008)
        || (provider.Equals("BugCheck", StringComparison.OrdinalIgnoreCase) && eventId == 1001)
        || (provider.Equals("Microsoft-Windows-WER-SystemErrorReporting", StringComparison.OrdinalIgnoreCase) && eventId == 1001);

    private static bool IsHardwareOrStorageErrorProvider(string provider) =>
        provider.Equals("Microsoft-Windows-WHEA-Logger", StringComparison.OrdinalIgnoreCase)
        || provider.Equals("disk", StringComparison.OrdinalIgnoreCase)
        || provider.Equals("nvme", StringComparison.OrdinalIgnoreCase)
        || provider.Equals("stornvme", StringComparison.OrdinalIgnoreCase)
        || provider.Equals("storahci", StringComparison.OrdinalIgnoreCase)
        || provider.Equals("Ntfs", StringComparison.OrdinalIgnoreCase)
        || provider.Equals("volmgr", StringComparison.OrdinalIgnoreCase)
        || provider.Equals("partmgr", StringComparison.OrdinalIgnoreCase);

    private static string? SafeFormatEventDescription(EventRecord rec)
    {
        try
        {
            return rec.FormatDescription();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsExistingFixedDrive(string normalizedDrive)
    {
        try
        {
            var di = new DriveInfo(normalizedDrive + "\\");
            return di.IsReady && di.DriveType == DriveType.Fixed;
        }
        catch
        {
            return false;
        }
    }

    private static string CombineOutput(string stdout, string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return stdout;
        if (string.IsNullOrWhiteSpace(stdout)) return stderr;
        return stdout.TrimEnd() + "\n" + stderr.TrimStart();
    }

    private static string TruncateSingleLine(string text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string oneLine = string.Join(" ", text.Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries));
        return oneLine.Length <= maxChars ? oneLine : oneLine[..maxChars] + "...";
    }

    private void PruneOldBatteryReports()
    {
        try
        {
            var files = new DirectoryInfo(_reportsDirectory)
                .GetFiles("battery-report-*.html")
                .OrderByDescending(f => f.CreationTimeUtc)
                .Skip(MaxRetainedBatteryReports)
                .ToList();
            foreach (FileInfo f in files)
            {
                try { f.Delete(); } catch { }
            }
        }
        catch { }
    }

    private void RecordActivity(
        ActivityCategory category,
        ActivitySeverity severity,
        string eventType,
        string title,
        string description,
        ActivityResult result,
        string? details = null)
    {
        try
        {
            _activitySink?.RecordEvent(new ActivityEventCreateRequest(
                category, severity, eventType, title, description, result, details));
        }
        catch { }
    }

    private static DiagnosticRunProgress IdleProgress() => new(
        IsRunning: false,
        ActiveRunGroupId: null,
        ActiveCheckId: null,
        ActiveCheckName: null,
        ActiveCheckIsServicing: false,
        CancellationRequested: false,
        CompletedCount: 0,
        TotalCount: 0,
        StatusMessage: "Ready. Select diagnostic checks to run.",
        StartedAtUtc: null);

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            cts = _activeRunCts;
            _activeRunCts = null;
        }

        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
    }
}
