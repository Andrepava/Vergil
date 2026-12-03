using System.Security.AccessControl;
using System.Text.Json;
using Vergil.Core.Contracts;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Core.Telemetry;
using Vergil.Desktop.Services;
using Vergil.Elevated;
using Vergil.Infrastructure;
using Vergil.Infrastructure.Hardware;
using Vergil.Infrastructure.Privilege;
using Xunit;

namespace Vergil.Tests;

public sealed class PrivilegeAndDefenderTests
{
    private const string ValidToken = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
    private const int ExpectedPid = 4242;

    private sealed class FakeElevatedHandlers : IElevatedOperationHandlers
    {
        public bool ShutdownRequested { get; private set; }
        public bool LastGpuOptIn { get; private set; }

        public HelperCapabilitiesPayload GetCapabilities() =>
            new(true, false, null, false, PrivilegedOperations.AllowedOperations.ToList());

        public AdvancedSensorSnapshotPayload SampleAdvancedSensors(bool allowActiveGpuPolling, bool includeMotherboardFans)
        {
            LastGpuOptIn = allowActiveGpuPolling;
            return new AdvancedSensorSnapshotPayload(
                DateTimeOffset.UtcNow,
                IsPawnIoAvailable: false,
                CpuTemperatureC: null,
                CpuTemperatureSource: null,
                CpuPackagePowerW: null,
                CpuPowerSource: null,
                CpuThermalThrottling: null,
                Gpus: [],
                StorageSmart: [],
                Fans: [],
                DiagnosticsNotes: ["PawnIO not installed"]);
        }

        public DefenderStatus GetDefenderStatus() =>
            new(DateTimeOffset.UtcNow, DefenderProtectionState.Active, "Active", "Normal",
                true, true, true, true, true, "1.0", DateTimeOffset.UtcNow, null, null, [], "Fixture", true);

        public ElevatedDiagnosticJobStartPayload StartDiagnosticJob(string operation, string? volumeLetter) =>
            new("0123456789abcdef0123456789abcdef", operation, false, DateTimeOffset.UtcNow);

        public ElevatedDiagnosticJobStatusPayload PollDiagnosticJob(string jobId) =>
            new(jobId, PrivilegedOperations.DiagSfcVerifyOnly, true, false, false, 0, "ok", null, 10, null);

        public ElevatedDiagnosticCancelPayload CancelDiagnosticJob(string jobId) =>
            new(jobId, true, false, "Cancelled");

        public void RequestShutdown() => ShutdownRequested = true;
    }

    private sealed class FakeDeploymentPolicy(bool trusted, string reason = "Fixture policy") : ITrustedDeploymentPolicy
    {
        public TrustedDeploymentCheckResult ValidateElevatedExecutable(string candidatePath) =>
            new(trusted, candidatePath, reason);
    }

    private sealed class FakeEnvironmentPolicy(bool safe, string reason = "Fixture env") : ILaunchEnvironmentPolicy
    {
        public LaunchEnvironmentCheckResult ValidateLaunchEnvironment() =>
            new(safe, safe ? Array.Empty<string>() : ["CORECLR_ENABLE_PROFILING"], reason);
    }

    private sealed class FakeLauncher(ElevatedLaunchOutcome outcome, string? error = null) : IElevatedProcessLauncher
    {
        public int LaunchCalls { get; private set; }

        public ElevatedLaunchResult LaunchElevated(string executablePath, string arguments)
        {
            LaunchCalls++;
            return new ElevatedLaunchResult(outcome, null, error);
        }
    }

    [Theory]
    [InlineData("shell:exec")]
    [InlineData("maintenance:deleteTemp")]
    [InlineData("maintenance:dism")]
    [InlineData("hardware:setFanCurve")]
    [InlineData("security:disableDefender")]
    [InlineData("")]
    public void PrivilegedDispatcher_RejectsNonAllowlistedOperations(string badOp)
    {
        var handlers = new FakeElevatedHandlers();
        var dispatcher = new PrivilegedRequestDispatcher(ValidToken, ExpectedPid, handlers);

        string payload = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, badOp, "req-1"),
            PrivilegedJson.SerializerOptions);
        using var doc = JsonDocument.Parse(dispatcher.HandleRawMessage(payload, ExpectedPid));

        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("not allowlisted", doc.RootElement.GetProperty("error").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PrivilegedDispatcher_RejectsUnauthorizedToken_WrongCallerPid_MalformedJson_AndOversizedPayload()
    {
        var handlers = new FakeElevatedHandlers();
        var dispatcher = new PrivilegedRequestDispatcher(ValidToken, ExpectedPid, handlers);

        // 1. Wrong caller PID (must be rejected without terminating server)
        string validMsg = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, PrivilegedOperations.Ping, "req-1"),
            PrivilegedJson.SerializerOptions);
        using (var wrongPid = JsonDocument.Parse(dispatcher.HandleRawMessage(validMsg, actualCallerPid: 9999)))
        {
            Assert.False(wrongPid.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("identity mismatch", wrongPid.RootElement.GetProperty("error").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.False(handlers.ShutdownRequested);
        }

        // 2. Wrong auth token during initial handshake from launching PID -> rejected AND triggers fail-closed shutdown!
        string badTokenMsg = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest("WRONG-TOKEN", PrivilegedOperations.Ping, "req-2"),
            PrivilegedJson.SerializerOptions);
        using (var wrongTok = JsonDocument.Parse(dispatcher.HandleRawMessage(badTokenMsg, ExpectedPid)))
        {
            Assert.False(wrongTok.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("unauthorized", wrongTok.RootElement.GetProperty("error").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.True(handlers.ShutdownRequested);
        }

        // 3. Malformed JSON (fresh dispatcher since session #1 terminated fail-closed on initial auth failure)
        var dispatcher2 = new PrivilegedRequestDispatcher(ValidToken, ExpectedPid, new FakeElevatedHandlers());
        using (var malformed = JsonDocument.Parse(dispatcher2.HandleRawMessage("{bad-json", ExpectedPid)))
        {
            Assert.False(malformed.RootElement.GetProperty("ok").GetBoolean());
        }

        // 4. Oversized payload
        var dispatcher3 = new PrivilegedRequestDispatcher(ValidToken, ExpectedPid, new FakeElevatedHandlers());
        string oversized = new string('x', PrivilegedRequestValidator.MaxMessageBytes + 10);
        using (var tooBig = JsonDocument.Parse(dispatcher3.HandleRawMessage(oversized, ExpectedPid)))
        {
            Assert.False(tooBig.RootElement.GetProperty("ok").GetBoolean());
        }
    }

    [Fact]
    public void PrivilegedDispatcher_AllowsValidCamelCaseWireFormat_AndExplicitShutdown()
    {
        var handlers = new FakeElevatedHandlers();
        var dispatcher = new PrivilegedRequestDispatcher(ValidToken, ExpectedPid, handlers);

        string pingMsg = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, PrivilegedOperations.Ping, "r1"),
            PrivilegedJson.SerializerOptions);
        Assert.Contains("\"operation\"", pingMsg, StringComparison.Ordinal);
        Assert.Contains("\"authToken\"", pingMsg, StringComparison.Ordinal);
        Assert.DoesNotContain(ValidToken, pingMsg, StringComparison.Ordinal); // Raw secret NEVER sent on wire (V-13)

        using (var pingResp = JsonDocument.Parse(dispatcher.HandleRawMessage(pingMsg, ExpectedPid)))
        {
            Assert.True(pingResp.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("r1", pingResp.RootElement.GetProperty("requestId").GetString());
            Assert.True(dispatcher.IsHandshakeCompleted);
        }

        string sampleMsg = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, PrivilegedOperations.SampleAdvancedSensors, "r2", allowActiveGpuPolling: true),
            PrivilegedJson.SerializerOptions);
        using (var sampleResp = JsonDocument.Parse(dispatcher.HandleRawMessage(sampleMsg, ExpectedPid)))
        {
            Assert.True(sampleResp.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(handlers.LastGpuOptIn);
        }

        // Verify DefenderStatus string-enum round-trip with client deserialization options.
        string defMsg = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, PrivilegedOperations.GetDefenderStatus, "r-def"),
            PrivilegedJson.SerializerOptions);
        var defRespObj = JsonSerializer.Deserialize<PrivilegedResponse>(
            dispatcher.HandleRawMessage(defMsg, ExpectedPid),
            PrivilegedJson.DeserializerOptions);
        Assert.NotNull(defRespObj);
        Assert.True(defRespObj!.Ok);
        Assert.True(PrivilegedIpcAuthenticator.VerifyResponseProof(ValidToken, defRespObj, PrivilegedOperations.GetDefenderStatus, "r-def"));
        var defStatus = JsonSerializer.Deserialize<DefenderStatus>(defRespObj.PayloadJson!, PrivilegedJson.DeserializerOptions);
        Assert.NotNull(defStatus);
        Assert.Equal(DefenderProtectionState.Active, defStatus!.ProtectionState);

        string shutdownMsg = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, PrivilegedOperations.Shutdown, "r3"),
            PrivilegedJson.SerializerOptions);
        using (var shutdownResp = JsonDocument.Parse(dispatcher.HandleRawMessage(shutdownMsg, ExpectedPid)))
        {
            Assert.True(shutdownResp.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(handlers.ShutdownRequested);
        }
    }

    [Fact]
    public async Task ElevatedPipeServer_CompletesAuthenticatedCamelCaseHandshake_AndExitsCleanlyOnShutdownOrAuthFailure()
    {
        var userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        int myPid = Environment.ProcessId;
        var loopbackVerifier = new WindowsPipeServerIdentityVerifier(
            expectedServerImagePath: Environment.ProcessPath,
            allowedOwnerSids: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { userSid.Value },
            rejectSameProcessAsServer: false);

        // 1. Authenticated ping + shutdown over a live bounded framed loopback Named Pipe
        string pipeName = $"vergil-elevated-test-{Guid.NewGuid():N}";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var handlers = new CtsShutdownHandlers(cts);
        var dispatcher = new PrivilegedRequestDispatcher(ValidToken, myPid, handlers);
        var server = new ElevatedPipeServer(pipeName, userSid, dispatcher);

        Task serverTask = server.RunAsync(cts.Token);

        PipeExchangeResult pingRes = await ElevatedPipeTransport.SendRequestAsync(
            pipeName, ValidToken, PrivilegedOperations.Ping, loopbackVerifier, explicitRequestId: "p1");
        Assert.True(pingRes.Succeeded, pingRes.FailureStage);
        Assert.NotNull(pingRes.Response);
        Assert.True(pingRes.Response!.Ok);
        Assert.Equal(myPid, pingRes.VerifiedServerPid);

        PipeExchangeResult shutRes = await ElevatedPipeTransport.SendRequestAsync(
            pipeName, ValidToken, PrivilegedOperations.Shutdown, loopbackVerifier, pinnedServerPid: pingRes.VerifiedServerPid, explicitRequestId: "p2");
        Assert.True(shutRes.Succeeded, shutRes.FailureStage);
        Assert.NotNull(shutRes.Response);
        Assert.True(shutRes.Response!.Ok);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(2));

        // 2. Failed initial authentication over Named Pipe MUST flush rejection AND terminate pipe server immediately!
        string failPipe = $"vergil-elevated-fail-{Guid.NewGuid():N}";
        using var failCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var failHandlers = new CtsShutdownHandlers(failCts);
        var failDispatcher = new PrivilegedRequestDispatcher(ValidToken, myPid, failHandlers);
        var failServer = new ElevatedPipeServer(failPipe, userSid, failDispatcher);

        Task failServerTask = failServer.RunAsync(failCts.Token);
        using (var rawClient = new System.IO.Pipes.NamedPipeClientStream(".", failPipe, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous))
        {
            await rawClient.ConnectAsync(2000);
            string badReq = JsonSerializer.Serialize(
                PrivilegedIpcAuthenticator.CreateSignedRequest("WRONG-TOKEN", PrivilegedOperations.Ping, "f1"),
                PrivilegedJson.SerializerOptions);
            var wRes = await PrivilegedIpcFraming.WriteFrameAsync(rawClient, badReq, PrivilegedIpcFraming.MaxRequestBytes, TimeSpan.FromSeconds(2));
            Assert.Equal(IpcFrameWriteStatus.Ok, wRes.Status);
            var rRes = await PrivilegedIpcFraming.ReadFrameAsync(rawClient, PrivilegedIpcFraming.MaxResponseBytes, TimeSpan.FromSeconds(2));
            Assert.Equal(IpcFrameReadStatus.Ok, rRes.Status);
            var failResp = JsonSerializer.Deserialize<PrivilegedResponse>(rRes.Payload!, PrivilegedJson.DeserializerOptions);
            Assert.NotNull(failResp);
            Assert.False(failResp!.Ok);
            Assert.Contains("unauthorized", failResp.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        await failServerTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    private sealed class CtsShutdownHandlers(CancellationTokenSource cts) : IElevatedOperationHandlers
    {
        public HelperCapabilitiesPayload GetCapabilities() => new(true, false, null, false, PrivilegedOperations.AllowedOperations.ToList());
        public AdvancedSensorSnapshotPayload SampleAdvancedSensors(bool allowActiveGpuPolling, bool includeMotherboardFans) =>
            new(DateTimeOffset.UtcNow, false, null, null, null, null, null, [], [], [], []);
        public DefenderStatus GetDefenderStatus() =>
            new(DateTimeOffset.UtcNow, DefenderProtectionState.Active, "Active", "Normal", true, true, true, true, true, null, null, null, null, [], "Test", true);
        public ElevatedDiagnosticJobStartPayload StartDiagnosticJob(string operation, string? volumeLetter) =>
            new("0123456789abcdef0123456789abcdef", operation, false, DateTimeOffset.UtcNow);
        public ElevatedDiagnosticJobStatusPayload PollDiagnosticJob(string jobId) =>
            new(jobId, PrivilegedOperations.DiagSfcVerifyOnly, true, false, false, 0, "ok", null, 10, null);
        public ElevatedDiagnosticCancelPayload CancelDiagnosticJob(string jobId) =>
            new(jobId, true, false, "Cancelled");
        public void RequestShutdown() { try { cts.Cancel(); } catch { } }
    }

    [Fact]
    public void ElevatedHelperClient_DefaultsToStandard_AndFallsBackGracefullyWhenUacDenied()
    {
        var launcher = new FakeLauncher(ElevatedLaunchOutcome.DeniedByUser, "Canceled by user");
        using var client = new ElevatedHelperClient(
            helperExecutablePath: @"C:\Program Files\VERGIL\Vergil.Elevated.exe",
            deploymentPolicy: new FakeDeploymentPolicy(trusted: true),
            launcher: launcher,
            environmentPolicy: new FakeEnvironmentPolicy(safe: true));

        MonitoringModeStatus initial = client.GetStatus();
        Assert.Equal(MonitoringMode.Standard, initial.ActiveMode);
        Assert.Equal(ElevationState.Inactive, initial.ElevationState);

        MonitoringModeStatus afterDeny = client.SetMode(new MonitoringModeChangeRequest(MonitoringMode.Advanced, AllowActiveGpuPolling: false));
        Assert.Equal(1, launcher.LaunchCalls);
        Assert.Equal(MonitoringMode.Standard, afterDeny.ActiveMode);
        Assert.Equal(ElevationState.DeniedByUser, afterDeny.ElevationState);
        Assert.Null(client.TrySampleAdvancedSensors());
    }

    [Fact]
    public void ElevatedHelperClient_BlocksElevationFromUntrustedWritableDeploymentLocation()
    {
        var launcher = new FakeLauncher(ElevatedLaunchOutcome.Started);
        using var client = new ElevatedHelperClient(
            helperExecutablePath: @"C:\Users\demo\Downloads\Vergil.Elevated.exe",
            deploymentPolicy: new FakeDeploymentPolicy(trusted: false, "Untrusted writable location"),
            launcher: launcher);

        MonitoringModeStatus status = client.SetMode(new MonitoringModeChangeRequest(MonitoringMode.Advanced));
        Assert.Equal(0, launcher.LaunchCalls); // Must NEVER attempt UAC from an untrusted path
        Assert.Equal(MonitoringMode.Standard, status.ActiveMode);
        Assert.Equal(ElevationState.BlockedUntrustedLocation, status.ElevationState);
        Assert.False(status.IsTrustedDeploymentLocation);
    }

    [Fact]
    public void TrustedDeploymentValidator_RejectsUserWritablePaths_AndDirectWorkerElevation()
    {
        var validator = new TrustedDeploymentValidator();

        // 1. Direct elevation of Vergil.Elevated.exe (bypassing Vergil.Launcher.exe) MUST be rejected!
        TrustedDeploymentCheckResult directWorker = validator.ValidateElevatedExecutable(
            TrustedDeploymentValidator.RecommendedWorkerPath);
        Assert.False(directWorker.IsTrusted);
        Assert.Contains("Vergil.Launcher.exe", directWorker.Reason, StringComparison.OrdinalIgnoreCase);

        // 2. Vergil.Launcher.exe inside a user-writable directory MUST be rejected!
        string tempDir = Path.Combine(Path.GetTempPath(), $"vergil-untrusted-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string tempLauncher = Path.Combine(tempDir, TrustedDeploymentValidator.LauncherFileName);
        File.WriteAllText(tempLauncher, "test");
        try
        {
            TrustedDeploymentCheckResult res = validator.ValidateElevatedExecutable(tempLauncher);
            Assert.False(res.IsTrusted);
            Assert.Contains("Program Files", res.Reason, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TrustedDeploymentValidator_AcceptsReadAndExecuteMasks_AndRejectsUnprivilegedMutationRights()
    {
        // Legitimate read / execute / synchronize masks granted to BUILTIN\Users MUST be accepted.
        Assert.False(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(FileSystemRights.ReadAndExecute));
        Assert.False(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize));
        Assert.False(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(FileSystemRights.Read | FileSystemRights.Synchronize));
        Assert.False(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(FileSystemRights.ReadPermissions | FileSystemRights.Synchronize));
        Assert.False(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(0x001200A9u)); // Exact BUILTIN\Users ReadAndExecute+Synchronize mask
        Assert.False(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(0xA0000000u)); // GENERIC_READ | GENERIC_EXECUTE

        // Every atomic & composite write, delete, ACL-modification, ownership, and generic-write/all mask MUST be rejected.
        Assert.True(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(FileSystemRights.Write));
        Assert.True(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(FileSystemRights.WriteData));
        Assert.True(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(FileSystemRights.AppendData));
        Assert.True(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(FileSystemRights.WriteExtendedAttributes));
        Assert.True(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(FileSystemRights.WriteAttributes));
        Assert.True(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(FileSystemRights.DeleteSubdirectoriesAndFiles));
        Assert.True(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(FileSystemRights.Delete));
        Assert.True(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(FileSystemRights.ChangePermissions));
        Assert.True(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(FileSystemRights.TakeOwnership));
        Assert.True(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(FileSystemRights.Modify));
        Assert.True(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(FileSystemRights.FullControl));
        Assert.True(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(0x40000000u)); // GENERIC_WRITE
        Assert.True(TrustedDeploymentValidator.HasForbiddenUnprivilegedWriteMask(0x10000000u)); // GENERIC_ALL
    }

    [Fact]
    public void TrustedDeploymentValidator_AcceptsProtectedProgramFilesDeploymentWhenPresent()
    {
        if (!File.Exists(TrustedDeploymentValidator.RecommendedInstallPath))
        {
            return;
        }

        var validator = new TrustedDeploymentValidator();
        TrustedDeploymentCheckResult res = validator.ValidateElevatedExecutable(TrustedDeploymentValidator.RecommendedInstallPath);
        Assert.True(res.IsTrusted, $"Expected deployed protected bundle to validate cleanly, but got: {res.Reason}");
    }

    [Fact]
    public void AdvancedSensorProvider_ParsesNvmeHealthInfoLogAccurately()
    {
        byte[] log = new byte[512];
        // Composite temperature = 315 K -> 41.85 °C (~41.9 °C)
        ushort kelvin = 315;
        log[1] = (byte)(kelvin & 0xFF);
        log[2] = (byte)((kelvin >> 8) & 0xFF);
        log[3] = 100; // AvailableSpare = 100%
        log[5] = 4;   // PercentageUsed = 4% (Remaining life = 96%)
        BitConverter.TryWriteBytes(log.AsSpan(128, 8), 1234UL); // PowerOnHours = 1234
        BitConverter.TryWriteBytes(log.AsSpan(160, 8), 0UL);    // MediaErrors = 0

        var parsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(log);
        Assert.NotNull(parsed);
        Assert.Equal(41.9, parsed!.TemperatureC);
        Assert.Equal(4, parsed.PercentageUsed);
        Assert.Equal(100, parsed.AvailableSparePercent);
        Assert.Equal(1234, parsed.PowerOnHours);
        Assert.Equal(0, parsed.MediaErrors);

        // V-11: Per Microsoft NVME_HEALTH_INFO_LOG spec, PercentageUsed is a valid 0..255 byte (values >100 are valid endurance estimates).
        // Invalid 0 K temperature and out-of-range PowerOnHours must still be rejected as null, and AvailableSpare > 100 is rejected.
        byte[] boundaryLog = new byte[512];
        boundaryLog[3] = 200; // Invalid AvailableSpare (>100%)
        boundaryLog[5] = 250; // Valid NVMe PercentageUsed > 100
        BitConverter.TryWriteBytes(boundaryLog.AsSpan(128, 8), 2_000_000UL);
        var boundaryParsed = AdvancedSensorProvider.ParseNvmeHealthInfoLog(boundaryLog);
        Assert.NotNull(boundaryParsed);
        Assert.Null(boundaryParsed!.TemperatureC);
        Assert.Null(boundaryParsed.AvailableSparePercent);
        Assert.Equal(250, boundaryParsed.PercentageUsed);
        Assert.Null(boundaryParsed.PowerOnHours);
    }

    [Fact]
    public void CpuMonitor_AcceptsVerifiedDriverlessAmdAdlApuReadings_WhileStillRejectingZero()
    {
        var monitor = new CpuMonitor();
        var inv = new CpuInventory("cpu:0", "AMD Ryzen 9 5900HX", "AMD", "x64", 8, 16, 3300, null, null, null, null, null,
            [new CpuCoreMapping(0, [0, 1])]);
        var now = DateTimeOffset.UtcNow;
        int errs = 0;

        // Valid driverless AMD ADL2 APU reading with PawnIO uninstalled -> accepted!
        var adlValid = new AdvancedSensorSnapshotPayload(
            now, IsPawnIoAvailable: false,
            CpuTemperatureC: 61.0, CpuTemperatureSource: "Vergil.Elevated (Official AMD ADL2 PMLog APU)",
            CpuPackagePowerW: 19.5, CpuPowerSource: "Vergil.Elevated (Official AMD ADL2 PMLog APU)",
            CpuThermalThrottling: null, Gpus: [], StorageSmart: [], Fans: [], DiagnosticsNotes: []);

        CpuTelemetry resValid = monitor.Sample(inv, now, adlValid, ref errs);
        Assert.Equal(MetricAvailabilityState.Available, resValid.Temperature.Availability);
        Assert.Equal(61.0, resValid.Temperature.Value);
        Assert.Equal(MetricAvailabilityState.Available, resValid.PackagePower.Availability);
        Assert.Equal(19.5, resValid.PackagePower.Value);

        // Zero reading even from AMD ADL2 -> MUST still be rejected!
        var adlZero = new AdvancedSensorSnapshotPayload(
            now, IsPawnIoAvailable: false,
            CpuTemperatureC: 0.0, CpuTemperatureSource: "Vergil.Elevated (Official AMD ADL2 PMLog APU)",
            CpuPackagePowerW: 0.0, CpuPowerSource: "Vergil.Elevated (Official AMD ADL2 PMLog APU)",
            CpuThermalThrottling: null, Gpus: [], StorageSmart: [], Fans: [], DiagnosticsNotes: []);

        CpuTelemetry resZero = monitor.Sample(inv, now, adlZero, ref errs);
        Assert.Null(resZero.Temperature.Value);
        Assert.NotEqual(MetricAvailabilityState.Available, resZero.Temperature.Availability);
        Assert.Null(resZero.PackagePower.Value);
        Assert.NotEqual(MetricAvailabilityState.Available, resZero.PackagePower.Availability);
    }

    [Fact]
    public void TrustedDeploymentValidator_ValidatesRuntimeConfigForSelfContainedAndDisabledStartupHooks()
    {
        // 1. Framework-dependent config -> REJECTED (vulnerable to DOTNET_ROOT / DOTNET_ADDITIONAL_DEPS)
        using (var doc = JsonDocument.Parse("""
            {
              "runtimeOptions": {
                "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" },
                "configProperties": { "System.StartupHookProvider.IsSupported": false }
              }
            }
            """))
        {
            Assert.False(TrustedDeploymentValidator.ValidateRuntimeConfigJsonContent(doc.RootElement, out string reason));
            Assert.Contains("self-contained", reason, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Self-contained config missing System.StartupHookProvider.IsSupported=false -> REJECTED
        using (var doc = JsonDocument.Parse("""
            {
              "runtimeOptions": {
                "configProperties": { "System.Reflection.Metadata.MetadataUpdater.IsSupported": false }
              }
            }
            """))
        {
            Assert.False(TrustedDeploymentValidator.ValidateRuntimeConfigJsonContent(doc.RootElement, out string reason));
            Assert.Contains("System.StartupHookProvider.IsSupported", reason, StringComparison.Ordinal);
        }

        // 3. Self-contained config with additionalProbingPaths -> REJECTED
        using (var doc = JsonDocument.Parse("""
            {
              "runtimeOptions": {
                "additionalProbingPaths": ["C:\\Temp\\evil"],
                "configProperties": { "System.StartupHookProvider.IsSupported": false }
              }
            }
            """))
        {
            Assert.False(TrustedDeploymentValidator.ValidateRuntimeConfigJsonContent(doc.RootElement, out _));
        }

        // 4. Self-contained config with System.StartupHookProvider.IsSupported=false and no external framework -> ACCEPTED
        using (var doc = JsonDocument.Parse("""
            {
              "runtimeOptions": {
                "includedFrameworks": [{ "name": "Microsoft.NETCore.App", "version": "10.0.0" }],
                "configProperties": { "System.StartupHookProvider.IsSupported": false }
              }
            }
            """))
        {
            Assert.True(TrustedDeploymentValidator.ValidateRuntimeConfigJsonContent(doc.RootElement, out _));
        }
    }

    [Theory]
    [InlineData("DOTNET_ROOT", @"C:\Users\attacker\dotnet")]
    [InlineData("DOTNET_ROOT_X64", @"C:\Users\attacker\dotnet")]
    [InlineData("DOTNET_STARTUP_HOOKS", @"C:\Users\attacker\hook.dll")]
    [InlineData("DOTNET_ADDITIONAL_DEPS", @"C:\Users\attacker\evil.deps.json")]
    [InlineData("DOTNET_SHARED_STORE", @"C:\Users\attacker\store")]
    [InlineData("DOTNET_BUNDLE_EXTRACT_BASE_DIR", @"C:\Users\attacker\extract")]
    [InlineData("CORECLR_ENABLE_PROFILING", "1")]
    [InlineData("CORECLR_PROFILER_PATH_64", @"C:\Users\attacker\prof.dll")]
    [InlineData("DOTNET_ENABLE_PROFILING", "1")]
    [InlineData("DOTNET_DiagnosticPorts", @"C:\Users\attacker\diag")]
    [InlineData("DOTNET_JitName", "eviljit.dll")]
    [InlineData("DOTNET_GCName", "evilgc.dll")]
    [InlineData("COMPlus_EnableDiagnostics", "1")]
    public void TrustedDeploymentValidator_BlocksDangerousPreMainEnvironmentVariables(string varName, string value)
    {
        var check = TrustedDeploymentValidator.ValidateEnvironmentVariables(
            [new KeyValuePair<string, string?>(varName, value)],
            @"HKCU\Environment");

        Assert.False(check.IsSafe);
        Assert.Contains(varName, check.BlockedVariables, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void TrustedDeploymentValidator_AllowsBenignEnvironmentVariables()
    {
        var check = TrustedDeploymentValidator.ValidateEnvironmentVariables(
            [
                new KeyValuePair<string, string?>("DOTNET_CLI_TELEMETRY_OPTOUT", "1"),
                new KeyValuePair<string, string?>("DOTNET_NOLOGO", "1"),
                new KeyValuePair<string, string?>("DOTNET_EnableDiagnostics", "0"),
                new KeyValuePair<string, string?>("DOTNET_MULTILEVEL_LOOKUP", "0"),
                new KeyValuePair<string, string?>("DOTNET_ROOT", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet")),
                new KeyValuePair<string, string?>("TEMP", @"C:\Users\demo\AppData\Local\Temp")
            ],
            "process environment");

        Assert.True(check.IsSafe);
        Assert.Empty(check.BlockedVariables);
    }

    [Fact]
    public void ElevatedHelperClient_BlocksElevationWhenLaunchEnvironmentIsPoisoned()
    {
        var launcher = new FakeLauncher(ElevatedLaunchOutcome.Started);
        using var client = new ElevatedHelperClient(
            helperExecutablePath: @"C:\Program Files\VERGIL\Elevated\Vergil.Elevated.exe",
            deploymentPolicy: new FakeDeploymentPolicy(trusted: true),
            launcher: launcher,
            environmentPolicy: new FakeEnvironmentPolicy(safe: false, "Blocked: CORECLR_ENABLE_PROFILING set in HKCU\\Environment"));

        MonitoringModeStatus status = client.SetMode(new MonitoringModeChangeRequest(MonitoringMode.Advanced));
        Assert.Equal(0, launcher.LaunchCalls); // Must NEVER launch UAC when pre-Main CLR override variables exist
        Assert.Equal(MonitoringMode.Standard, status.ActiveMode);
        Assert.Equal(ElevationState.Error, status.ElevationState);
        Assert.Contains("CORECLR_ENABLE_PROFILING", status.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VergilElevatedAssembly_EnforcesSystem32DefaultDllImportSearchPaths()
    {
        var attr = typeof(Vergil.Elevated.Program).Assembly
            .GetCustomAttributes(typeof(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute), inherit: false)
            .OfType<System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute>()
            .FirstOrDefault();

        Assert.NotNull(attr);
        Assert.Equal(System.Runtime.InteropServices.DllImportSearchPath.System32, attr.Paths);
    }

    [Fact]
    public void CpuMonitor_RejectsInvalidZeroReadingsEvenFromElevatedPayload_AndHandlesMissingPawnIo()
    {
        var monitor = new CpuMonitor();
        var inv = new CpuInventory("cpu:0", "Fixture CPU", "AMD", "x64", 4, 8, 3300, null, null, null, null, null,
            [new CpuCoreMapping(0, [0, 1])]);
        var now = DateTimeOffset.UtcNow;
        int errs = 0;

        // 1. Missing PawnIO prerequisite -> CPU temp & power remain unavailable
        var missingPawnIo = new AdvancedSensorSnapshotPayload(
            now, IsPawnIoAvailable: false,
            CpuTemperatureC: 55.0, CpuTemperatureSource: "LHM",
            CpuPackagePowerW: 25.0, CpuPowerSource: "LHM",
            CpuThermalThrottling: false, Gpus: [], StorageSmart: [], Fans: [], DiagnosticsNotes: []);

        CpuTelemetry resMissing = monitor.Sample(inv, now, missingPawnIo, ref errs);
        Assert.Null(resMissing.Temperature.Value);
        Assert.Equal(MetricAvailabilityState.Unsupported, resMissing.Temperature.Availability);
        Assert.Null(resMissing.PackagePower.Value);
        Assert.Equal(MetricAvailabilityState.Unsupported, resMissing.PackagePower.Availability);

        // 2. PawnIO reported available, but sensor emitted invalid 0.0 °C and 0.0 W -> MUST be rejected!
        var invalidZeroPayload = new AdvancedSensorSnapshotPayload(
            now, IsPawnIoAvailable: true,
            CpuTemperatureC: 0.0, CpuTemperatureSource: "Vergil.Elevated / LHM+PawnIO (Core (Tctl/Tdie))",
            CpuPackagePowerW: 0.0, CpuPowerSource: "Vergil.Elevated / LHM+PawnIO (Package)",
            CpuThermalThrottling: null, Gpus: [], StorageSmart: [], Fans: [], DiagnosticsNotes: []);

        CpuTelemetry resZero = monitor.Sample(inv, now, invalidZeroPayload, ref errs);
        Assert.Null(resZero.Temperature.Value);
        Assert.NotEqual(MetricAvailabilityState.Available, resZero.Temperature.Availability);
        Assert.Null(resZero.PackagePower.Value);
        Assert.NotEqual(MetricAvailabilityState.Available, resZero.PackagePower.Availability);

        // 3. Valid verified elevated CPU readings -> accepted cleanly!
        var validPayload = new AdvancedSensorSnapshotPayload(
            now, IsPawnIoAvailable: true,
            CpuTemperatureC: 63.5, CpuTemperatureSource: "Vergil.Elevated / LHM+PawnIO (Core (Tctl/Tdie))",
            CpuPackagePowerW: 22.4, CpuPowerSource: "Vergil.Elevated / LHM+PawnIO (Package)",
            CpuThermalThrottling: false, Gpus: [], StorageSmart: [], Fans: [], DiagnosticsNotes: []);

        CpuTelemetry resValid = monitor.Sample(inv, now, validPayload, ref errs);
        Assert.Equal(MetricAvailabilityState.Available, resValid.Temperature.Availability);
        Assert.Equal(63.5, resValid.Temperature.Value);
        Assert.Equal(MetricAvailabilityState.Available, resValid.PackagePower.Availability);
        Assert.Equal(22.4, resValid.PackagePower.Value);
        Assert.False(resValid.IsThermalThrottling);
    }

    [Fact]
    public void DefenderStatus_ClassifiesActive_Passive_ThirdPartyReplaced_AndDisabled_Accurately()
    {
        var defenderOnlyActive = new[] { new RegisteredAntivirusProduct("Windows Defender", true, true, true) };
        var thirdPartyActive = new[]
        {
            new RegisteredAntivirusProduct("Windows Defender", false, true, true),
            new RegisteredAntivirusProduct("ThirdParty AV", true, true, false)
        };

        var (sActive, _) = DefenderStatus.ClassifyState(true, true, true, "Normal", defenderOnlyActive);
        Assert.Equal(DefenderProtectionState.Active, sActive);

        var (sPassive, _) = DefenderStatus.ClassifyState(true, true, false, "Passive mode", thirdPartyActive);
        Assert.Equal(DefenderProtectionState.Passive, sPassive);

        // Defender disabled because third-party AV is active -> ReplacedByThirdParty (NOT misleading Disabled!)
        var (sReplaced, summaryReplaced) = DefenderStatus.ClassifyState(false, false, false, "Not running", thirdPartyActive);
        Assert.Equal(DefenderProtectionState.ReplacedByThirdParty, sReplaced);
        Assert.Contains("third-party", summaryReplaced, StringComparison.OrdinalIgnoreCase);

        // Defender disabled with NO active third-party AV -> Disabled
        var (sDisabled, _) = DefenderStatus.ClassifyState(false, false, false, "Not running",
            [new RegisteredAntivirusProduct("Windows Defender", false, true, true)]);
        Assert.Equal(DefenderProtectionState.Disabled, sDisabled);

        // Verify SecurityCenter2 bitmask decoding (0x060100 = disabled+uptodate; 0x041000 = enabled+uptodate; 0u = unknown)
        Assert.Equal(((bool?)false, (bool?)true), DefenderStatus.DecodeSecurityCenterProductState(393472u));
        Assert.Equal(((bool?)true, (bool?)true), DefenderStatus.DecodeSecurityCenterProductState(266240u));
        Assert.Equal(((bool?)null, (bool?)null), DefenderStatus.DecodeSecurityCenterProductState(0u));
    }

    [Fact]
    public void WebViewHostSecurity_ValidatesMonitoringModeAndDefenderActions()
    {
        using var modeController = new ElevatedHelperClient(
            helperExecutablePath: @"C:\Users\demo\Vergil.Elevated.exe",
            deploymentPolicy: new FakeDeploymentPolicy(false, "Untrusted path"),
            launcher: new FakeLauncher(ElevatedLaunchOutcome.DeniedByUser));

        var fakeDefender = new StubDefenderProvider();
        var security = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            monitoringService: null,
            modeController: modeController,
            defenderProvider: fakeDefender);

        // Invalid monitoring mode rejected
        using var badMode = JsonDocument.Parse(security.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"monitoring:setMode\",\"mode\":\"RootAdmin\"}"));
        Assert.False(badMode.RootElement.GetProperty("ok").GetBoolean());

        // Valid mode status check
        using var statusResp = JsonDocument.Parse(security.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"monitoring:getModeStatus\",\"requestId\":\"m1\"}"));
        Assert.True(statusResp.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("Standard", statusResp.RootElement.GetProperty("payload").GetProperty("activeMode").GetString());

        // Valid read-only Defender status
        using var defResp = JsonDocument.Parse(security.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"security:getDefenderStatus\",\"requestId\":\"d1\"}"));
        Assert.True(defResp.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("ReplacedByThirdParty", defResp.RootElement.GetProperty("payload").GetProperty("protectionState").GetString());
    }

    private sealed class StubDefenderProvider : IDefenderStatusProvider
    {
        public DefenderStatus GetDefenderStatus() =>
            new(DateTimeOffset.UtcNow, DefenderProtectionState.ReplacedByThirdParty,
                "Managed by third-party AV.", "Not running", false, false, false, false, false,
                null, null, null, null,
                [new RegisteredAntivirusProduct("ThirdParty AV", true, true, false)],
                "Fixture", false);
    }
}
