using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vergil.Core.Contracts;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Security;

namespace Vergil.Infrastructure.Privilege;

public enum ElevatedLaunchOutcome
{
    Started,
    DeniedByUser,
    Failed
}

public sealed record ElevatedLaunchResult(
    ElevatedLaunchOutcome Outcome,
    Process? Process,
    string? ErrorMessage = null);

public interface IElevatedProcessLauncher
{
    ElevatedLaunchResult LaunchElevated(string executablePath, string arguments);
}

internal sealed class WindowsUacProcessLauncher : IElevatedProcessLauncher
{
    private const int ErrorCancelled = 1223;

    public ElevatedLaunchResult LaunchElevated(string executablePath, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = arguments,
                WorkingDirectory = Path.GetDirectoryName(executablePath) ?? Environment.SystemDirectory,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            Process? proc = Process.Start(psi);
            if (proc is null)
            {
                return new ElevatedLaunchResult(ElevatedLaunchOutcome.Failed, null, "Windows did not return a handle for Vergil.Elevated.");
            }

            return new ElevatedLaunchResult(ElevatedLaunchOutcome.Started, proc);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return new ElevatedLaunchResult(ElevatedLaunchOutcome.DeniedByUser, null, "UAC elevation was canceled by the user.");
        }
        catch (Exception ex)
        {
            return new ElevatedLaunchResult(ElevatedLaunchOutcome.Failed, null, ex.Message);
        }
    }
}

/// <summary>
/// Standard-user coordinator for Standard vs. Advanced Monitoring modes and authenticated IPC
/// with the isolated Vergil.Elevated helper process.
/// Defaults strictly to Standard Monitoring and falls back cleanly whenever elevation is denied,
/// blocked by untrusted deployment location, or disconnected.
/// </summary>
public sealed class ElevatedHelperClient : IMonitoringModeController, IElevatedDiagnosticsClient
{
    private static readonly JsonSerializerOptions SerializerOptions = PrivilegedJson.SerializerOptions;

    private static readonly JsonSerializerOptions DeserializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _sync = new();
    private readonly string _helperExecutablePath;
    private readonly ITrustedDeploymentPolicy _deploymentPolicy;
    private readonly ILaunchEnvironmentPolicy _environmentPolicy;
    private readonly IElevatedProcessLauncher _launcher;
    private readonly IActivityEventSink? _activitySink;

    private MonitoringMode _activeMode = MonitoringMode.Standard;
    private MonitoringMode _requestedMode = MonitoringMode.Standard;
    private bool _activeGpuPollingOptIn;
    private ElevationState _elevationState = ElevationState.Inactive;
    private string _statusMessage = "Standard Monitoring active (read-only Windows user-mode APIs).";
    private string? _pipeName;
    private string? _sessionToken;
    private Process? _helperProcess;
    private bool _disposed;

    public ElevatedHelperClient(
        string? helperExecutablePath = null,
        ITrustedDeploymentPolicy? deploymentPolicy = null,
        IElevatedProcessLauncher? launcher = null,
        ILaunchEnvironmentPolicy? environmentPolicy = null,
        IActivityEventSink? activitySink = null)
    {
        _helperExecutablePath = helperExecutablePath
            ?? TrustedDeploymentValidator.ResolveDefaultHelperPath();
        _deploymentPolicy = deploymentPolicy ?? new TrustedDeploymentValidator();
        _environmentPolicy = environmentPolicy
            ?? (_deploymentPolicy as ILaunchEnvironmentPolicy ?? new TrustedDeploymentValidator());
        _launcher = launcher ?? new WindowsUacProcessLauncher();
        _activitySink = activitySink;
    }

    public MonitoringModeStatus GetStatus()
    {
        lock (_sync)
        {
            return BuildStatusLocked();
        }
    }

    public MonitoringModeStatus SetMode(MonitoringModeChangeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            bool wasAdvanced = _activeMode == MonitoringMode.Advanced;
            bool previousGpuOptIn = _activeGpuPollingOptIn;
            _requestedMode = request.Mode;
            _activeGpuPollingOptIn = request.Mode == MonitoringMode.Advanced && request.AllowActiveGpuPolling;

            if (request.Mode == MonitoringMode.Standard)
            {
                ShutdownHelperLocked();
                _activeMode = MonitoringMode.Standard;
                _elevationState = ElevationState.Inactive;
                _statusMessage = "Standard Monitoring active (read-only Windows user-mode APIs).";
                if (wasAdvanced)
                {
                    RecordActivity(ActivityCategory.Monitoring, ActivitySeverity.Info, "monitoring:modeChanged",
                        "Switched to Standard Monitoring",
                        "Elevated helper shut down cleanly; standard-user Windows API monitoring is active.",
                        ActivityResult.Success);
                }
                return BuildStatusLocked();
            }

            // Requested Advanced Monitoring:
            // 1. If elevated helper is already running and responsive, simply update active GPU opt-in.
            if (IsHelperRunningLocked() && TrySendRequestLocked(PrivilegedOperations.Ping, false, false, out _))
            {
                _activeMode = MonitoringMode.Advanced;
                _elevationState = ElevationState.Connected;
                _statusMessage = _activeGpuPollingOptIn
                    ? "Advanced Monitoring active (elevated helper connected; opt-in active GPU polling enabled)."
                    : "Advanced Monitoring active (elevated helper connected; passive GPU mode preserved).";
                if (previousGpuOptIn != _activeGpuPollingOptIn)
                {
                    RecordActivity(ActivityCategory.Monitoring, ActivitySeverity.Info, "monitoring:modeChanged",
                        _activeGpuPollingOptIn ? "Enabled opt-in active GPU vendor polling" : "Disabled active GPU vendor polling",
                        _statusMessage,
                        ActivityResult.Success);
                }
                return BuildStatusLocked();
            }

            if (!LaunchAndConnectHelperLocked("Advanced Monitoring", out ElevationState failureState, out string failureReason))
            {
                _activeMode = MonitoringMode.Standard;
                _elevationState = failureState;
                _statusMessage = failureReason;
                return BuildStatusLocked();
            }

            _activeMode = MonitoringMode.Advanced;
            _elevationState = ElevationState.Connected;
            _statusMessage = _activeGpuPollingOptIn
                ? "Advanced Monitoring active (elevated helper connected; opt-in active GPU polling enabled)."
                : "Advanced Monitoring active (elevated helper connected; passive GPU mode preserved).";

            RecordActivity(ActivityCategory.Monitoring, ActivitySeverity.Info, "elevation:connected",
                "Advanced Monitoring connected",
                _statusMessage,
                ActivityResult.Success);

            return BuildStatusLocked();
        }
    }

    public bool IsElevatedHelperConnected
    {
        get
        {
            lock (_sync)
            {
                return !_disposed && IsHelperRunningLocked();
            }
        }
    }

    public bool EnsureElevatedForDiagnostics(out string? failureReason)
    {
        failureReason = null;
        lock (_sync)
        {
            if (_disposed)
            {
                failureReason = "Elevated helper client has been disposed.";
                return false;
            }

            if (IsHelperRunningLocked() && TrySendRequestLocked(PrivilegedOperations.Ping, false, false, out _))
            {
                return true;
            }

            if (!LaunchAndConnectHelperLocked("Windows Diagnostics", out ElevationState failureState, out string reason))
            {
                if (_activeMode != MonitoringMode.Advanced)
                {
                    _elevationState = failureState;
                }
                failureReason = reason;
                return false;
            }

            _elevationState = ElevationState.Connected;
            RecordActivity(ActivityCategory.Diagnostics, ActivitySeverity.Info, "elevation:connected",
                "Elevated helper connected for Windows Diagnostics",
                "Authenticated Vergil.Elevated session established for read-only administrative diagnostics.",
                ActivityResult.Success);
            return true;
        }
    }

    public bool TryStartDiagnosticJob(
        string operation,
        string? volumeLetter,
        out ElevatedDiagnosticJobStartPayload? payload,
        out string? error)
    {
        payload = null;
        error = null;
        lock (_sync)
        {
            if (_disposed || !IsHelperRunningLocked())
            {
                error = "Vergil.Elevated helper is not connected.";
                return false;
            }

            if (!TrySendRequestLocked(
                    operation,
                    allowActiveGpuPolling: false,
                    includeMotherboardFans: false,
                    out PrivilegedResponse? resp,
                    out string? stage,
                    volumeLetter: volumeLetter))
            {
                error = stage ?? "Failed to communicate with Vergil.Elevated.";
                return false;
            }

            if (resp is null || !resp.Ok || string.IsNullOrWhiteSpace(resp.PayloadJson))
            {
                error = resp?.Error ?? "Vergil.Elevated rejected the diagnostic request.";
                return false;
            }

            try
            {
                payload = JsonSerializer.Deserialize<ElevatedDiagnosticJobStartPayload>(resp.PayloadJson, DeserializerOptions);
                if (payload is null)
                {
                    error = "Failed to parse diagnostic job start response.";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = $"Failed to parse diagnostic job start response: {ex.Message}";
                return false;
            }
        }
    }

    public bool TryPollDiagnosticJob(
        string jobId,
        out ElevatedDiagnosticJobStatusPayload? payload,
        out string? error)
    {
        payload = null;
        error = null;
        lock (_sync)
        {
            if (_disposed || !IsHelperRunningLocked())
            {
                error = "Vergil.Elevated helper disconnected while diagnostic job was running.";
                return false;
            }

            if (!TrySendRequestLocked(
                    PrivilegedOperations.DiagPollJob,
                    allowActiveGpuPolling: false,
                    includeMotherboardFans: false,
                    out PrivilegedResponse? resp,
                    out string? stage,
                    jobId: jobId))
            {
                error = stage ?? "Failed to poll diagnostic job status.";
                return false;
            }

            if (resp is null || !resp.Ok || string.IsNullOrWhiteSpace(resp.PayloadJson))
            {
                error = resp?.Error ?? "Vergil.Elevated rejected the diagnostic poll request.";
                return false;
            }

            try
            {
                payload = JsonSerializer.Deserialize<ElevatedDiagnosticJobStatusPayload>(resp.PayloadJson, DeserializerOptions);
                if (payload is null)
                {
                    error = "Failed to parse diagnostic job status response.";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = $"Failed to parse diagnostic job status response: {ex.Message}";
                return false;
            }
        }
    }

    public bool TryCancelDiagnosticJob(
        string jobId,
        out ElevatedDiagnosticCancelPayload? payload,
        out string? error)
    {
        payload = null;
        error = null;
        lock (_sync)
        {
            if (_disposed || !IsHelperRunningLocked())
            {
                error = "Vergil.Elevated helper is not connected.";
                return false;
            }

            if (!TrySendRequestLocked(
                    PrivilegedOperations.DiagCancelJob,
                    allowActiveGpuPolling: false,
                    includeMotherboardFans: false,
                    out PrivilegedResponse? resp,
                    out string? stage,
                    jobId: jobId))
            {
                error = stage ?? "Failed to send diagnostic cancellation request.";
                return false;
            }

            if (resp is null || !resp.Ok || string.IsNullOrWhiteSpace(resp.PayloadJson))
            {
                error = resp?.Error ?? "Vergil.Elevated rejected the cancellation request.";
                return false;
            }

            try
            {
                payload = JsonSerializer.Deserialize<ElevatedDiagnosticCancelPayload>(resp.PayloadJson, DeserializerOptions);
                if (payload is null)
                {
                    error = "Failed to parse diagnostic cancellation response.";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = $"Failed to parse diagnostic cancellation response: {ex.Message}";
                return false;
            }
        }
    }

    private bool LaunchAndConnectHelperLocked(string purposeLabel, out ElevationState failureState, out string failureReason)
    {
        // 1. Enforce trusted read-only deployment location before ever invoking UAC.
        TrustedDeploymentCheckResult trustCheck = _deploymentPolicy.ValidateElevatedExecutable(_helperExecutablePath);
        if (!trustCheck.IsTrusted || string.IsNullOrWhiteSpace(trustCheck.ResolvedExecutablePath))
        {
            ShutdownHelperLocked();
            failureState = ElevationState.BlockedUntrustedLocation;
            failureReason = trustCheck.Reason;
            RecordActivity(ActivityCategory.Security, ActivitySeverity.Warning, "elevation:blocked",
                "Elevation blocked by trusted deployment policy",
                trustCheck.Reason,
                ActivityResult.Denied);
            return false;
        }

        // 2. Verify neither the current process environment nor HKCU\Environment contains pre-Main CLR/loader overrides.
        LaunchEnvironmentCheckResult envCheck = _environmentPolicy.ValidateLaunchEnvironment();
        if (!envCheck.IsSafe)
        {
            ShutdownHelperLocked();
            failureState = ElevationState.Error;
            failureReason = envCheck.Reason;
            RecordActivity(ActivityCategory.Security, ActivitySeverity.Warning, "elevation:blocked",
                "Elevation blocked by launch environment guard",
                envCheck.Reason,
                ActivityResult.Denied);
            return false;
        }

        // 3. Generate per-session 256-bit random token stored in an owner-only NTFS file (never passed on CLI).
        string pipeName = $"vergil-elevated-{Guid.NewGuid():N}";
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string callerSid = WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
        int callerPid = Environment.ProcessId;

        string? tokenFile;
        try
        {
            tokenFile = WriteProtectedSessionTokenFile(token);
        }
        catch (Exception ex)
        {
            failureState = ElevationState.Error;
            failureReason = $"Unable to create protected IPC authentication token: {ex.Message}";
            RecordActivity(ActivityCategory.Security, ActivitySeverity.Critical, "elevation:failed",
                "Elevated session setup failed",
                "Unable to create owner-only IPC authentication token file.",
                ActivityResult.Failed, ex.Message);
            return false;
        }

        _elevationState = ElevationState.PendingUac;
        RecordActivity(ActivityCategory.Security, ActivitySeverity.Info, "elevation:requested",
            $"{purposeLabel} UAC elevation requested",
            $"Requesting controlled administrative elevation via Vergil.Launcher for {purposeLabel}.",
            ActivityResult.Info);

        string args = $"--pipe \"{pipeName}\" --caller-pid {callerPid} --caller-sid \"{callerSid}\" --token-file \"{tokenFile}\"";
        ElevatedLaunchResult launch = _launcher.LaunchElevated(trustCheck.ResolvedExecutablePath, args);

        if (launch.Outcome == ElevatedLaunchOutcome.DeniedByUser)
        {
            TryDeleteFile(tokenFile);
            failureState = ElevationState.DeniedByUser;
            failureReason = "Elevation was declined in UAC. Standard Monitoring remains active.";
            RecordActivity(ActivityCategory.Security, ActivitySeverity.Info, "elevation:denied",
                "UAC elevation declined by user",
                $"User declined the UAC prompt for {purposeLabel}.",
                ActivityResult.Denied);
            return false;
        }

        if (launch.Outcome != ElevatedLaunchOutcome.Started || launch.Process is null)
        {
            TryDeleteFile(tokenFile);
            failureState = ElevationState.Unavailable;
            failureReason = $"Unable to launch Vergil.Launcher ({launch.ErrorMessage ?? "unknown error"}).";
            RecordActivity(ActivityCategory.Security, ActivitySeverity.Warning, "elevation:failed",
                "Failed to start Vergil.Launcher",
                failureReason,
                ActivityResult.Failed);
            return false;
        }

        _helperProcess = launch.Process;
        _pipeName = pipeName;
        _sessionToken = token;

        // 4. Verify pipe handshake with timeout and concise secret-free stage diagnostics.
        if (!WaitForHelperHandshakeLocked(TimeSpan.FromSeconds(8), out string handshakeDiagnostic))
        {
            TryDeleteFile(tokenFile);
            ShutdownHelperLocked();
            failureState = ElevationState.Error;
            failureReason = $"Authenticated IPC handshake failed ({handshakeDiagnostic}).";
            RecordActivity(ActivityCategory.Security, ActivitySeverity.Critical, "elevation:failed",
                "Elevated IPC handshake failed",
                failureReason,
                ActivityResult.Failed);
            return false;
        }

        failureState = ElevationState.Connected;
        failureReason = string.Empty;
        return true;
    }

    public AdvancedSensorSnapshotPayload? TrySampleAdvancedSensors()
    {
        lock (_sync)
        {
            if (_disposed || _activeMode != MonitoringMode.Advanced || !IsHelperRunningLocked())
            {
                return null;
            }

            if (!TrySendRequestLocked(
                    PrivilegedOperations.SampleAdvancedSensors,
                    allowActiveGpuPolling: _activeGpuPollingOptIn,
                    includeMotherboardFans: true,
                    out PrivilegedResponse? resp)
                || resp is null || !resp.Ok || string.IsNullOrWhiteSpace(resp.PayloadJson))
            {
                if (!IsHelperRunningLocked())
                {
                    _activeMode = MonitoringMode.Standard;
                    _elevationState = ElevationState.Unavailable;
                    _statusMessage = "Vergil.Elevated disconnected. Reverted to Standard Monitoring.";
                    RecordActivity(ActivityCategory.Monitoring, ActivitySeverity.Warning, "elevation:disconnected",
                        "Elevated helper disconnected",
                        _statusMessage,
                        ActivityResult.Warning);
                }
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize<AdvancedSensorSnapshotPayload>(resp.PayloadJson, DeserializerOptions);
            }
            catch
            {
                return null;
            }
        }
    }

    public DefenderStatus? TryQueryElevatedDefenderStatus()
    {
        lock (_sync)
        {
            if (_disposed || _activeMode != MonitoringMode.Advanced || !IsHelperRunningLocked())
            {
                return null;
            }

            if (!TrySendRequestLocked(PrivilegedOperations.GetDefenderStatus, false, false, out PrivilegedResponse? resp)
                || resp is null || !resp.Ok || string.IsNullOrWhiteSpace(resp.PayloadJson))
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize<DefenderStatus>(resp.PayloadJson, DeserializerOptions);
            }
            catch
            {
                return null;
            }
        }
    }

    private MonitoringModeStatus BuildStatusLocked()
    {
        TrustedDeploymentCheckResult trust = _deploymentPolicy.ValidateElevatedExecutable(_helperExecutablePath);
        var (pawnInstalled, pawnVersion) = TrustedDeploymentValidator.ProbePawnIoRegistryReadOnly();
        bool running = IsHelperRunningLocked();

        if (!running && _activeMode == MonitoringMode.Advanced)
        {
            _activeMode = MonitoringMode.Standard;
            _elevationState = ElevationState.Unavailable;
            _statusMessage = "Vergil.Elevated stopped unexpectedly. Reverted to Standard Monitoring.";
        }

        var missing = new List<string>();
        if (!trust.IsTrusted)
        {
            missing.Add($"Trusted deployment required: deploy Vergil.Launcher.exe and Vergil.Elevated.exe to '{TrustedDeploymentValidator.RecommendedInstallDir}'.");
        }
        LaunchEnvironmentCheckResult env = _environmentPolicy.ValidateLaunchEnvironment();
        if (!env.IsSafe)
        {
            missing.Add(env.Reason);
        }
        if (!pawnInstalled)
        {
            missing.Add("PawnIO signed driver not installed: required for CPU package temperature/power and motherboard fan RPM (official release: github.com/namazso/PawnIO.Setup/releases — never auto-installed).");
        }

        return new MonitoringModeStatus(
            ActiveMode: _activeMode,
            RequestedMode: _requestedMode,
            ActiveGpuPollingOptIn: _activeGpuPollingOptIn,
            ElevationState: _elevationState,
            IsElevatedHelperRunning: running,
            IsTrustedDeploymentLocation: trust.IsTrusted,
            IsPawnIoInstalled: pawnInstalled,
            PawnIoVersion: pawnVersion,
            StatusMessage: _statusMessage,
            MissingPrerequisites: missing,
            TrustedLocationGuidance: trust.IsTrusted ? null : trust.Reason);
    }

    private bool WaitForHelperHandshakeLocked(TimeSpan timeout, out string diagnostic)
    {
        diagnostic = "pipe-connect: named pipe timed out waiting for Vergil.Elevated";
        var sw = Stopwatch.StartNew();

        while (sw.Elapsed < timeout)
        {
            if (!IsHelperRunningLocked())
            {
                diagnostic = DescribePrematureExitLocked();
                return false;
            }

            if (TrySendRequestLocked(
                    PrivilegedOperations.Ping,
                    allowActiveGpuPolling: false,
                    includeMotherboardFans: false,
                    out PrivilegedResponse? resp,
                    out string? transportStage))
            {
                if (resp?.Ok == true)
                {
                    diagnostic = "ok";
                    return true;
                }

                // Server explicitly rejected the handshake request (auth, PID, or validation failure) — fail fast.
                diagnostic = $"ipc-auth: {resp?.Error ?? "handshake rejected by Vergil.Elevated"}";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(transportStage))
            {
                diagnostic = transportStage;
            }

            Thread.Sleep(100);
        }

        return false;
    }

    private string DescribePrematureExitLocked()
    {
        try
        {
            if (_helperProcess is not null && _helperProcess.HasExited)
            {
                int code = _helperProcess.ExitCode;
                string detail = code switch
                {
                    2 => "worker not elevated",
                    3 => "worker argument parsing failed",
                    4 => "invalid caller SID",
                    5 => "token file validation failed",
                    6 => "token file read/delete failed",
                    7 => "invalid token format",
                    10 => "DLL search path hardening failed",
                    11 => "worker outside protected Program Files",
                    12 => "parent launcher verification failed",
                    13 => "sanitized environment check failed",
                    14 => "worker initial handshake timeout",
                    100 => "launcher DLL search hardening failed",
                    101 => "launcher not elevated",
                    102 => "launcher Program Files resolution failed",
                    103 => "launcher executable path resolution failed",
                    104 => "launcher protected deployment/ACL verification failed",
                    105 => "launcher command-line parsing failed",
                    106 => "launcher argument validation failed",
                    107 => "launcher token-file path/reparse check failed",
                    108 => "launcher system directory resolution failed",
                    109 => "launcher CreateProcessW failed",
                    _ => "unexpected helper exit"
                };
                return $"process-exit: exit code {code} ({detail})";
            }
        }
        catch
        {
            // Exit code unavailable.
        }
        return "process-exit: helper exited before handshake completed";
    }

    private bool TrySendRequestLocked(
        string operation,
        bool allowActiveGpuPolling,
        bool includeMotherboardFans,
        out PrivilegedResponse? response) =>
        TrySendRequestLocked(operation, allowActiveGpuPolling, includeMotherboardFans, out response, out _);

    private bool TrySendRequestLocked(
        string operation,
        bool allowActiveGpuPolling,
        bool includeMotherboardFans,
        out PrivilegedResponse? response,
        out string? failureStage,
        string? volumeLetter = null,
        string? jobId = null)
    {
        response = null;
        failureStage = null;

        if (string.IsNullOrWhiteSpace(_pipeName) || string.IsNullOrWhiteSpace(_sessionToken))
        {
            failureStage = "ipc-setup: pipe or session state not initialized";
            return false;
        }

        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.None);
            try
            {
                client.Connect(timeout: 1000);
            }
            catch (TimeoutException)
            {
                failureStage = "pipe-connect: timed out waiting for Vergil.Elevated pipe server";
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                failureStage = "pipe-connect: access denied opening Vergil.Elevated named pipe";
                return false;
            }

            var req = new PrivilegedRequest(
                Operation: operation,
                RequestId: Guid.NewGuid().ToString("N"),
                AuthToken: _sessionToken,
                AllowActiveGpuPolling: allowActiveGpuPolling,
                IncludeMotherboardFans: includeMotherboardFans,
                VolumeLetter: volumeLetter,
                JobId: jobId);

            string reqJson = JsonSerializer.Serialize(req, SerializerOptions);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, false, 4096, leaveOpen: true);

            writer.WriteLine(reqJson);
            string? respLine = reader.ReadLine();
            if (string.IsNullOrWhiteSpace(respLine))
            {
                failureStage = "ipc-protocol: Vergil.Elevated closed pipe without sending a response";
                return false;
            }

            response = JsonSerializer.Deserialize<PrivilegedResponse>(respLine, DeserializerOptions);
            if (response is null)
            {
                failureStage = "ipc-protocol: failed to deserialize IPC response";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            failureStage = $"ipc-protocol: {ex.GetType().Name}";
            return false;
        }
    }

    private bool IsHelperRunningLocked()
    {
        try
        {
            return _helperProcess is not null && !_helperProcess.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private void ShutdownHelperLocked()
    {
        if (IsHelperRunningLocked())
        {
            try
            {
                _ = TrySendRequestLocked(PrivilegedOperations.Shutdown, false, false, out _);
                _helperProcess?.WaitForExit(2500);
            }
            catch
            {
                // Ignore shutdown race.
            }
        }

        try { _helperProcess?.Dispose(); } catch { }
        _helperProcess = null;
        _pipeName = null;
        _sessionToken = null;
    }

    private static string WriteProtectedSessionTokenFile(string token)
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VERGIL",
            "ipc");
        Directory.CreateDirectory(dir);

        string path = Path.Combine(dir, $"token-{Guid.NewGuid():N}.tmp");
        File.WriteAllText(path, token, new UTF8Encoding(false));

        // Lock NTFS ACL strictly to current user, Administrators, and LocalSystem.
        var fileInfo = new FileInfo(path);
        var fs = new FileSecurity();
        fs.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        SecurityIdentifier? userSid = WindowsIdentity.GetCurrent().User;
        if (userSid is not null)
        {
            fs.AddAccessRule(new FileSystemAccessRule(userSid, FileSystemRights.FullControl, AccessControlType.Allow));
        }
        fs.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        fs.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        fileInfo.SetAccessControl(fs);

        return path;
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
        catch
        {
            // Never let activity logging impact elevation control flow.
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            ShutdownHelperLocked();
        }
    }
}
