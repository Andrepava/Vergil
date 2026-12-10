using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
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
                return new ElevatedLaunchResult(ElevatedLaunchOutcome.Failed, null, "Windows did not return a handle for Vergil.Launcher.");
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
/// Standard-user coordinator for Standard vs. Advanced Monitoring modes and mutually authenticated,
/// scope-bounded IPC with the isolated Vergil.Elevated helper process (V-04, V-13, V-14).
///
/// Security guarantees:
/// - Defaults strictly to Standard Monitoring and falls back cleanly on denied elevation or untrusted path.
/// - Read-only monitoring and read-only diagnostics use ElevatedSessionScope.ReadOnlyMonitoringAndDiagnostics.
/// - Mutating Windows servicing operations launch dedicated single-operation-scoped sessions (never reusing
///   the read-only monitoring/diagnostics helper).
/// - Bootstrap tokens are created atomically with owner-only DACLs and cleaned up exclusively by the
///   standard-user desktop using handle-bound identity verification.
/// - All pipe I/O uses bounded framing, early server identity verification, mutual HMAC proofs, and
///   cancellation-aware deadlines so Dispose() / shutdown never deadlocks on a stalled peer.
/// </summary>
public sealed class ElevatedHelperClient : IMonitoringModeController, IElevatedDiagnosticsClient
{
    private static readonly JsonSerializerOptions DeserializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _sync = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly string _helperExecutablePath;
    private readonly ITrustedDeploymentPolicy _deploymentPolicy;
    private readonly ILaunchEnvironmentPolicy _environmentPolicy;
    private readonly IElevatedProcessLauncher _launcher;
    private readonly IBootstrapTokenStore _tokenStore;
    private readonly IPipeServerIdentityVerifier _serverIdentityVerifier;
    private readonly IActivityEventSink? _activitySink;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _writeTimeout;
    private readonly TimeSpan _readTimeout;

    private MonitoringMode _activeMode = MonitoringMode.Standard;
    private MonitoringMode _requestedMode = MonitoringMode.Standard;
    private bool _activeGpuPollingOptIn;
    private ElevationState _elevationState = ElevationState.Inactive;
    private string _statusMessage = "Standard Monitoring active (read-only Windows user-mode APIs).";
    private string? _pipeName;
    private string? _sessionToken;
    private int? _pinnedServerPid;
    private Process? _helperProcess;
    private volatile bool _disposed;

    public ElevatedHelperClient(
        string? helperExecutablePath = null,
        ITrustedDeploymentPolicy? deploymentPolicy = null,
        IElevatedProcessLauncher? launcher = null,
        ILaunchEnvironmentPolicy? environmentPolicy = null,
        IActivityEventSink? activitySink = null,
        IBootstrapTokenStore? tokenStore = null,
        IPipeServerIdentityVerifier? serverIdentityVerifier = null,
        TimeSpan? connectTimeout = null,
        TimeSpan? writeTimeout = null,
        TimeSpan? readTimeout = null)
    {
        _helperExecutablePath = helperExecutablePath
            ?? TrustedDeploymentValidator.ResolveDefaultHelperPath();
        _deploymentPolicy = deploymentPolicy ?? new TrustedDeploymentValidator();
        _environmentPolicy = environmentPolicy
            ?? (_deploymentPolicy as ILaunchEnvironmentPolicy ?? new TrustedDeploymentValidator());
        _launcher = launcher ?? new WindowsUacProcessLauncher();
        _activitySink = activitySink;
        _tokenStore = tokenStore ?? new WindowsBootstrapTokenStore();
        _connectTimeout = connectTimeout ?? PrivilegedIpcFraming.DefaultConnectTimeout;
        _writeTimeout = writeTimeout ?? PrivilegedIpcFraming.DefaultClientWriteTimeout;
        _readTimeout = readTimeout ?? PrivilegedIpcFraming.DefaultClientReadTimeout;

        string? expectedWorkerPath = null;
        try
        {
            string? dir = Path.GetDirectoryName(_helperExecutablePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                expectedWorkerPath = Path.Combine(dir, TrustedDeploymentValidator.WorkerFileName);
            }
        }
        catch
        {
        }

        _serverIdentityVerifier = serverIdentityVerifier
            ?? new WindowsPipeServerIdentityVerifier(expectedServerImagePath: expectedWorkerPath);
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

            // Requested Advanced Monitoring (strictly ReadOnlyMonitoringAndDiagnostics scope):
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

            if (!LaunchAndConnectReadOnlyHelperLocked("Advanced Monitoring", out ElevationState failureState, out string failureReason))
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

            if (!LaunchAndConnectReadOnlyHelperLocked("Windows Diagnostics", out ElevationState failureState, out string reason))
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
                "Authenticated read-only Vergil.Elevated session established for administrative diagnostics.",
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

        if (PrivilegedOperations.IsWithheldOperation(operation))
        {
            error = $"Operation '{operation}' is withheld in this release pending verified command-provider provenance.";
            return false;
        }

        if (PrivilegedOperations.IsMutatingOperation(operation))
        {
            error = $"Mutating operation '{operation}' cannot execute on the read-only monitoring/diagnostics session. Use a dedicated operation-scoped session.";
            return false;
        }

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

    public bool TryQueryServicingEvidence(
        string targetOperation,
        string targetRequestId,
        string? jobId,
        out ElevatedServicingEvidencePayload? payload,
        out string? error)
    {
        payload = null;
        error = null;

        if (string.IsNullOrWhiteSpace(targetOperation) || !PrivilegedOperations.IsServicingMutation(targetOperation))
        {
            error = "Rejected servicing evidence query: targetOperation is not an allowlisted servicing mutation.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(targetRequestId) || !PrivilegedRequestValidator.IsValidRequestId(targetRequestId))
        {
            error = "Rejected servicing evidence query: targetRequestId is missing or malformed.";
            return false;
        }

        if (!string.IsNullOrEmpty(jobId) && !PrivilegedRequestValidator.IsValidHexJobId(jobId))
        {
            error = "Rejected servicing evidence query: jobId is malformed.";
            return false;
        }

        lock (_sync)
        {
            if (_disposed || !IsHelperRunningLocked())
            {
                error = "Read-only Vergil.Elevated helper is not connected.";
                return false;
            }

            if (!TrySendRequestLocked(
                    PrivilegedOperations.DiagQueryServicingEvidence,
                    allowActiveGpuPolling: false,
                    includeMotherboardFans: false,
                    out PrivilegedResponse? resp,
                    out string? stage,
                    jobId: string.IsNullOrWhiteSpace(jobId) ? null : jobId,
                    targetOperation: targetOperation,
                    targetRequestId: targetRequestId))
            {
                error = stage ?? "Failed to query protected servicing evidence over authenticated IPC.";
                return false;
            }

            if (resp is null || !resp.Ok || string.IsNullOrWhiteSpace(resp.PayloadJson))
            {
                error = resp?.Error ?? "Vergil.Elevated rejected the servicing evidence query.";
                return false;
            }

            try
            {
                payload = JsonSerializer.Deserialize<ElevatedServicingEvidencePayload>(resp.PayloadJson, DeserializerOptions);
                if (payload is null)
                {
                    error = "Failed to parse servicing evidence response.";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = $"Failed to parse servicing evidence response: {ex.Message}";
                return false;
            }
        }
    }

    /// <summary>
    /// V-13 &amp; R-011A-03: Launches an isolated, single-operation-scoped elevated session for an authorized
    /// Windows servicing mutation, NEVER reusing the read-only monitoring/diagnostics helper and NEVER
    /// automatically retrying an indeterminate mutating request.
    /// </summary>
    public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation) =>
        StartScopedMutatingOperation(operation, explicitRequestId: null);

    public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation, string? explicitRequestId)
    {
        DateTimeOffset attemptedAtUtc = DateTimeOffset.UtcNow;
        string requestId = string.IsNullOrWhiteSpace(explicitRequestId)
            ? Guid.NewGuid().ToString("N")
            : explicitRequestId.Trim();

        if (_disposed)
        {
            return new PrivilegedOperationStartResult(
                PrivilegedOperationStartOutcome.NotStarted,
                operation ?? string.Empty,
                requestId,
                attemptedAtUtc,
                Error: "Elevated helper client has been disposed.",
                RequestTransmissionAttempted: false);
        }

        if (!PrivilegedOperations.IsMutatingOperation(operation)
            || !PrivilegedOperations.TryGetRequiredScopeForOperation(operation, out ElevatedSessionScope requiredScope))
        {
            return new PrivilegedOperationStartResult(
                PrivilegedOperationStartOutcome.NotStarted,
                operation ?? string.Empty,
                requestId,
                attemptedAtUtc,
                Error: $"Operation '{operation}' is not an authorized scoped mutating operation.",
                RequestTransmissionAttempted: false);
        }

        if (!LaunchScopedProcessSession(
                purposeLabel: PrivilegedOperations.IsDefenderMutation(operation) ? $"Microsoft Defender ({operation})" : $"Windows Servicing ({operation})",
                scope: requiredScope,
                out Process? scopedProc,
                out string? pipeName,
                out string? sessionSecret,
                out int verifiedServerPid,
                out _,
                out string failureReason))
        {
            return new PrivilegedOperationStartResult(
                PrivilegedOperationStartOutcome.NotStarted,
                operation,
                requestId,
                attemptedAtUtc,
                Error: failureReason,
                RequestTransmissionAttempted: false);
        }

        var scopedSession = new ScopedElevatedOperationSession(
            requiredScope,
            scopedProc!,
            pipeName!,
            sessionSecret!,
            verifiedServerPid,
            _serverIdentityVerifier,
            _connectTimeout,
            _writeTimeout,
            _readTimeout,
            _disposeCts.Token);

        PrivilegedOperationStartResult startResult = scopedSession.StartOperationOnce(operation, requestId, attemptedAtUtc);

        if (startResult.Outcome == PrivilegedOperationStartOutcome.Started)
        {
            RecordActivity(ActivityCategory.Maintenance, ActivitySeverity.Info, "elevation:scopedSessionStarted",
                $"Scoped elevated session started for {operation}",
                $"Launched single-operation elevated session ({PrivilegedOperations.ToCliScopeToken(requiredScope)}, requestId={requestId}).",
                ActivityResult.Success);
            return startResult;
        }

        if (startResult.Outcome == PrivilegedOperationStartOutcome.Indeterminate)
        {
            RecordActivity(ActivityCategory.Maintenance, ActivitySeverity.Warning, "elevation:startupIndeterminate",
                $"Indeterminate startup for {operation}",
                startResult.Error ?? "Mutating request transmission may have reached Vergil.Elevated without an authenticated response.",
                ActivityResult.Warning,
                $"Op={operation}; RequestId={requestId}; TransmissionAttempted={startResult.RequestTransmissionAttempted}");
            // Release client handles cleanly without forcibly terminating any detached servicing process.
            scopedSession.Dispose();
            return startResult;
        }

        scopedSession.Dispose();
        return startResult;
    }

    private bool LaunchAndConnectReadOnlyHelperLocked(
        string purposeLabel,
        out ElevationState failureState,
        out string failureReason)
    {
        ShutdownHelperLocked();

        if (!LaunchScopedProcessSession(
                purposeLabel: purposeLabel,
                scope: ElevatedSessionScope.ReadOnlyMonitoringAndDiagnostics,
                out Process? proc,
                out string? pipeName,
                out string? token,
                out int verifiedServerPid,
                out failureState,
                out failureReason))
        {
            return false;
        }

        _helperProcess = proc;
        _pipeName = pipeName;
        _sessionToken = token;
        _pinnedServerPid = verifiedServerPid;
        return true;
    }

    private bool LaunchScopedProcessSession(
        string purposeLabel,
        ElevatedSessionScope scope,
        out Process? helperProcess,
        out string? pipeName,
        out string? sessionToken,
        out int verifiedServerPid,
        out ElevationState failureState,
        out string failureReason)
    {
        helperProcess = null;
        pipeName = null;
        sessionToken = null;
        verifiedServerPid = 0;

        // 1. Enforce unified trusted read-only deployment policy before ever invoking UAC.
        TrustedDeploymentCheckResult trustCheck = _deploymentPolicy.ValidateElevatedExecutable(_helperExecutablePath);
        if (!trustCheck.IsTrusted || string.IsNullOrWhiteSpace(trustCheck.ResolvedExecutablePath))
        {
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
            failureState = ElevationState.Error;
            failureReason = envCheck.Reason;
            RecordActivity(ActivityCategory.Security, ActivitySeverity.Warning, "elevation:blocked",
                "Elevation blocked by launch environment guard",
                envCheck.Reason,
                ActivityResult.Denied);
            return false;
        }

        // 3. Generate per-session 256-bit random token and write atomically with restrictive DACL (V-04).
        string generatedPipeName = $"vergil-elevated-{Guid.NewGuid():N}";
        string generatedToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string callerSid = WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
        int callerPid = Environment.ProcessId;
        string scopeCliToken = PrivilegedOperations.ToCliScopeToken(scope);

        BootstrapTokenArtifact tokenArtifact;
        try
        {
            tokenArtifact = _tokenStore.CreateProtectedTokenFile(generatedToken);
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
            $"Requesting controlled administrative elevation via Vergil.Launcher (scope: {scopeCliToken}) for {purposeLabel}.",
            ActivityResult.Info);

        string args = $"--pipe \"{generatedPipeName}\" --caller-pid {callerPid} --caller-sid \"{callerSid}\" --token-file \"{tokenArtifact.FilePath}\" --token-id {tokenArtifact.Identity.ToCliToken()} --scope {scopeCliToken}";
        ElevatedLaunchResult launch = _launcher.LaunchElevated(trustCheck.ResolvedExecutablePath, args);

        if (launch.Outcome == ElevatedLaunchOutcome.DeniedByUser)
        {
            CleanupTokenArtifactWithAudit(tokenArtifact);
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
            CleanupTokenArtifactWithAudit(tokenArtifact);
            failureState = ElevationState.Unavailable;
            failureReason = $"Unable to launch Vergil.Launcher ({launch.ErrorMessage ?? "unknown error"}).";
            RecordActivity(ActivityCategory.Security, ActivitySeverity.Warning, "elevation:failed",
                "Failed to start Vergil.Launcher",
                failureReason,
                ActivityResult.Failed);
            return false;
        }

        // 4. Verify mutually authenticated pipe handshake with timeout and secret-free diagnostics.
        bool handshakeOk = WaitForHelperHandshake(
            launch.Process,
            generatedPipeName,
            generatedToken,
            TimeSpan.FromSeconds(8),
            out int serverPid,
            out string handshakeDiagnostic);

        // V-04: Standard-user desktop ALWAYS performs handle-identity-verified cleanup of the bootstrap token file
        // after handshake completes or fails (never privileged pathname deletion by worker).
        CleanupTokenArtifactWithAudit(tokenArtifact);

        if (!handshakeOk)
        {
            TryShutdownAndDisposeProcess(launch.Process, generatedPipeName, generatedToken, serverPid > 0 ? serverPid : null);
            failureState = ElevationState.Error;
            failureReason = $"Authenticated IPC handshake failed ({handshakeDiagnostic}).";
            RecordActivity(ActivityCategory.Security, ActivitySeverity.Critical, "elevation:failed",
                "Elevated IPC handshake failed",
                failureReason,
                ActivityResult.Failed);
            return false;
        }

        helperProcess = launch.Process;
        pipeName = generatedPipeName;
        sessionToken = generatedToken;
        verifiedServerPid = serverPid;
        failureState = ElevationState.Connected;
        failureReason = string.Empty;
        return true;
    }

    private void CleanupTokenArtifactWithAudit(BootstrapTokenArtifact artifact)
    {
        BootstrapTokenCleanupResult cleanup = _tokenStore.CleanupTokenFile(artifact);
        if (!cleanup.Cleaned)
        {
            RecordActivity(ActivityCategory.Security, ActivitySeverity.Warning, "elevation:tokenCleanupFailed",
                "Bootstrap token file cleanup incomplete",
                "Standard-user cleanup of the temporary IPC bootstrap token file reported an error (secret not logged).",
                ActivityResult.Warning,
                cleanup.Error);
        }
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

    private bool WaitForHelperHandshake(
        Process proc,
        string pipeName,
        string sessionToken,
        TimeSpan timeout,
        out int verifiedServerPid,
        out string diagnostic)
    {
        verifiedServerPid = 0;
        diagnostic = "pipe-connect: named pipe timed out waiting for Vergil.Elevated";
        var sw = Stopwatch.StartNew();

        while (sw.Elapsed < timeout && !_disposeCts.IsCancellationRequested)
        {
            if (HasProcessExitedSafe(proc))
            {
                diagnostic = DescribePrematureExit(proc);
                return false;
            }

            PipeExchangeResult exchange = ElevatedPipeTransport.SendRequestAsync(
                pipeName: pipeName,
                sessionSecret: sessionToken,
                operation: PrivilegedOperations.Ping,
                serverIdentityVerifier: _serverIdentityVerifier,
                pinnedServerPid: null,
                connectTimeout: TimeSpan.FromMilliseconds(500),
                writeTimeout: TimeSpan.FromSeconds(2),
                readTimeout: TimeSpan.FromSeconds(2),
                cancellationToken: _disposeCts.Token).GetAwaiter().GetResult();

            if (exchange.Succeeded && exchange.Response is not null)
            {
                if (exchange.Response.Ok)
                {
                    verifiedServerPid = exchange.VerifiedServerPid;
                    diagnostic = "ok";
                    return true;
                }

                // Server explicitly rejected the handshake request — fail fast.
                diagnostic = $"ipc-auth: {exchange.Response.Error ?? "handshake rejected by Vergil.Elevated"}";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(exchange.FailureStage))
            {
                diagnostic = exchange.FailureStage;
                // Fail fast on server identity / spoofing / auth failures rather than retrying against a rogue peer.
                if (exchange.FailureStage.StartsWith("ipc-server-identity:", StringComparison.Ordinal)
                    || exchange.FailureStage.StartsWith("ipc-auth:", StringComparison.Ordinal))
                {
                    return false;
                }
            }

            try
            {
                if (_disposeCts.Token.WaitHandle.WaitOne(100))
                {
                    diagnostic = "cancelled";
                    return false;
                }
            }
            catch (ObjectDisposedException)
            {
                diagnostic = "cancelled";
                return false;
            }
        }

        return false;
    }

    internal static string DescribeExitCode(int code) => code switch
    {
        2 => "worker not elevated",
        3 => "worker argument parsing failed",
        4 => "invalid caller SID",
        5 => "token file security/identity validation failed",
        6 => "token file oversized or read failed",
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
        104 => "launcher protected deployment/ownership/ACL verification failed",
        105 => "launcher command-line parsing failed",
        106 => "launcher argument validation failed",
        107 => "launcher token-file handle/security validation failed",
        108 => "launcher system directory resolution failed",
        109 => "launcher CreateProcessW failed",
        110 => "launcher Job Object creation failed (fail-closed)",
        111 => "launcher Job Object configuration failed (fail-closed)",
        112 => "launcher Job Object assignment failed (fail-closed)",
        113 => "launcher worker thread resumption failed (fail-closed)",
        114 => "launcher worker wait failed",
        115 => "launcher worker exit code query failed",
        116 => "launcher caller desktop identity verification failed",
        117 => "launcher job assignment failed, worker never resumed and termination could not be confirmed",
        118 => "launcher thread resumption failed and worker termination could not be confirmed",
        _ => "unexpected helper exit"
    };

    private static string DescribePrematureExit(Process? proc)
    {
        try
        {
            if (proc is not null && proc.HasExited)
            {
                int code = proc.ExitCode;
                return $"process-exit: exit code {code} ({DescribeExitCode(code)})";
            }
        }
        catch
        {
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
        string? jobId = null,
        string? targetOperation = null,
        string? targetRequestId = null)
    {
        response = null;
        failureStage = null;

        if (string.IsNullOrWhiteSpace(_pipeName) || string.IsNullOrWhiteSpace(_sessionToken))
        {
            failureStage = "ipc-setup: pipe or session state not initialized";
            return false;
        }

        PipeExchangeResult res = ElevatedPipeTransport.SendRequestAsync(
            pipeName: _pipeName,
            sessionSecret: _sessionToken,
            operation: operation,
            serverIdentityVerifier: _serverIdentityVerifier,
            pinnedServerPid: _pinnedServerPid,
            allowActiveGpuPolling: allowActiveGpuPolling,
            includeMotherboardFans: includeMotherboardFans,
            volumeLetter: volumeLetter,
            jobId: jobId,
            connectTimeout: _connectTimeout,
            writeTimeout: _writeTimeout,
            readTimeout: _readTimeout,
            cancellationToken: _disposeCts.Token,
            targetOperation: targetOperation,
            targetRequestId: targetRequestId).GetAwaiter().GetResult();

        if (!res.Succeeded)
        {
            failureStage = res.FailureStage;
            return false;
        }

        response = res.Response;
        return true;
    }

    private bool IsHelperRunningLocked() =>
        _helperProcess is not null && !HasProcessExitedSafe(_helperProcess);

    private static bool HasProcessExitedSafe(Process proc)
    {
        try
        {
            return proc.HasExited;
        }
        catch
        {
            return true;
        }
    }

    private void ShutdownHelperLocked()
    {
        TryShutdownAndDisposeProcess(_helperProcess, _pipeName, _sessionToken, _pinnedServerPid);
        _helperProcess = null;
        _pipeName = null;
        _sessionToken = null;
        _pinnedServerPid = null;
    }

    private void TryShutdownAndDisposeProcess(Process? proc, string? pipeName, string? sessionToken, int? pinnedPid)
    {
        if (proc is not null && !HasProcessExitedSafe(proc) && !string.IsNullOrWhiteSpace(pipeName) && !string.IsNullOrWhiteSpace(sessionToken))
        {
            try
            {
                using var shutdownCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                _ = ElevatedPipeTransport.SendRequestAsync(
                    pipeName: pipeName,
                    sessionSecret: sessionToken,
                    operation: PrivilegedOperations.Shutdown,
                    serverIdentityVerifier: _serverIdentityVerifier,
                    pinnedServerPid: pinnedPid,
                    connectTimeout: TimeSpan.FromMilliseconds(500),
                    writeTimeout: TimeSpan.FromMilliseconds(500),
                    readTimeout: TimeSpan.FromMilliseconds(500),
                    cancellationToken: shutdownCts.Token).GetAwaiter().GetResult();
                proc.WaitForExit(1500);
            }
            catch
            {
                // Ignore shutdown race.
            }
        }

        try { proc?.Dispose(); } catch { }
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        // V-14: Cancel pending overlapped async pipe I/O BEFORE acquiring _sync so shutdown NEVER deadlocks!
        _disposed = true;
        try { _disposeCts.Cancel(); } catch { }

        lock (_sync)
        {
            ShutdownHelperLocked();
        }

        _disposeCts.Dispose();
    }

    private sealed class ScopedElevatedOperationSession : IElevatedScopedOperationSession
    {
        private readonly object _sessionSync = new();
        private readonly CancellationTokenSource _sessionCts;
        private readonly Process _process;
        private readonly string _pipeName;
        private readonly string _sessionSecret;
        private readonly int _pinnedServerPid;
        private readonly IPipeServerIdentityVerifier _verifier;
        private readonly TimeSpan _connectTimeout;
        private readonly TimeSpan _writeTimeout;
        private readonly TimeSpan _readTimeout;
        private volatile bool _disposed;

        public ElevatedSessionScope Scope { get; }

        public ScopedElevatedOperationSession(
            ElevatedSessionScope scope,
            Process process,
            string pipeName,
            string sessionSecret,
            int pinnedServerPid,
            IPipeServerIdentityVerifier verifier,
            TimeSpan connectTimeout,
            TimeSpan writeTimeout,
            TimeSpan readTimeout,
            CancellationToken parentDisposeToken)
        {
            Scope = scope;
            _process = process;
            _pipeName = pipeName;
            _sessionSecret = sessionSecret;
            _pinnedServerPid = pinnedServerPid;
            _verifier = verifier;
            _connectTimeout = connectTimeout;
            _writeTimeout = writeTimeout;
            _readTimeout = readTimeout;
            _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(parentDisposeToken);
        }

        public PrivilegedOperationStartResult StartOperationOnce(string operation, string requestId, DateTimeOffset attemptedAtUtc)
        {
            lock (_sessionSync)
            {
                if (_disposed || HasProcessExitedSafe(_process))
                {
                    return new PrivilegedOperationStartResult(
                        PrivilegedOperationStartOutcome.NotStarted,
                        operation,
                        requestId,
                        attemptedAtUtc,
                        Error: "Scoped elevated helper session is not active before request transmission.",
                        RequestTransmissionAttempted: false);
                }

                PipeExchangeResult res = ElevatedPipeTransport.SendRequestAsync(
                    pipeName: _pipeName,
                    sessionSecret: _sessionSecret,
                    operation: operation,
                    serverIdentityVerifier: _verifier,
                    pinnedServerPid: _pinnedServerPid,
                    explicitRequestId: requestId,
                    connectTimeout: _connectTimeout,
                    writeTimeout: _writeTimeout,
                    readTimeout: _readTimeout,
                    cancellationToken: _sessionCts.Token).GetAwaiter().GetResult();

                return ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
                    operation,
                    requestId,
                    attemptedAtUtc,
                    res,
                    session: this,
                    out _);
            }
        }

        public bool TryPollJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
        {
            payload = null;
            error = null;
            lock (_sessionSync)
            {
                if (_disposed || HasProcessExitedSafe(_process))
                {
                    error = "Scoped elevated helper disconnected while Windows servicing was running.";
                    return false;
                }

                PipeExchangeResult res = ElevatedPipeTransport.SendRequestAsync(
                    pipeName: _pipeName,
                    sessionSecret: _sessionSecret,
                    operation: PrivilegedOperations.DiagPollJob,
                    serverIdentityVerifier: _verifier,
                    pinnedServerPid: _pinnedServerPid,
                    jobId: jobId,
                    cancellationToken: _sessionCts.Token).GetAwaiter().GetResult();

                if (!res.Succeeded || res.Response is null || !res.Response.Ok || string.IsNullOrWhiteSpace(res.Response.PayloadJson))
                {
                    error = res.Response?.Error ?? res.FailureStage ?? "Failed to poll scoped servicing job.";
                    return false;
                }

                try
                {
                    payload = JsonSerializer.Deserialize<ElevatedDiagnosticJobStatusPayload>(res.Response.PayloadJson, DeserializerOptions);
                    return payload is not null;
                }
                catch (Exception ex)
                {
                    error = $"Failed to parse scoped servicing status: {ex.Message}";
                    return false;
                }
            }
        }

        public bool TryCancelJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
        {
            payload = null;
            error = null;
            lock (_sessionSync)
            {
                if (_disposed || HasProcessExitedSafe(_process))
                {
                    error = "Scoped elevated helper is not active.";
                    return false;
                }

                PipeExchangeResult res = ElevatedPipeTransport.SendRequestAsync(
                    pipeName: _pipeName,
                    sessionSecret: _sessionSecret,
                    operation: PrivilegedOperations.DiagCancelJob,
                    serverIdentityVerifier: _verifier,
                    pinnedServerPid: _pinnedServerPid,
                    jobId: jobId,
                    cancellationToken: _sessionCts.Token).GetAwaiter().GetResult();

                if (!res.Succeeded || res.Response is null || !res.Response.Ok || string.IsNullOrWhiteSpace(res.Response.PayloadJson))
                {
                    error = res.Response?.Error ?? res.FailureStage ?? "Failed to cancel scoped job.";
                    return false;
                }

                try
                {
                    payload = JsonSerializer.Deserialize<ElevatedDiagnosticCancelPayload>(res.Response.PayloadJson, DeserializerOptions);
                    return payload is not null;
                }
                catch (Exception ex)
                {
                    error = $"Failed to parse scoped cancellation response: {ex.Message}";
                    return false;
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _sessionCts.Cancel(); } catch { }

            lock (_sessionSync)
            {
                if (!HasProcessExitedSafe(_process))
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                        _ = ElevatedPipeTransport.SendRequestAsync(
                            pipeName: _pipeName,
                            sessionSecret: _sessionSecret,
                            operation: PrivilegedOperations.Shutdown,
                            serverIdentityVerifier: _verifier,
                            pinnedServerPid: _pinnedServerPid,
                            connectTimeout: TimeSpan.FromMilliseconds(500),
                            writeTimeout: TimeSpan.FromMilliseconds(500),
                            readTimeout: TimeSpan.FromMilliseconds(500),
                            cancellationToken: cts.Token).GetAwaiter().GetResult();
                        _process.WaitForExit(1500);
                    }
                    catch { }
                }
                try { _process.Dispose(); } catch { }
            }

            _sessionCts.Dispose();
        }
    }
}
