using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Vergil.Core.Contracts;
using Vergil.Core.Maintenance;
using Vergil.Core.Privilege;
using Vergil.Elevated;
using Vergil.Infrastructure.Maintenance;
using Vergil.Infrastructure.Privilege;
using Xunit;

namespace Vergil.Tests;

/// <summary>
/// Targeted regression suite for Task 011A-R1:
/// - R-011A-01: Atomic servicing directory protection & handle-bound identity binding (V-05)
/// - R-011A-02: Mandatory privileged mutation authorization & removal of permissive fallback (V-13)
/// - R-011A-03: Structured startup outcome & indeterminate privileged operation handling (V-13, V-15)
/// - R-011A-04: Managed side of shared ACL policy equivalence matrix (V-03)
/// - Additional V-14: Full ElevatedHelperClient lifecycle shutdown while awaiting an unresponsive peer
/// </summary>
public sealed class SecurityHardening011AR1Tests
{
    private const string TestSecret = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
    private const string UnrelatedUserSid = "S-1-5-21-1111111111-2222222222-3333333333-1009";

    // =========================================================================
    // R-011A-01 — Atomic servicing directory protection (V-05)
    // =========================================================================

    [Fact]
    public void R011A01_NewlyCreatedDirectory_ReceivesRestrictivePermissionsImmediatelyAtCreationTime()
    {
        // 1. Verify the production security descriptor builder produces a protected DACL granting ONLY Administrators + SYSTEM.
        byte[] prodSdBytes = WindowsServicingOutputDirectoryProtector.BuildProtectedDirectorySecurityDescriptor();
        Assert.NotNull(prodSdBytes);
        Assert.NotEmpty(prodSdBytes);

        var parsedProd = new RawSecurityDescriptor(prodSdBytes, 0);
        Assert.True((parsedProd.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0, "DACL must be protected from inheritance.");
        Assert.NotNull(parsedProd.DiscretionaryAcl);
        Assert.Equal(2, parsedProd.DiscretionaryAcl!.Count);
        foreach (GenericAce ace in parsedProd.DiscretionaryAcl)
        {
            var common = Assert.IsType<CommonAce>(ace);
            Assert.Equal(AceType.AccessAllowed, common.AceType);
            Assert.True(TrustedPrincipalPolicy.IsTrustedPrincipalSid(common.SecurityIdentifier.Value));
        }

        // 2. Real Win32 CreateDirectoryW(path, SECURITY_ATTRIBUTES) verification on an isolated temporary path:
        // Supply a protected DACL granting ONLY the current user + Administrators + SYSTEM (no Users/Everyone),
        // and verify via Win32 GetSecurityInfo immediately after creation that the restrictive DACL took effect atomically.
        string sandbox = Path.Combine(Path.GetTempPath(), $"vergil-r011a01-create-{Guid.NewGuid():N}");
        Directory.CreateDirectory(sandbox);
        string targetDir = Path.Combine(sandbox, "atomic-protected");

        try
        {
            var currentSid = WindowsIdentity.GetCurrent().User!;
            var dirSec = new DirectorySecurity();
            dirSec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            dirSec.AddAccessRule(new FileSystemAccessRule(
                currentSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            dirSec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            dirSec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            byte[] testSdBytes = dirSec.GetSecurityDescriptorBinaryForm();
            var win32Fs = new Win32ServicingDirectoryFileSystem();
            AtomicDirectoryCreateResult created = win32Fs.CreateDirectoryWithSecurityDescriptor(targetDir, testSdBytes);
            Assert.Equal(AtomicDirectoryCreateStatus.Created, created.Status);

            DirectoryHandleInspectionResult inspected = win32Fs.InspectDirectoryHandle(targetDir);
            Assert.True(inspected.Opened);
            Assert.True(inspected.IsDirectory);
            Assert.False(inspected.IsReparsePoint);
            Assert.True(inspected.SecurityDescriptor.IsReadable);
            Assert.True(inspected.SecurityDescriptor.HasDacl);
            Assert.NotEmpty(inspected.SecurityDescriptor.Aces);
            // Every Allow ACE must be strictly within {currentSid, Administrators, SYSTEM} — zero Users/Everyone ACEs!
            foreach (SecurityDescriptorAce ace in inspected.SecurityDescriptor.Aces.Where(a => a.IsAllowAce))
            {
                Assert.True(
                    string.Equals(ace.PrincipalSid, currentSid.Value, StringComparison.OrdinalIgnoreCase)
                    || TrustedPrincipalPolicy.IsTrustedPrincipalSid(ace.PrincipalSid),
                    $"Unexpected principal '{ace.PrincipalSid}' found on atomically created directory.");
            }
        }
        finally
        {
            try { Directory.Delete(sandbox, recursive: true); } catch { }
        }
    }

    [Fact]
    public void R011A01_ExistingCorrectlyProtectedDirectory_IsAcceptedWithoutModification()
    {
        string programData = @"C:\ProgramData";
        string vergilDir = @"C:\ProgramData\VERGIL";
        string servicingDir = @"C:\ProgramData\VERGIL\servicing";

        var fs = new ScriptedServicingDirectoryFs();
        fs.SetDir(@"C:\", CleanDriveRoot(), fileIndex: 10);
        fs.SetDir(programData, CleanProgramData(), fileIndex: 20);
        fs.SetDir(vergilDir, CleanTrustedAppDir(), fileIndex: 30);
        fs.SetDir(servicingDir, CleanTrustedAppDir(), fileIndex: 40);

        var protector = new WindowsServicingOutputDirectoryProtector(fs, programDataRoot: programData);
        VerifiedServicingDirectory verified = protector.EnsureAndValidateProtectedDirectory(servicingDir);

        Assert.Equal(servicingDir, verified.CanonicalPath, ignoreCase: true);
        Assert.Equal(40ul, verified.FileIndex);
        Assert.Equal(0, fs.CreateCreatedCount);
    }

    [Fact]
    public void R011A01_ExistingDirectoryWithTrustedOwnerButUnsafeAcl_IsRejectedWithoutModification()
    {
        string programData = @"C:\ProgramData";
        string vergilDir = @"C:\ProgramData\VERGIL";
        string servicingDir = @"C:\ProgramData\VERGIL\servicing";

        var unsafeAclTrustedOwner = new SecurityDescriptorSnapshot(true, TrustedPrincipalPolicy.BuiltinAdministratorsSid, true,
        [
            new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinAdministratorsSid, 0x001F01FFu, true, false),
            new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinUsersSid, 0x00000002u /* FILE_WRITE_DATA */, true, false)
        ]);

        var fs = new ScriptedServicingDirectoryFs();
        fs.SetDir(@"C:\", CleanDriveRoot(), fileIndex: 10);
        fs.SetDir(programData, CleanProgramData(), fileIndex: 20);
        fs.SetDir(vergilDir, CleanTrustedAppDir(), fileIndex: 30);
        fs.SetDir(servicingDir, unsafeAclTrustedOwner, fileIndex: 40);

        var protector = new WindowsServicingOutputDirectoryProtector(fs, programDataRoot: programData);
        var ex = Assert.Throws<InvalidOperationException>(() => protector.EnsureAndValidateProtectedDirectory(servicingDir));
        Assert.Contains("forbidden", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, fs.CreateCreatedCount);
        Assert.Same(unsafeAclTrustedOwner, fs.GetSnapshot(servicingDir));
    }

    [Fact]
    public void R011A01_UntrustedDirectory_IsRejectedWithoutModification()
    {
        string programData = @"C:\ProgramData";
        string vergilDir = @"C:\ProgramData\VERGIL";
        string servicingDir = @"C:\ProgramData\VERGIL\servicing";

        var untrustedOwner = new SecurityDescriptorSnapshot(true, UnrelatedUserSid, true,
        [
            new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinAdministratorsSid, 0x001F01FFu, true, false)
        ]);

        var fs = new ScriptedServicingDirectoryFs();
        fs.SetDir(@"C:\", CleanDriveRoot(), fileIndex: 10);
        fs.SetDir(programData, CleanProgramData(), fileIndex: 20);
        fs.SetDir(vergilDir, CleanTrustedAppDir(), fileIndex: 30);
        fs.SetDir(servicingDir, untrustedOwner, fileIndex: 40);

        var protector = new WindowsServicingOutputDirectoryProtector(fs, programDataRoot: programData);
        var ex = Assert.Throws<InvalidOperationException>(() => protector.EnsureAndValidateProtectedDirectory(servicingDir));
        Assert.Contains("owner", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, fs.CreateCreatedCount);
        Assert.Same(untrustedOwner, fs.GetSnapshot(servicingDir));
    }

    [Fact]
    public void R011A01_DirectorySubstitutionDuringProvisioning_AndBeforeCaptureFileCreation_IsRejectedSafely()
    {
        // Part A: Substitution detected during WindowsServicingOutputDirectoryProtector ancestor re-verification
        string programData = @"C:\ProgramData";
        string vergilDir = @"C:\ProgramData\VERGIL";
        string servicingDir = @"C:\ProgramData\VERGIL\servicing";

        var fs = new ScriptedServicingDirectoryFs();
        fs.SetDir(@"C:\", CleanDriveRoot(), fileIndex: 10);
        fs.SetDir(programData, CleanProgramData(), fileIndex: 20);
        fs.SetDir(vergilDir, CleanTrustedAppDir(), fileIndex: 30);
        fs.SetDir(servicingDir, CleanTrustedAppDir(), fileIndex: 40);
        // On second inspection of servicingDir, simulate directory replacement (different FileIndex!)
        fs.MutateFileIndexOnSecondInspection(servicingDir, newFileIndex: 9999);

        var protector = new WindowsServicingOutputDirectoryProtector(fs, programDataRoot: programData);
        var subEx = Assert.Throws<InvalidOperationException>(() => protector.EnsureAndValidateProtectedDirectory(servicingDir));
        Assert.Contains("identity changed", subEx.Message, StringComparison.OrdinalIgnoreCase);

        // Part B: Substitution between StartJob validation and ServicingProcessLauncher.StartDetached capture creation
        string tempDir = Path.Combine(Path.GetTempPath(), $"vergil-r011a01-sub-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");
        try
        {
            // Supply a mismatched VerifiedServicingDirectory (wrong FileIndex) simulating directory swap!
            var mismatchedIdentity = new VerifiedServicingDirectory(Path.GetFullPath(tempDir), VolumeSerialNumber: 1, FileIndex: 0xDEADBEEF);
            var ex = Assert.Throws<InvalidOperationException>(() =>
                ServicingProcessLauncher.StartDetached(
                    executablePath: pingExe,
                    arguments: "-n 1 127.0.0.1",
                    workingDirectory: Environment.SystemDirectory,
                    outputDirectory: tempDir,
                    jobId: "sub01",
                    applyRestrictiveFileAcl: false,
                    verifiedDirectory: mismatchedIdentity));
            Assert.Contains("identity", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(tempDir, "servicing-sub01.log")));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void R011A01_ConcurrentCreationOfUnexpectedDirectory_IsRejectedWithoutModification()
    {
        string programData = @"C:\ProgramData";
        string vergilDir = @"C:\ProgramData\VERGIL";
        string servicingDir = @"C:\ProgramData\VERGIL\servicing";

        var attackerRaceSd = new SecurityDescriptorSnapshot(true, UnrelatedUserSid, true,
        [
            new SecurityDescriptorAce(UnrelatedUserSid, 0x001F01FFu, true, false)
        ]);

        var fs = new ScriptedServicingDirectoryFs();
        fs.SetDir(@"C:\", CleanDriveRoot(), fileIndex: 10);
        fs.SetDir(programData, CleanProgramData(), fileIndex: 20);
        fs.SetDir(vergilDir, CleanTrustedAppDir(), fileIndex: 30);
        // servicingDir does NOT initially exist, but when CreateDirectoryWithSecurityDescriptor is called,
        // simulate a concurrent racer creating an attacker-owned directory (ERROR_ALREADY_EXISTS = 183)!
        fs.SimulateConcurrentRaceOnCreate(servicingDir, attackerRaceSd, raceFileIndex: 777);

        var protector = new WindowsServicingOutputDirectoryProtector(fs, programDataRoot: programData);
        var ex = Assert.Throws<InvalidOperationException>(() => protector.EnsureAndValidateProtectedDirectory(servicingDir));
        Assert.Contains("owner", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, fs.CreateCreatedCount);
    }

    [Fact]
    public void R011A01_SecurityConfigurationFailure_PreventsServicingProcessStartup()
    {
        string programData = @"C:\ProgramData";
        string servicingDir = @"C:\ProgramData\VERGIL\servicing";

        var fs = new ScriptedServicingDirectoryFs();
        fs.SetDir(@"C:\", CleanDriveRoot(), fileIndex: 10);
        fs.SetDir(programData, CleanProgramData(), fileIndex: 20);
        fs.FailCreateWithError(@"C:\ProgramData\VERGIL", win32Error: 5, "Access denied");

        var protector = new WindowsServicingOutputDirectoryProtector(fs, programDataRoot: programData);
        int starterCalls = 0;
        using var runner = new ElevatedDiagnosticRunner(
            servicingLogDirectory: servicingDir,
            externalServicingActiveCheck: () => false,
            directoryProtector: protector,
            detachedStarter: (_, _, _, _, _) =>
            {
                starterCalls++;
                throw new InvalidOperationException("Must not be called when security configuration fails");
            },
            applyRestrictiveCaptureFileAcl: false);

        Assert.Throws<InvalidOperationException>(() => runner.StartJob(PrivilegedOperations.MaintDismStartComponentCleanup, null));
        Assert.Equal(0, starterCalls);
    }

    // =========================================================================
    // R-011A-02 — Mandatory privileged mutation authorization (V-13)
    // =========================================================================

    [Fact]
    public void R011A02_MissingAuthorizer_RejectsPrivilegedMutation_AndNeverInvokesElevatedClient()
    {
        var elevated = new RecordingMutationElevatedClient();
        using var service = new MaintenanceService(elevated, mutationAuthorizer: null);

        MaintenanceExecuteResponse resp = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.SfcScanNow, Confirmed: true));

        Assert.False(resp.Started);
        Assert.Contains("native host authorization", resp.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, elevated.ScopedStartCalls);
        Assert.Equal(0, elevated.EnsureDiagnosticsCalls);
        Assert.Equal(0, elevated.DiagnosticStartCalls);
    }

    [Fact]
    public void R011A02_AuthorizerDeniesConsent_RejectsPrivilegedMutation_AndNeverInvokesElevatedClient()
    {
        var elevated = new RecordingMutationElevatedClient();
        var auth = new StubAuthorizer(() => false);
        using var service = new MaintenanceService(elevated, mutationAuthorizer: auth);

        MaintenanceExecuteResponse resp = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.DismRestoreHealth, Confirmed: true));

        Assert.False(resp.Started);
        Assert.Equal(1, auth.Calls);
        Assert.Equal(0, elevated.ScopedStartCalls);
        Assert.Equal(0, elevated.EnsureDiagnosticsCalls);
        Assert.Equal(0, elevated.DiagnosticStartCalls);
    }

    [Fact]
    public void R011A02_AuthorizerThrowsException_FailsClosed_AndNeverInvokesElevatedClient()
    {
        var elevated = new RecordingMutationElevatedClient();
        var auth = new StubAuthorizer(() => throw new InvalidOperationException("Native dialog host unavailable"));
        using var service = new MaintenanceService(elevated, mutationAuthorizer: auth);

        MaintenanceExecuteResponse resp = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.DismStartComponentCleanup, Confirmed: true));

        Assert.False(resp.Started);
        Assert.Equal(1, auth.Calls);
        Assert.Equal(0, elevated.ScopedStartCalls);
        Assert.Equal(0, elevated.EnsureDiagnosticsCalls);
        Assert.Equal(0, elevated.DiagnosticStartCalls);
    }

    [Fact]
    public async Task R011A02_AuthorizerGrantsConsent_InvokesDedicatedScopedMutationOnly()
    {
        var elevated = new RecordingMutationElevatedClient
        {
            NextScopedResult = op => new PrivilegedOperationStartResult(
                PrivilegedOperationStartOutcome.Started,
                Operation: op,
                RequestId: "req-grant-1",
                AttemptedAtUtc: DateTimeOffset.UtcNow,
                Session: new CompletingScopedSession(op),
                Payload: new ElevatedDiagnosticJobStartPayload("11112222333344445555666677778888", op, true, DateTimeOffset.UtcNow),
                RequestTransmissionAttempted: true)
        };
        var auth = new StubAuthorizer(() => true);
        using var service = new MaintenanceService(elevated, mutationAuthorizer: auth);

        MaintenanceExecuteResponse resp = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.DismStartComponentCleanup, Confirmed: true));

        Assert.True(resp.Started);
        await WaitForMaintenanceIdleAsync(service);

        Assert.Equal(1, auth.Calls);
        Assert.Equal(1, elevated.ScopedStartCalls);
        Assert.Equal(0, elevated.EnsureDiagnosticsCalls);
        Assert.Equal(0, elevated.DiagnosticStartCalls);
        Assert.Equal(MaintenanceOperationStatus.Completed,
            service.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.DismStartComponentCleanup].Status);
    }

    [Fact]
    public void R011A02_FrontendConfirmationWithoutNativeAuthorization_IsRejected()
    {
        var elevated = new RecordingMutationElevatedClient();
        using var service = new MaintenanceService(elevated, mutationAuthorizer: null);

        // Frontend passes Confirmed=true, yet native authorizer is absent -> MUST fail closed.
        MaintenanceExecuteResponse resp = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.DismStartComponentCleanup, Confirmed: true));

        Assert.False(resp.Started);
        Assert.Equal(0, elevated.ScopedStartCalls);
        Assert.Equal(0, elevated.DiagnosticStartCalls);
    }

    [Fact]
    public async Task R011A02_ScopedSessionCreationFailure_DoesNotFallbackToReadOnlySession()
    {
        var elevated = new RecordingMutationElevatedClient
        {
            IsConnected = true, // Simulate an already-connected read-only session!
            NextScopedResult = op => new PrivilegedOperationStartResult(
                PrivilegedOperationStartOutcome.NotStarted,
                Operation: op,
                RequestId: "req-fail-1",
                AttemptedAtUtc: DateTimeOffset.UtcNow,
                Error: "UAC elevation was cancelled by the user.")
        };
        var auth = new StubAuthorizer(() => true);
        using var service = new MaintenanceService(elevated, mutationAuthorizer: auth);

        MaintenanceExecuteResponse resp = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.SfcScanNow, Confirmed: true));

        Assert.True(resp.Started);
        await WaitForMaintenanceIdleAsync(service);

        Assert.Equal(1, elevated.ScopedStartCalls);
        Assert.Equal(0, elevated.EnsureDiagnosticsCalls);
        Assert.Equal(0, elevated.DiagnosticStartCalls);
        MaintenanceExecutionResult res = service.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.SfcScanNow];
        Assert.Equal(MaintenanceOperationStatus.Failed, res.Status);
    }

    [Fact]
    public void R011A02_ElevatedHelperClient_RefusesMutatingOperationsOnReadOnlyDiagnosticPath()
    {
        using var client = new ElevatedHelperClient(
            helperExecutablePath: @"C:\Program Files\VERGIL\Elevated\Vergil.Launcher.exe",
            deploymentPolicy: new AlwaysTrustedPolicy(),
            environmentPolicy: new AlwaysSafeEnvPolicy());

        bool started = client.TryStartDiagnosticJob(
            PrivilegedOperations.MaintSfcScanNow,
            volumeLetter: null,
            out ElevatedDiagnosticJobStartPayload? payload,
            out string? error);

        Assert.False(started);
        Assert.Null(payload);
        Assert.Contains("dedicated operation-scoped", error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task R011A02_NonPrivilegedMaintenance_RemainsUnaffectedWithoutMutationAuthorizer()
    {
        var elevated = new RecordingMutationElevatedClient();
        var fakeRecycle = new SimpleRecycleBinProvider(items: 2, bytes: 4096);
        using var service = new MaintenanceService(elevated, recycleBinProvider: fakeRecycle, mutationAuthorizer: null);

        MaintenancePreviewResponse prev = service.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
        Assert.True(prev.Ok);

        MaintenanceExecuteResponse exec = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: prev.RecycleBinPreview!.PreviewId));
        Assert.True(exec.Started);
        await WaitForMaintenanceIdleAsync(service);

        Assert.Equal(1, fakeRecycle.EmptyCalls);
        Assert.Equal(MaintenanceOperationStatus.Completed,
            service.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty].Status);
        Assert.Equal(0, elevated.ScopedStartCalls);
    }

    // =========================================================================
    // R-011A-03 — Indeterminate privileged operation startup (V-13, V-15)
    // =========================================================================

    [Fact]
    public void R011A03_FailureBeforeRequestTransmission_IsClassifiedAsNotStarted()
    {
        var exchange = new PipeExchangeResult(
            Succeeded: false,
            Response: null,
            VerifiedServerPid: 0,
            FailureStage: "PipeConnectFailed",
            RequestId: "req-pre-1",
            RequestTransmissionAttempted: false);

        PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
            PrivilegedOperations.MaintSfcScanNow,
            exchange.RequestId!,
            DateTimeOffset.UtcNow,
            exchange,
            session: null,
            out bool shouldDispose);

        Assert.Equal(PrivilegedOperationStartOutcome.NotStarted, classified.Outcome);
        Assert.Null(classified.Payload);
        Assert.True(shouldDispose);
    }

    [Fact]
    public void R011A03_UncertainPartialRequestTransmission_IsClassifiedAsIndeterminate()
    {
        var exchange = new PipeExchangeResult(
            Succeeded: false,
            Response: null,
            VerifiedServerPid: 4242,
            FailureStage: "WriteTimedOut",
            RequestId: "req-partial-1",
            RequestTransmissionAttempted: true);

        PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
            PrivilegedOperations.MaintDismRestoreHealth,
            exchange.RequestId!,
            DateTimeOffset.UtcNow,
            exchange,
            session: null,
            out bool shouldDispose);

        Assert.Equal(PrivilegedOperationStartOutcome.Indeterminate, classified.Outcome);
        Assert.Null(classified.Payload);
        Assert.True(shouldDispose);
        Assert.Contains("WriteTimedOut", classified.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task R011A03_WorkerReceivesRequestAndResponseIsLost_IsClassifiedAsIndeterminate()
    {
        var verifier = CreateLoopbackVerifier();
        string pipeName = $"vergil-elevated-r011a03-lost-{Guid.NewGuid():N}";
        Task server = Task.Run(async () =>
        {
            await using var s = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await s.WaitForConnectionAsync();
            _ = await PrivilegedIpcFraming.ReadFrameAsync(s, PrivilegedIpcFraming.MaxRequestBytes, TimeSpan.FromSeconds(2));
            // Disconnect immediately without writing any response!
        });

        PipeExchangeResult exchange = await ElevatedPipeTransport.SendRequestAsync(
            pipeName, TestSecret, PrivilegedOperations.MaintSfcScanNow, verifier, readTimeout: TimeSpan.FromSeconds(2));
        await server.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(exchange.RequestTransmissionAttempted);
        PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
            PrivilegedOperations.MaintSfcScanNow,
            exchange.RequestId!,
            DateTimeOffset.UtcNow,
            exchange,
            session: null,
            out _);
        Assert.Equal(PrivilegedOperationStartOutcome.Indeterminate, classified.Outcome);
    }

    [Fact]
    public async Task R011A03_WorkerStartsInertSimulatedOperationBeforeDisconnecting_MapsToPendingReconciliationWithoutKillingChild()
    {
        string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");
        Process? inertChild = null;
        var verifier = CreateLoopbackVerifier();
        string pipeName = $"vergil-elevated-r011a03-inert-{Guid.NewGuid():N}";

        Task server = Task.Run(async () =>
        {
            await using var s = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await s.WaitForConnectionAsync();
            IpcFrameReadResult req = await PrivilegedIpcFraming.ReadFrameAsync(s, PrivilegedIpcFraming.MaxRequestBytes, TimeSpan.FromSeconds(2));
            if (req.Status == IpcFrameReadStatus.Ok)
            {
                // Worker launches an inert child process and then crashes/disconnects before sending startup ack!
                inertChild = Process.Start(new ProcessStartInfo
                {
                    FileName = pingExe,
                    Arguments = "-n 3 127.0.0.1",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            }
            // Drop pipe without replying.
        });

        PipeExchangeResult exchange = await ElevatedPipeTransport.SendRequestAsync(
            pipeName, TestSecret, PrivilegedOperations.MaintDismStartComponentCleanup, verifier, readTimeout: TimeSpan.FromSeconds(2));
        await server.WaitAsync(TimeSpan.FromSeconds(3));

        PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
            PrivilegedOperations.MaintDismStartComponentCleanup,
            exchange.RequestId!,
            DateTimeOffset.UtcNow,
            exchange,
            session: null,
            out _);
        Assert.Equal(PrivilegedOperationStartOutcome.Indeterminate, classified.Outcome);
        Assert.Null(classified.Payload);

        // Feed this exact indeterminate result through MaintenanceService and verify full state semantics!
        var elevated = new RecordingMutationElevatedClient
        {
            NextScopedResult = _ => classified
        };
        using var service = new MaintenanceService(elevated, mutationAuthorizer: new StubAuthorizer(() => true));

        MaintenanceExecuteResponse exec = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.DismStartComponentCleanup, Confirmed: true));
        Assert.True(exec.Started);
        await WaitForMaintenanceIdleAsync(service);

        MaintenanceExecutionResult result = service.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.DismStartComponentCleanup];
        Assert.Equal(MaintenanceOperationStatus.PendingReconciliation, result.Status);
        Assert.Contains("still be running", result.Summary, StringComparison.OrdinalIgnoreCase);

        DetachedServicingReconciliationRecord rec = Assert.Single(service.GetUnresolvedDetachedOperations());
        Assert.True(rec.StartupIndeterminate);
        Assert.Null(rec.JobId);
        Assert.Null(rec.DetachedProcessId);
        Assert.Equal(exchange.RequestId, rec.RequestId);

        // Inert child must NOT have been killed; let it finish cleanly.
        Assert.NotNull(inertChild);
        Assert.True(inertChild!.WaitForExit(8000));
        Assert.Equal(0, inertChild.ExitCode);
        inertChild.Dispose();
    }

    [Fact]
    public async Task R011A03_StartupResponseTimeout_IsClassifiedAsIndeterminate()
    {
        var verifier = CreateLoopbackVerifier();
        string pipeName = $"vergil-elevated-r011a03-timeout-{Guid.NewGuid():N}";
        using var release = new ManualResetEventSlim(false);
        Task server = Task.Run(async () =>
        {
            await using var s = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await s.WaitForConnectionAsync();
            _ = await PrivilegedIpcFraming.ReadFrameAsync(s, PrivilegedIpcFraming.MaxRequestBytes, TimeSpan.FromSeconds(2));
            release.Wait(TimeSpan.FromSeconds(5));
        });

        PipeExchangeResult exchange = await ElevatedPipeTransport.SendRequestAsync(
            pipeName, TestSecret, PrivilegedOperations.MaintSfcScanNow, verifier, readTimeout: TimeSpan.FromMilliseconds(250));
        release.Set();
        await server.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(exchange.RequestTransmissionAttempted);
        PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
            PrivilegedOperations.MaintSfcScanNow,
            exchange.RequestId!,
            DateTimeOffset.UtcNow,
            exchange,
            session: null,
            out _);
        Assert.Equal(PrivilegedOperationStartOutcome.Indeterminate, classified.Outcome);
    }

    [Fact]
    public async Task R011A03_InvalidResponseAuthenticationAfterDispatch_IsClassifiedAsIndeterminate()
    {
        var verifier = CreateLoopbackVerifier();
        string pipeName = $"vergil-elevated-r011a03-badhmac-{Guid.NewGuid():N}";
        Task server = RunSingleShotServerAsync(pipeName, req =>
        {
            string payloadJson = JsonSerializer.Serialize(
                new ElevatedDiagnosticJobStartPayload("0123456789abcdef0123456789abcdef", req.Operation, true, DateTimeOffset.UtcNow),
                PrivilegedJson.SerializerOptions);
            // Sign with the WRONG secret -> invalid response HMAC!
            return BuildSignedResponse(
                "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF",
                req.Operation,
                ok: true,
                requestId: req.RequestId,
                payloadJson: payloadJson);
        });

        PipeExchangeResult exchange = await ElevatedPipeTransport.SendRequestAsync(
            pipeName, TestSecret, PrivilegedOperations.MaintSfcScanNow, verifier, readTimeout: TimeSpan.FromSeconds(2));
        await server.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(exchange.Succeeded);
        Assert.True(exchange.RequestTransmissionAttempted);
        Assert.Contains("auth", exchange.FailureStage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
            PrivilegedOperations.MaintSfcScanNow,
            exchange.RequestId!,
            DateTimeOffset.UtcNow,
            exchange,
            session: null,
            out _);
        Assert.Equal(PrivilegedOperationStartOutcome.Indeterminate, classified.Outcome);
    }

    [Fact]
    public async Task R011A03_ResponseCorrelationMismatchAfterDispatch_IsClassifiedAsIndeterminate()
    {
        var verifier = CreateLoopbackVerifier();
        string pipeName = $"vergil-elevated-r011a03-mismatch-{Guid.NewGuid():N}";
        Task server = RunSingleShotServerAsync(pipeName, req =>
        {
            string payloadJson = JsonSerializer.Serialize(
                new ElevatedDiagnosticJobStartPayload("0123456789abcdef0123456789abcdef", req.Operation, true, DateTimeOffset.UtcNow),
                PrivilegedJson.SerializerOptions);
            // Valid secret, but WRONG RequestId correlation!
            return BuildSignedResponse(
                TestSecret,
                req.Operation,
                ok: true,
                requestId: "wrong-request-id-999999",
                payloadJson: payloadJson);
        });

        PipeExchangeResult exchange = await ElevatedPipeTransport.SendRequestAsync(
            pipeName, TestSecret, PrivilegedOperations.MaintSfcScanNow, verifier, readTimeout: TimeSpan.FromSeconds(2));
        await server.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(exchange.Succeeded);
        Assert.True(exchange.RequestTransmissionAttempted);
        PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
            PrivilegedOperations.MaintSfcScanNow,
            exchange.RequestId!,
            DateTimeOffset.UtcNow,
            exchange,
            session: null,
            out _);
        Assert.Equal(PrivilegedOperationStartOutcome.Indeterminate, classified.Outcome);
    }

    [Fact]
    public async Task R011A03_SuccessfulAuthenticatedStartup_IsClassifiedAsStarted()
    {
        var verifier = CreateLoopbackVerifier();
        string pipeName = $"vergil-elevated-r011a03-ok-{Guid.NewGuid():N}";
        Task server = RunSingleShotServerAsync(pipeName, req =>
        {
            string payloadJson = JsonSerializer.Serialize(
                new ElevatedDiagnosticJobStartPayload("fedcba9876543210fedcba9876543210", req.Operation, true, DateTimeOffset.UtcNow),
                PrivilegedJson.SerializerOptions);
            return BuildSignedResponse(TestSecret, req.Operation, ok: true, requestId: req.RequestId, payloadJson: payloadJson);
        });

        PipeExchangeResult exchange = await ElevatedPipeTransport.SendRequestAsync(
            pipeName, TestSecret, PrivilegedOperations.MaintDismRestoreHealth, verifier, readTimeout: TimeSpan.FromSeconds(2));
        await server.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(exchange.Succeeded);
        var fakeSession = new CompletingScopedSession(PrivilegedOperations.MaintDismRestoreHealth);
        PrivilegedOperationStartResult classified = ElevatedPipeTransport.ClassifyScopedMutationStartExchange(
            PrivilegedOperations.MaintDismRestoreHealth,
            exchange.RequestId!,
            DateTimeOffset.UtcNow,
            exchange,
            session: fakeSession,
            out bool shouldDispose);
        Assert.Equal(PrivilegedOperationStartOutcome.Started, classified.Outcome);
        Assert.False(shouldDispose);
        Assert.Same(fakeSession, classified.Session);
        Assert.NotNull(classified.Payload);
        Assert.Equal("fedcba9876543210fedcba9876543210", classified.Payload!.JobId);
        Assert.Null(classified.Error);
    }

    [Fact]
    public async Task R011A03_PendingWithUnknownJobId_BlocksAdditionalIncompatibleServicing_NoAutoRetry_AndAccurateUiRepresentation()
    {
        var elevated = new RecordingMutationElevatedClient
        {
            NextScopedResult = op => new PrivilegedOperationStartResult(
                PrivilegedOperationStartOutcome.Indeterminate,
                Operation: op,
                RequestId: "indet-req-abc123",
                AttemptedAtUtc: DateTimeOffset.UtcNow,
                Error: "Response timed out after request transmission.",
                RequestTransmissionAttempted: true)
        };
        var fakeRecycle = new SimpleRecycleBinProvider(items: 1, bytes: 100);
        using var service = new MaintenanceService(
            elevated,
            recycleBinProvider: fakeRecycle,
            mutationAuthorizer: new StubAuthorizer(() => true));

        // 1. Trigger first servicing op -> becomes Indeterminate -> PendingReconciliation (with NO automatic retry!)
        MaintenanceExecuteResponse first = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.SfcScanNow, Confirmed: true));
        Assert.True(first.Started);
        await WaitForMaintenanceIdleAsync(service);

        Assert.Equal(1, elevated.ScopedStartCalls); // Zero automatic retries!
        MaintenanceExecutionResult pendingResult = service.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.SfcScanNow];
        Assert.Equal(MaintenanceOperationStatus.PendingReconciliation, pendingResult.Status);
        Assert.Contains("may still be running", pendingResult.Summary, StringComparison.OrdinalIgnoreCase);

        DetachedServicingReconciliationRecord rec = Assert.Single(service.GetUnresolvedDetachedOperations());
        Assert.Null(rec.JobId);
        Assert.Null(rec.DetachedProcessId);
        Assert.True(rec.StartupIndeterminate);
        Assert.Equal("indet-req-abc123", rec.RequestId);

        // 2. Additional incompatible servicing operation MUST be blocked while unresolved operation remains pending!
        MaintenanceExecuteResponse blocked = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.DismRestoreHealth, Confirmed: true));
        Assert.False(blocked.Started);
        Assert.Contains("PendingReconciliation", blocked.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, elevated.ScopedStartCalls); // Still 1 — never dispatched!

        // 3. Non-servicing local cleanup (Recycle Bin) is NOT incompatible and remains allowed!
        MaintenancePreviewResponse rbPrev = service.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
        MaintenanceExecuteResponse rbExec = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: rbPrev.RecycleBinPreview!.PreviewId));
        Assert.True(rbExec.Started);
        await WaitForMaintenanceIdleAsync(service);
        Assert.Equal(1, fakeRecycle.EmptyCalls);

        // 4. Verify UI EN/IT translation strings explicitly communicate PendingReconciliation ("may still be running").
        string translationsPath = Path.Combine(FindRepoRoot(), "src", "vergil-ui", "src", "i18n", "translations.ts");
        string translations = File.ReadAllText(translationsPath);
        Assert.Contains("'maintenance.status.PendingReconciliation': 'Pending reconciliation (may still be running)'", translations, StringComparison.Ordinal);
        Assert.Contains("'maintenance.status.PendingReconciliation': 'In attesa di riconciliazione (potrebbe essere ancora in esecuzione)'", translations, StringComparison.Ordinal);
    }

    // =========================================================================
    // R-011A-04 — Managed ACL policy equivalence against shared fixture matrix
    // =========================================================================

    [Fact]
    public void R011A04_ManagedValidator_MatchesEveryRowOfSharedAclPolicyMatrix()
    {
        string matrixPath = Path.Combine(FindRepoRoot(), "tests", "Fixtures", "acl_policy_matrix.tsv");
        Assert.True(File.Exists(matrixPath), $"Shared ACL policy matrix missing at {matrixPath}");

        var reader = new WindowsSecurityDescriptorReader();
        int rowCount = 0;

        foreach (string rawLine in File.ReadAllLines(matrixPath))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
            {
                continue;
            }

            string[] parts = line.Split('\t');
            Assert.True(parts.Length >= 5, $"Malformed matrix row: {line}");

            string id = parts[0];
            SecurityDescriptorScope scope = Enum.Parse<SecurityDescriptorScope>(parts[1], ignoreCase: false);
            bool expectedAllow = parts[2] switch
            {
                "ALLOW" => true,
                "REJECT" => false,
                _ => throw new InvalidOperationException($"Unknown Expected column '{parts[2]}' on row '{id}'.")
            };
            string sddl = parts[3];
            string desc = parts[4];
            rowCount++;

            SecurityDescriptorSnapshot snapshot = reader.ReadSddlSecurityDescriptor(sddl);
            Assert.DoesNotContain(
                "ConvertStringSecurityDescriptorToSecurityDescriptorW failed",
                snapshot.ReadError ?? string.Empty,
                StringComparison.OrdinalIgnoreCase);

            SecurityDescriptorEvaluationResult result = TrustedPrincipalPolicy.Evaluate(snapshot, scope, id);
            Assert.True(
                result.IsTrusted == expectedAllow,
                $"Managed matrix mismatch on [{id}] ({desc}): scope={scope}, expectedAllow={expectedAllow}, actual={result.IsTrusted}, reason='{result.FailureReason}'");
        }

        Assert.True(rowCount >= 35, $"Expected at least 35 shared matrix rows, evaluated {rowCount}.");
    }

    // =========================================================================
    // Additional V-14 — Full ElevatedHelperClient lifecycle shutdown test
    // =========================================================================

    [Fact]
    public async Task V14_ElevatedHelperClient_DisposeCancelsPendingCallOnUnresponsivePeer_WithoutDeadlockAndWithDeterministicCleanup()
    {
        string tempTokenRoot = Path.Combine(Path.GetTempPath(), $"vergil-v14-client-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempTokenRoot);
        var tokenStore = new WindowsBootstrapTokenStore(tempTokenRoot);
        var verifier = CreateLoopbackVerifier();
        string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");

        using var serverConnectedFirst = new ManualResetEventSlim(false);
        using var serverStalledOnSample = new ManualResetEventSlim(false);
        using var releaseStalledServer = new ManualResetEventSlim(false);
        Task? pipeServerTask = null;
        Process? inertLauncherProc = null;

        try
        {
            var launcher = new LiveLoopbackHandshakeLauncher(
                onLaunch: (pipeName, tokenFilePath) =>
                {
                    string secret = File.ReadAllText(tokenFilePath).Trim();
                    pipeServerTask = Task.Run(async () =>
                    {
                        // Connection 1: Authenticate initial Ping handshake cleanly so SetMode(Advanced) connects!
                        await using (var s1 = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
                        {
                            await s1.WaitForConnectionAsync();
                            IpcFrameReadResult frame = await PrivilegedIpcFraming.ReadFrameAsync(s1, PrivilegedIpcFraming.MaxRequestBytes, TimeSpan.FromSeconds(5));
                            PrivilegedRequest req = JsonSerializer.Deserialize<PrivilegedRequest>(frame.Payload!, PrivilegedJson.DeserializerOptions)!;
                            PrivilegedResponse pong = BuildSignedResponse(secret, req.Operation, ok: true, requestId: req.RequestId);
                            string pongJson = JsonSerializer.Serialize(pong, PrivilegedJson.SerializerOptions);
                            await PrivilegedIpcFraming.WriteFrameAsync(s1, pongJson, PrivilegedIpcFraming.MaxResponseBytes, TimeSpan.FromSeconds(5));
                            serverConnectedFirst.Set();
                            await Task.Delay(100);
                        }

                        // Connection 2: Accept SampleAdvancedSensors request and STALL indefinitely (unresponsive IPC peer)!
                        await using (var s2 = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
                        {
                            await s2.WaitForConnectionAsync();
                            _ = await PrivilegedIpcFraming.ReadFrameAsync(s2, PrivilegedIpcFraming.MaxRequestBytes, TimeSpan.FromSeconds(5));
                            serverStalledOnSample.Set();
                            releaseStalledServer.Wait(TimeSpan.FromSeconds(10));
                        }
                    });

                    inertLauncherProc = Process.Start(new ProcessStartInfo
                    {
                        FileName = pingExe,
                        Arguments = "-n 15 127.0.0.1",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    })!;
                    return new ElevatedLaunchResult(ElevatedLaunchOutcome.Started, inertLauncherProc);
                });

            using var client = new ElevatedHelperClient(
                helperExecutablePath: @"C:\Program Files\VERGIL\Elevated\Vergil.Launcher.exe",
                deploymentPolicy: new AlwaysTrustedPolicy(),
                launcher: launcher,
                environmentPolicy: new AlwaysSafeEnvPolicy(),
                tokenStore: tokenStore,
                serverIdentityVerifier: verifier,
                connectTimeout: TimeSpan.FromSeconds(3),
                writeTimeout: TimeSpan.FromSeconds(3),
                readTimeout: TimeSpan.FromSeconds(30)); // Deliberately long read timeout to prove Dispose cancels BEFORE timeout!

            // 1. Connect full ElevatedHelperClient in Advanced mode (real token store + real pipe + real HMAC handshake).
            MonitoringModeStatus status = client.SetMode(new MonitoringModeChangeRequest(MonitoringMode.Advanced, AllowActiveGpuPolling: false));
            Assert.Equal(MonitoringMode.Advanced, status.ActiveMode);
            Assert.True(client.IsElevatedHelperConnected);
            Assert.True(serverConnectedFirst.Wait(TimeSpan.FromSeconds(3)));

            // Bootstrap token file MUST already be cleaned up after handshake!
            Assert.Empty(Directory.GetFiles(tempTokenRoot, "token-*.tmp"));

            // 2. Start a blocking IPC request on a background thread that holds _sync while waiting on the unresponsive server.
            Task<AdvancedSensorSnapshotPayload?> pendingSampleTask = Task.Run(() =>
                client.TrySampleAdvancedSensors());

            Assert.True(serverStalledOnSample.Wait(TimeSpan.FromSeconds(4)), "Server did not receive pending sensor request.");

            // 3. Call client.Dispose() while pendingSampleTask is blocked inside _sync awaiting the stalled peer!
            // Because Dispose() cancels _disposeCts BEFORE acquiring _sync, this must unwind promptly without deadlocking.
            var sw = Stopwatch.StartNew();
            client.Dispose();
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(2500), $"ElevatedHelperClient.Dispose() took too long ({sw.Elapsed}); possible deadlock or unbounded wait.");
            AdvancedSensorSnapshotPayload? sampleResult = await pendingSampleTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Null(sampleResult);
            Assert.False(client.IsElevatedHelperConnected);

            // 4. Deterministic resource cleanup: no leftover token files.
            Assert.Empty(Directory.GetFiles(tempTokenRoot, "token-*.tmp"));
        }
        finally
        {
            releaseStalledServer.Set();
            if (pipeServerTask is not null)
            {
                try { await pipeServerTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            }
            if (inertLauncherProc is not null)
            {
                try { if (!inertLauncherProc.HasExited) inertLauncherProc.Kill(); } catch { }
                try { inertLauncherProc.Dispose(); } catch { }
            }
            try { Directory.Delete(tempTokenRoot, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // Helpers & Deterministic Test Doubles
    // =========================================================================

    private static PrivilegedResponse BuildSignedResponse(
        string secret,
        string operation,
        bool ok,
        string? requestId,
        string? payloadJson = null,
        string? error = null,
        int? serverPid = null)
    {
        int pid = serverPid ?? Environment.ProcessId;
        string proof = PrivilegedIpcAuthenticator.ComputeResponseProof(
            secret, operation, ok, requestId, error, payloadJson, pid);
        return new PrivilegedResponse(operation, ok, requestId, error, payloadJson, pid, proof);
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Vergil.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Unable to locate Vergil.slnx repository root.");
    }

    private static WindowsPipeServerIdentityVerifier CreateLoopbackVerifier()
    {
        var userSid = WindowsIdentity.GetCurrent().User!;
        return new WindowsPipeServerIdentityVerifier(
            expectedServerImagePath: Environment.ProcessPath,
            allowedOwnerSids: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { userSid.Value },
            rejectSameProcessAsServer: false);
    }

    private static Task RunSingleShotServerAsync(string pipeName, Func<PrivilegedRequest, PrivilegedResponse> buildResponse)
    {
        return Task.Run(async () =>
        {
            await using var s = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await s.WaitForConnectionAsync();
            IpcFrameReadResult frame = await PrivilegedIpcFraming.ReadFrameAsync(s, PrivilegedIpcFraming.MaxRequestBytes, TimeSpan.FromSeconds(2));
            if (frame.Status != IpcFrameReadStatus.Ok || frame.Payload is null) return;
            PrivilegedRequest req = JsonSerializer.Deserialize<PrivilegedRequest>(frame.Payload, PrivilegedJson.DeserializerOptions)!;
            PrivilegedResponse resp = buildResponse(req);
            string respJson = JsonSerializer.Serialize(resp, PrivilegedJson.SerializerOptions);
            await PrivilegedIpcFraming.WriteFrameAsync(s, respJson, PrivilegedIpcFraming.MaxResponseBytes, TimeSpan.FromSeconds(2));
            await Task.Delay(80);
        });
    }

    private static async Task WaitForMaintenanceIdleAsync(IMaintenanceService service)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && service.GetStateSnapshot().Progress.IsRunning)
        {
            await Task.Delay(25);
        }
        Assert.False(service.GetStateSnapshot().Progress.IsRunning);
    }

    private static SecurityDescriptorSnapshot CleanDriveRoot() => new(true, TrustedPrincipalPolicy.TrustedInstallerSid, true,
    [
        new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinAdministratorsSid, 0x001F01FFu, true, false),
        new SecurityDescriptorAce(TrustedPrincipalPolicy.LocalSystemSid, 0x001F01FFu, true, false),
        new SecurityDescriptorAce(TrustedPrincipalPolicy.AuthenticatedUsersSid, 0x00000004u, true, false)
    ]);

    private static SecurityDescriptorSnapshot CleanProgramData() => new(true, TrustedPrincipalPolicy.LocalSystemSid, true,
    [
        new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinAdministratorsSid, 0x001F01FFu, true, false),
        new SecurityDescriptorAce(TrustedPrincipalPolicy.LocalSystemSid, 0x001F01FFu, true, false),
        new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinUsersSid, 0x00000116u, true, false)
    ]);

    private static SecurityDescriptorSnapshot CleanTrustedAppDir() => new(true, TrustedPrincipalPolicy.BuiltinAdministratorsSid, true,
    [
        new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinAdministratorsSid, 0x001F01FFu, true, false),
        new SecurityDescriptorAce(TrustedPrincipalPolicy.LocalSystemSid, 0x001F01FFu, true, false)
    ]);

    private sealed class ScriptedServicingDirectoryFs : IServicingDirectoryFileSystem
    {
        private sealed class Entry
        {
            public required SecurityDescriptorSnapshot Snapshot;
            public required ulong FileIndex;
            public int InspectCount;
            public ulong? MutatedSecondFileIndex;
        }

        private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (SecurityDescriptorSnapshot RaceSd, ulong RaceIndex)> _races = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (int Err, string Msg)> _createFailures = new(StringComparer.OrdinalIgnoreCase);

        public int CreateCreatedCount { get; private set; }

        private static string Norm(string p) => Path.GetFullPath(p).TrimEnd('\\') is { Length: 2 } drive ? drive + "\\" : Path.GetFullPath(p).TrimEnd('\\');

        public void SetDir(string path, SecurityDescriptorSnapshot sd, ulong fileIndex) =>
            _entries[Norm(path)] = new Entry { Snapshot = sd, FileIndex = fileIndex };

        public void MutateFileIndexOnSecondInspection(string path, ulong newFileIndex) =>
            _entries[Norm(path)].MutatedSecondFileIndex = newFileIndex;

        public void SimulateConcurrentRaceOnCreate(string path, SecurityDescriptorSnapshot raceSd, ulong raceFileIndex) =>
            _races[Norm(path)] = (raceSd, raceFileIndex);

        public void FailCreateWithError(string path, int win32Error, string msg) =>
            _createFailures[Norm(path)] = (win32Error, msg);

        public SecurityDescriptorSnapshot GetSnapshot(string path) => _entries[Norm(path)].Snapshot;

        public AtomicDirectoryCreateResult CreateDirectoryWithSecurityDescriptor(string path, byte[] securityDescriptorBytes)
        {
            string key = Norm(path);
            if (_createFailures.TryGetValue(key, out var fail))
            {
                return new AtomicDirectoryCreateResult(AtomicDirectoryCreateStatus.Failed, fail.Err, fail.Msg);
            }

            if (_races.TryGetValue(key, out var race))
            {
                _entries[key] = new Entry { Snapshot = race.RaceSd, FileIndex = race.RaceIndex };
                return new AtomicDirectoryCreateResult(AtomicDirectoryCreateStatus.AlreadyExists, 183);
            }

            if (_entries.ContainsKey(key))
            {
                return new AtomicDirectoryCreateResult(AtomicDirectoryCreateStatus.AlreadyExists, 183);
            }

            CreateCreatedCount++;
            _entries[key] = new Entry { Snapshot = CleanTrustedAppDir(), FileIndex = (ulong)(1000 + CreateCreatedCount) };
            return new AtomicDirectoryCreateResult(AtomicDirectoryCreateStatus.Created);
        }

        public DirectoryHandleInspectionResult InspectDirectoryHandle(string path)
        {
            string key = Norm(path);
            if (!_entries.TryGetValue(key, out Entry? entry))
            {
                return new DirectoryHandleInspectionResult(false, false, false, null, 0, 0,
                    new SecurityDescriptorSnapshot(false, null, false, [], "Not found"), "Not found");
            }

            entry.InspectCount++;
            ulong idx = (entry.InspectCount >= 2 && entry.MutatedSecondFileIndex.HasValue)
                ? entry.MutatedSecondFileIndex.Value
                : entry.FileIndex;

            return new DirectoryHandleInspectionResult(
                Opened: true,
                IsDirectory: true,
                IsReparsePoint: false,
                CanonicalPath: key,
                VolumeSerialNumber: 1,
                FileIndex: idx,
                SecurityDescriptor: entry.Snapshot);
        }
    }

    private sealed class StubAuthorizer(Func<bool> behavior) : IPrivilegedMutationAuthorizer
    {
        public int Calls { get; private set; }
        public bool ConfirmPrivilegedMutation(string operationId, string displayName, string exactCommandOrScope, string consequences)
        {
            Calls++;
            return behavior();
        }
    }

    private sealed class RecordingMutationElevatedClient : IElevatedDiagnosticsClient
    {
        public bool IsConnected { get; set; }
        public int EnsureDiagnosticsCalls { get; private set; }
        public int DiagnosticStartCalls { get; private set; }
        public int ScopedStartCalls { get; private set; }
        public Func<string, PrivilegedOperationStartResult>? NextScopedResult { get; set; }

        public bool IsElevatedHelperConnected => IsConnected;
        public bool EnsureElevatedForDiagnostics(out string? failureReason)
        {
            EnsureDiagnosticsCalls++;
            failureReason = null;
            return true;
        }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error)
        {
            DiagnosticStartCalls++;
            payload = null;
            error = "Read-only diagnostic path must never be used for mutating operations.";
            return false;
        }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
        {
            payload = null;
            error = "Not used";
            return false;
        }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
        {
            payload = null;
            error = "Not used";
            return false;
        }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation)
        {
            ScopedStartCalls++;
            return NextScopedResult is not null
                ? NextScopedResult(operation)
                : new PrivilegedOperationStartResult(PrivilegedOperationStartOutcome.NotStarted, operation, "default-req", DateTimeOffset.UtcNow, Error: "Stubbed failure");
        }
    }

    private sealed class CompletingScopedSession(string op) : IElevatedScopedOperationSession
    {
        public ElevatedSessionScope Scope => ElevatedSessionScope.MaintenanceDismStartComponentCleanup;
        public bool TryPollJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
        {
            error = null;
            payload = new(jobId, op, true, false, true, 0, "The operation completed successfully.", null, 100, ProgressPercent: 100);
            return true;
        }
        public bool TryCancelJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
        {
            error = null;
            payload = new(jobId, false, true, "Deferred");
            return true;
        }
        public void Dispose() { }
    }

    private sealed class SimpleRecycleBinProvider(long items, long bytes) : IRecycleBinProvider
    {
        public int OpenCalls { get; private set; }
        public int EmptyCalls { get; private set; }
        public RecycleBinPreview QueryPreview() => new(Guid.NewGuid().ToString("N")[..12], DateTimeOffset.UtcNow, items, bytes, true);
        public RecycleBinEmptyResult EmptyRecycleBin()
        {
            EmptyCalls++;
            return new RecycleBinEmptyResult(
                Disposition: RecycleBinEmptyDisposition.Completed,
                HResult: 0,
                NativeConfirmationRequired: true,
                ShellFlagsUsed: WindowsRecycleBinProvider.RequiredNativeConfirmationFlags,
                PostQuerySucceeded: true,
                PostItemCount: 0,
                PostSizeBytes: 0,
                PostQueryHResult: 0,
                Message: "Emptied live Windows Recycle Bin (fixture).");
        }
        public RecycleBinNativeOpenResult OpenNativeRecycleBin()
        {
            OpenCalls++;
            return new RecycleBinNativeOpenResult(true, "Opened native Windows Recycle Bin (fixture).");
        }
    }

    private sealed class AlwaysTrustedPolicy : ITrustedDeploymentPolicy
    {
        public TrustedDeploymentCheckResult ValidateElevatedExecutable(string candidatePath) => new(true, candidatePath, "Trusted (fixture)");
    }

    private sealed class AlwaysSafeEnvPolicy : ILaunchEnvironmentPolicy
    {
        public LaunchEnvironmentCheckResult ValidateLaunchEnvironment() => new(true, Array.Empty<string>(), "Clean (fixture)");
    }

    private sealed class LiveLoopbackHandshakeLauncher(Func<string, string, ElevatedLaunchResult> onLaunch) : IElevatedProcessLauncher
    {
        public ElevatedLaunchResult LaunchElevated(string executablePath, string arguments)
        {
            string pipeName = ExtractArg(arguments, "--pipe");
            string tokenFile = ExtractArg(arguments, "--token-file");
            return onLaunch(pipeName, tokenFile);
        }

        private static string ExtractArg(string args, string flag)
        {
            int idx = args.IndexOf(flag, StringComparison.Ordinal);
            Assert.True(idx >= 0, $"Missing {flag} in launcher arguments: {args}");
            int start = idx + flag.Length + 1;
            if (args[start] == '"')
            {
                int end = args.IndexOf('"', start + 1);
                return args[(start + 1)..end];
            }
            int space = args.IndexOf(' ', start);
            return space < 0 ? args[start..] : args[start..space];
        }
    }
}
