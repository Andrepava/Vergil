using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Vergil.Core.Contracts;
using Vergil.Core.Maintenance;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Desktop.Services;
using Vergil.Elevated;
using Vergil.Infrastructure.Maintenance;
using Vergil.Infrastructure.Privilege;
using Vergil.Infrastructure.Security;
using Xunit;

namespace Vergil.Tests;

/// <summary>
/// Reproducible regression tests for Task 011A — Security &amp; Privilege Hardening:
/// V-02, V-03, V-04, V-05, V-06, V-13, V-14, and V-15 (managed lifecycle &amp; contracts).
/// </summary>
public sealed class SecurityHardening011ATests
{
    private const string TestSecret = "A1B2C3D4E5F60718293A4B5C6D7E8F90A1B2C3D4E5F60718293A4B5C6D7E8F90";
    private const string UnrelatedUserSid = "S-1-5-21-1111111111-2222222222-3333333333-1009";
    private const string CustomGroupSid = "S-1-5-21-1111111111-2222222222-3333333333-2501";

    // =========================================================================
    // V-02 — Enforce standard-user desktop execution
    // =========================================================================

    [Fact]
    public void V02_DesktopStartupGuard_AllowsStandardNonElevatedToken_AndInitializesNormally()
    {
        var inspector = new FakeTokenInspector(new DesktopTokenInspectionResult(
            DesktopTokenInspectionStatus.StandardUser,
            IsElevated: false,
            IsActiveAdministratorMember: false,
            ElevationType: 3, // TokenElevationTypeLimited
            IntegrityLevelRid: 0x2000, // Medium
            DiagnosticDetail: "Standard user token"));

        bool singleInstanceCalled = false;
        bool mainWindowCalled = false;
        bool passedMinimized = false;
        bool errorShown = false;
        int? shutdownCode = null;

        DesktopStartupDecision decision = DesktopStartupCoordinator.ExecuteStartup(
            args: ["--minimized"],
            inspector: inspector,
            acquireSingleInstance: () => { singleInstanceCalled = true; return true; },
            initializeAndShowMainWindow: min => { mainWindowCalled = true; passedMinimized = min; },
            showErrorDialog: (_, _) => errorShown = true,
            shutdownApplication: code => shutdownCode = code,
            uiCulture: CultureInfo.GetCultureInfo("en-US"));

        Assert.True(decision.AllowStartup);
        Assert.Equal(DesktopTokenInspectionStatus.StandardUser, decision.Status);
        Assert.True(singleInstanceCalled);
        Assert.True(mainWindowCalled);
        Assert.True(passedMinimized);
        Assert.False(errorShown);
        Assert.Null(shutdownCode);
    }

    [Theory]
    [InlineData("en-US", "standard-user")]
    [InlineData("it-IT", "utente standard")]
    public void V02_DesktopStartupGuard_RejectsElevatedAdministratorToken_BeforeAnyServiceInitializes(
        string cultureName,
        string expectedInstructionPhrase)
    {
        var inspector = new FakeTokenInspector(new DesktopTokenInspectionResult(
            DesktopTokenInspectionStatus.ElevatedAdministrator,
            IsElevated: true,
            IsActiveAdministratorMember: true,
            ElevationType: 2, // TokenElevationTypeFull
            IntegrityLevelRid: 0x3000, // High
            DiagnosticDetail: "Elevated admin token"));

        bool singleInstanceCalled = false;
        bool mainWindowCalled = false;
        string? shownTitle = null;
        string? shownMessage = null;
        int? shutdownCode = null;

        DesktopStartupDecision decision = DesktopStartupCoordinator.ExecuteStartup(
            args: [],
            inspector: inspector,
            acquireSingleInstance: () => { singleInstanceCalled = true; return true; },
            initializeAndShowMainWindow: _ => mainWindowCalled = true,
            showErrorDialog: (t, m) => { shownTitle = t; shownMessage = m; },
            shutdownApplication: code => shutdownCode = code,
            uiCulture: CultureInfo.GetCultureInfo(cultureName));

        Assert.False(decision.AllowStartup);
        Assert.Equal(DesktopTokenInspectionStatus.ElevatedAdministrator, decision.Status);
        Assert.Equal(DesktopStartupGuard.ExitCodeElevatedRejected, shutdownCode);
        Assert.False(singleInstanceCalled); // Must NEVER acquire single-instance or initialize services!
        Assert.False(mainWindowCalled);     // Must NEVER construct MainWindow / SQLite / WebView2 / Monitoring!
        Assert.False(string.IsNullOrWhiteSpace(shownTitle));
        Assert.Contains(expectedInstructionPhrase, shownMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void V02_DesktopStartupGuard_FailsClosedOnTokenInspectionFailure_AndException()
    {
        var failedInspector = new FakeTokenInspector(new DesktopTokenInspectionResult(
            DesktopTokenInspectionStatus.InspectionFailed,
            IsElevated: false,
            IsActiveAdministratorMember: false,
            ElevationType: null,
            IntegrityLevelRid: null,
            DiagnosticDetail: "OpenProcessToken failed (Win32 error 5)"));

        bool servicesInitialized = false;
        int? exitCode = null;

        DesktopStartupDecision failDecision = DesktopStartupCoordinator.ExecuteStartup(
            args: [],
            inspector: failedInspector,
            acquireSingleInstance: () => { servicesInitialized = true; return true; },
            initializeAndShowMainWindow: _ => servicesInitialized = true,
            showErrorDialog: (_, _) => { },
            shutdownApplication: code => exitCode = code,
            uiCulture: CultureInfo.GetCultureInfo("en-US"));

        Assert.False(failDecision.AllowStartup);
        Assert.Equal(DesktopTokenInspectionStatus.InspectionFailed, failDecision.Status);
        Assert.Equal(DesktopStartupGuard.ExitCodeTokenInspectionFailed, exitCode);
        Assert.False(servicesInitialized);

        // Exception inside inspector must also fail closed
        var throwingInspector = new ThrowingTokenInspector();
        DesktopStartupDecision exDecision = DesktopStartupGuard.EvaluateStartup(throwingInspector, CultureInfo.GetCultureInfo("en-US"));
        Assert.False(exDecision.AllowStartup);
        Assert.Equal(DesktopTokenInspectionStatus.InspectionFailed, exDecision.Status);
        Assert.Equal(DesktopStartupGuard.ExitCodeTokenInspectionFailed, exDecision.ExitCode);
    }

    [Fact]
    public void V02_WindowsProcessTokenInspector_InspectsLiveProcessTokenDeterministically()
    {
        var liveInspector = new WindowsProcessTokenInspector();
        DesktopTokenInspectionResult result = liveInspector.InspectCurrentProcessToken();

        Assert.NotEqual(DesktopTokenInspectionStatus.InspectionFailed, result.Status);
        Assert.NotNull(result.ElevationType);
        Assert.NotNull(result.IntegrityLevelRid);

        bool actualIsAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        if (!actualIsAdmin)
        {
            Assert.Equal(DesktopTokenInspectionStatus.StandardUser, result.Status);
            Assert.False(result.IsElevated);
            Assert.False(result.IsActiveAdministratorMember);
        }
        else
        {
            Assert.Equal(DesktopTokenInspectionStatus.ElevatedAdministrator, result.Status);
        }
    }

    // =========================================================================
    // V-03 — Unify trusted deployment security policy
    // =========================================================================

    [Fact]
    public void V03_TrustedPrincipalPolicy_EnforcesOwnerAndWritePrincipalAllowlist_AndWindowsAncestors()
    {
        var trustedAces = new[]
        {
            new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinAdministratorsSid, 0x001F01FFu, true, false),
            new SecurityDescriptorAce(TrustedPrincipalPolicy.LocalSystemSid, 0x001F01FFu, true, false),
            new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinUsersSid, 0x001200A9u, true, false) // ReadAndExecute only
        };

        // 1. Trusted ownership (Admins, SYSTEM, TrustedInstaller) -> ACCEPTED
        foreach (string trustedOwner in new[]
        {
            TrustedPrincipalPolicy.BuiltinAdministratorsSid,
            TrustedPrincipalPolicy.LocalSystemSid,
            TrustedPrincipalPolicy.TrustedInstallerSid
        })
        {
            var snap = new SecurityDescriptorSnapshot(true, trustedOwner, true, trustedAces);
            Assert.True(TrustedPrincipalPolicy.Evaluate(snap, SecurityDescriptorScope.ApplicationOwned, @"C:\Program Files\VERGIL\Elevated").IsTrusted);
        }

        // 2. Untrusted ownership -> REJECTED
        var untrustedOwnerSnap = new SecurityDescriptorSnapshot(true, UnrelatedUserSid, true, trustedAces);
        var ownerRes = TrustedPrincipalPolicy.Evaluate(untrustedOwnerSnap, SecurityDescriptorScope.ApplicationOwned, @"C:\Program Files\VERGIL\Elevated");
        Assert.False(ownerRes.IsTrusted);
        Assert.Contains("owner", ownerRes.FailureReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 3. Explicit write permission for unrelated user SID -> REJECTED
        var unrelatedUserWrite = new SecurityDescriptorSnapshot(true, TrustedPrincipalPolicy.BuiltinAdministratorsSid, true,
            [.. trustedAces, new SecurityDescriptorAce(UnrelatedUserSid, 0x00000002u /* FILE_WRITE_DATA */, true, false)]);
        Assert.False(TrustedPrincipalPolicy.Evaluate(unrelatedUserWrite, SecurityDescriptorScope.ApplicationOwned, "file").IsTrusted);

        // 4. Custom-group write permission -> REJECTED
        var customGroupWrite = new SecurityDescriptorSnapshot(true, TrustedPrincipalPolicy.BuiltinAdministratorsSid, true,
            [.. trustedAces, new SecurityDescriptorAce(CustomGroupSid, 0x00010000u /* DELETE */, true, false)]);
        Assert.False(TrustedPrincipalPolicy.Evaluate(customGroupWrite, SecurityDescriptorScope.ApplicationOwned, "file").IsTrusted);

        // 5. Security descriptor inspection failure & NULL DACL -> REJECTED
        Assert.False(TrustedPrincipalPolicy.Evaluate(new SecurityDescriptorSnapshot(false, null, false, [], "Access denied"), SecurityDescriptorScope.ApplicationOwned, "file").IsTrusted);
        Assert.False(TrustedPrincipalPolicy.Evaluate(new SecurityDescriptorSnapshot(true, TrustedPrincipalPolicy.BuiltinAdministratorsSid, HasDacl: false, []), SecurityDescriptorScope.ApplicationOwned, "file").IsTrusted);

        // 6. Unsupported/ambiguous Allow ACE -> REJECTED
        var unsupportedAce = new SecurityDescriptorSnapshot(true, TrustedPrincipalPolicy.BuiltinAdministratorsSid, true,
            [.. trustedAces, new SecurityDescriptorAce(null, 0, true, false, IsUnsupportedAllowAceType: true)]);
        Assert.False(TrustedPrincipalPolicy.Evaluate(unsupportedAce, SecurityDescriptorScope.ApplicationOwned, "file").IsTrusted);

        // 7. Windows Program Files root legitimately has CREATOR OWNER InheritOnly -> accepted on WindowsProgramFilesRoot, REJECTED on ApplicationOwned!
        var pfSnap = new SecurityDescriptorSnapshot(true, TrustedPrincipalPolicy.TrustedInstallerSid, true,
            [.. trustedAces, new SecurityDescriptorAce(TrustedPrincipalPolicy.CreatorOwnerSid, 0x10000000u, true, IsInheritOnly: true)]);
        Assert.True(TrustedPrincipalPolicy.Evaluate(pfSnap, SecurityDescriptorScope.WindowsProgramFilesRoot, @"C:\Program Files").IsTrusted);
        Assert.False(TrustedPrincipalPolicy.Evaluate(pfSnap, SecurityDescriptorScope.ApplicationOwned, @"C:\Program Files\VERGIL\Elevated").IsTrusted);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newPath, string existingPath, IntPtr reserved);

    [Fact]
    public void V03_TrustedDeploymentValidator_ValidatesFullTree_AndRejectsUnsafeAncestorsDependenciesAndReparsePoints()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), $"vergil-v03-{Guid.NewGuid():N}");
        string fakePf = Path.Combine(sandbox, "ProgramFiles");
        string vergilDir = Path.Combine(fakePf, "VERGIL");
        string elevatedDir = Path.Combine(vergilDir, "Elevated");
        string outsideDir = Path.Combine(sandbox, "Outside");
        Directory.CreateDirectory(elevatedDir);
        Directory.CreateDirectory(outsideDir);

        try
        {
            string launcherPath = Path.Combine(elevatedDir, "Vergil.Launcher.exe");
            string depDll = Path.Combine(elevatedDir, "Vergil.Core.dll");
            File.WriteAllText(launcherPath, "launcher");
            File.WriteAllText(Path.Combine(elevatedDir, "Vergil.Elevated.exe"), "worker");
            File.WriteAllText(Path.Combine(elevatedDir, "hostfxr.dll"), "hostfxr");
            File.WriteAllText(Path.Combine(elevatedDir, "hostpolicy.dll"), "hostpolicy");
            File.WriteAllText(Path.Combine(elevatedDir, "coreclr.dll"), "coreclr");
            File.WriteAllText(Path.Combine(elevatedDir, "Vergil.Elevated.deps.json"), "{}");
            File.WriteAllText(Path.Combine(elevatedDir, "Vergil.Elevated.runtimeconfig.json"),
                """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}],"configProperties":{"System.StartupHookProvider.IsSupported":false}}}""");
            File.WriteAllText(depDll, "managed-dependency");

            SecurityDescriptorSnapshot CleanAppSd() => new(true, TrustedPrincipalPolicy.BuiltinAdministratorsSid, true,
            [
                new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinAdministratorsSid, 0x001F01FFu, true, false),
                new SecurityDescriptorAce(TrustedPrincipalPolicy.LocalSystemSid, 0x001F01FFu, true, false),
                new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinUsersSid, 0x001200A9u, true, false)
            ]);

            var reader = new DictionarySecurityDescriptorReader(defaultSnapshot: CleanAppSd());

            // 1. Valid protected deployment -> ACCEPTED
            var validator = new TrustedDeploymentValidator(reader, [fakePf]);
            TrustedDeploymentCheckResult validRes = validator.ValidateElevatedExecutable(launcherPath);
            Assert.True(validRes.IsTrusted, validRes.Reason);

            string alias = Path.Combine(outsideDir, "dependency-alias");
            Assert.True(CreateHardLinkW(alias, depDll, IntPtr.Zero));
            TrustedDeploymentCheckResult linked = validator.ValidateElevatedExecutable(launcherPath);
            Assert.False(linked.IsTrusted);
            Assert.Contains("single-link", linked.Reason);
            File.Delete(alias);

            // 2. Writable privileged dependency (Vergil.Core.dll writable by unrelated user) -> REJECTED
            reader.Overrides[depDll] = new SecurityDescriptorSnapshot(true, TrustedPrincipalPolicy.BuiltinAdministratorsSid, true,
            [
                new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinAdministratorsSid, 0x001F01FFu, true, false),
                new SecurityDescriptorAce(UnrelatedUserSid, 0x00000002u, true, false)
            ]);
            TrustedDeploymentCheckResult writableDep = validator.ValidateElevatedExecutable(launcherPath);
            Assert.False(writableDep.IsTrusted);
            Assert.Contains("Vergil.Core.dll", writableDep.Reason, StringComparison.OrdinalIgnoreCase);
            reader.Overrides.Remove(depDll);

            // 3. Unsafe ancestor permission (VERGIL parent directory writable by custom group) -> REJECTED
            reader.Overrides[vergilDir] = new SecurityDescriptorSnapshot(true, TrustedPrincipalPolicy.BuiltinAdministratorsSid, true,
            [
                new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinAdministratorsSid, 0x001F01FFu, true, false),
                new SecurityDescriptorAce(CustomGroupSid, 0x00040000u /* WRITE_DAC */, true, false)
            ]);
            TrustedDeploymentCheckResult unsafeAncestor = validator.ValidateElevatedExecutable(launcherPath);
            Assert.False(unsafeAncestor.IsTrusted);
            Assert.Contains("ancestor", unsafeAncestor.Reason, StringComparison.OrdinalIgnoreCase);
            reader.Overrides.Remove(vergilDir);

            // 4. Security descriptor inspection failure on launcher -> REJECTED
            reader.Overrides[launcherPath] = new SecurityDescriptorSnapshot(false, null, false, [], "Simulated descriptor failure");
            TrustedDeploymentCheckResult failedSd = validator.ValidateElevatedExecutable(launcherPath);
            Assert.False(failedSd.IsTrusted);
            reader.Overrides.Remove(launcherPath);

            // 5. Unexpected reparse point (junction inside Elevated directory) -> REJECTED
            string junctionPath = Path.Combine(elevatedDir, "sneaky-junction");
            CreateDirectoryJunction(junctionPath, outsideDir);
            try
            {
                TrustedDeploymentCheckResult reparseRes = validator.ValidateElevatedExecutable(launcherPath);
                Assert.False(reparseRes.IsTrusted);
                Assert.Contains("reparse", reparseRes.Reason, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                try { Directory.Delete(junctionPath, recursive: false); } catch { }
            }
        }
        finally
        {
            try { Directory.Delete(sandbox, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // V-04 — Secure bootstrap token lifecycle
    // =========================================================================

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
        string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [Theory]
    [InlineData("metadata", true)]
    [InlineData("write", true)]
    [InlineData("flush", true)]
    [InlineData("flush", false)]
    public void V04_FailedCreationCleansOnlyTheOwnedHandle(string stage, bool grantDelete)
    {
        string owned = Path.Combine(Path.GetTempPath(), $"vergil-013b-{Guid.NewGuid():N}.tmp");
        string unrelated = Path.GetTempFileName();
        try
        {
            File.WriteAllText(unrelated, "sentinel");
            void FailAt(string current)
            {
                if (current == stage) throw new IOException($"injected {stage} failure");
            }

            // The unrelated pathname represents a substitution. Only the original handle grants ownership.
            using (var handle = CreateFileW(owned, 0x40000000u | (grantDelete ? 0x10000u : 0u),
                0, IntPtr.Zero, 1, 0x80, IntPtr.Zero))
            {
                Assert.False(handle.IsInvalid);
                var error = Assert.Throws<IOException>(() => WindowsBootstrapTokenStore.CompleteCreation(
                    unrelated, handle, [0x41],
                    _ => { FailAt("metadata"); return new FileObjectIdentity(1, 2); },
                    (h, bytes) => { FailAt("write"); RandomAccess.Write(h, bytes, 0); },
                    h => { FailAt("flush"); RandomAccess.FlushToDisk(h); }));
                Assert.Contains($"injected {stage} failure", error.Message);
                if (!grantDelete)
                {
                    Assert.Contains("cleanup failed", error.Message);
                    Assert.IsType<IOException>(error.InnerException);
                }
            }
            Assert.Equal(!grantDelete, File.Exists(owned));
            Assert.Equal("sentinel", File.ReadAllText(unrelated));
        }
        finally
        {
            File.Delete(owned);
            File.Delete(unrelated);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void V04_WorkerReadsOnlyValidContentFromThePinnedProtectedFile(bool valid)
    {
        string sandbox = Directory.CreateTempSubdirectory("vergil-worker-").FullName;
        try
        {
            string ipc = Directory.CreateDirectory(Path.Combine(sandbox, "O'Brien & Ana..Maria", "VERGIL", "ipc")).FullName;
            string path = Path.Combine(ipc, "token-fixture.tmp");
            using var user = WindowsIdentity.GetCurrent();
            SecurityIdentifier sid = user.User!;
            var security = new FileSecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            FileObjectIdentity identity;
            using (var stream = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl,
                FileShare.None, 4096, FileOptions.None, security))
            {
                stream.Write(Encoding.ASCII.GetBytes(valid ? TestSecret : "malformed"));
                Assert.True(WindowsFileMetadata.GetFileInformationByHandle(stream.SafeFileHandle, out var info));
                identity = new(info.dwVolumeSerialNumber, ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow);
            }
            var result = BootstrapTokenReader.ReadAndValidateToken(path, sid, (identity.VolumeSerialNumber, identity.FileIndex));
            if (valid)
            {
                Assert.True(result.Succeeded, result.Error);
                Assert.Equal(TestSecret, result.Token);
            }
            else
            {
                Assert.False(result.Succeeded);
                Assert.Equal(BootstrapTokenReadFailure.InvalidTokenFormat, result.FailureCode);
            }
            Assert.True(new WindowsBootstrapTokenStore(ipc).CleanupTokenFile(new(path, identity)).Cleaned);
            Assert.False(File.Exists(path));
        }
        finally
        {
            Directory.Delete(sandbox, recursive: true);
        }
    }

    [Fact]
    public void V04_BootstrapTokenLifecycle_EnforcesAtomicAclHandleIdentityBoundedReadAndDesktopOnlyCleanup()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), $"vergil-v04-{Guid.NewGuid():N}");
        string ipcDir = Path.Combine(sandbox, "VERGIL", "ipc");
        Directory.CreateDirectory(ipcDir);
        SecurityIdentifier currentUserSid = WindowsIdentity.GetCurrent().User!;

        try
        {
            var store = new WindowsBootstrapTokenStore(ipcDir);

            // 1. Valid token creation -> restrictive ACL set at creation -> handle-bound read succeeds WITHOUT deleting file -> desktop cleans up!
            BootstrapTokenArtifact artifact = store.CreateProtectedTokenFile(TestSecret);
            Assert.True(File.Exists(artifact.FilePath));

            var sdReader = new WindowsSecurityDescriptorReader();
            SecurityDescriptorSnapshot fileSd = sdReader.ReadNamedFileSecurityDescriptor(artifact.FilePath);
            Assert.True(TrustedPrincipalPolicy.EvaluateBootstrapTokenDescriptor(fileSd, currentUserSid.Value, artifact.FilePath).IsTrusted);

            BootstrapTokenReadResult readOk = BootstrapTokenReader.ReadAndValidateToken(
                artifact.FilePath,
                currentUserSid,
                (artifact.Identity.VolumeSerialNumber, artifact.Identity.FileIndex));
            Assert.True(readOk.Succeeded, readOk.Error);
            Assert.Equal(TestSecret, readOk.Token);
            // Worker MUST NOT delete the token file!
            Assert.True(File.Exists(artifact.FilePath));

            // Desktop performs handle-identity-verified cleanup
            BootstrapTokenCleanupResult cleanupOk = store.CleanupTokenFile(artifact);
            Assert.True(cleanupOk.Cleaned);
            Assert.False(File.Exists(artifact.FilePath));

            // 2. Changed object identity: replace file with another object at the same path
            BootstrapTokenArtifact origArtifact = store.CreateProtectedTokenFile(TestSecret);
            string swappedContent = "SENTINEL-UNRELATED-FILE-CONTENT-MUST-NOT-BE-DELETED";
            File.Delete(origArtifact.FilePath);
            File.WriteAllText(origArtifact.FilePath, swappedContent);

            // Worker rejects changed identity WITHOUT deleting the file!
            BootstrapTokenReadResult changedIdRead = BootstrapTokenReader.ReadAndValidateToken(
                origArtifact.FilePath,
                currentUserSid,
                (origArtifact.Identity.VolumeSerialNumber, origArtifact.Identity.FileIndex));
            Assert.False(changedIdRead.Succeeded);
            Assert.True(File.Exists(origArtifact.FilePath));

            // Desktop cleanup ALSO refuses to delete the swapped object!
            BootstrapTokenCleanupResult changedIdCleanup = store.CleanupTokenFile(origArtifact);
            Assert.False(changedIdCleanup.Cleaned);
            Assert.True(File.Exists(origArtifact.FilePath));
            Assert.Equal(swappedContent, File.ReadAllText(origArtifact.FilePath));
            File.Delete(origArtifact.FilePath);

            // 3. Invalid token format -> rejected WITHOUT deleting file
            string badFmtPath = Path.Combine(ipcDir, $"token-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(badFmtPath, "NOT-A-VALID-64-CHAR-HEX-TOKEN");
            BootstrapTokenReadResult badFmtRes = BootstrapTokenReader.ReadAndValidateToken(badFmtPath, currentUserSid);
            Assert.False(badFmtRes.Succeeded);
            Assert.Equal(BootstrapTokenReadFailure.InvalidTokenFormat, badFmtRes.FailureCode);
            Assert.True(File.Exists(badFmtPath));
            File.Delete(badFmtPath);

            // 4. Oversized token (>128 bytes) -> rejected BEFORE reading full content, WITHOUT deleting file
            string oversizedPath = Path.Combine(ipcDir, $"token-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(oversizedPath, new string('A', 4096));
            BootstrapTokenReadResult oversizedRes = BootstrapTokenReader.ReadAndValidateToken(oversizedPath, currentUserSid);
            Assert.False(oversizedRes.Succeeded);
            Assert.Equal(BootstrapTokenReadFailure.OversizedOrIoFailure, oversizedRes.FailureCode);
            Assert.True(File.Exists(oversizedPath));
            File.Delete(oversizedPath);

            // 5. Reparse point / directory object -> rejected
            string dirTrap = Path.Combine(ipcDir, $"token-{Guid.NewGuid():N}.tmp");
            Directory.CreateDirectory(dirTrap);
            BootstrapTokenReadResult dirRes = BootstrapTokenReader.ReadAndValidateToken(dirTrap, currentUserSid);
            Assert.False(dirRes.Succeeded);
            Directory.Delete(dirTrap);
        }
        finally
        {
            try { Directory.Delete(sandbox, recursive: true); } catch { }
        }
    }

    [Fact]
    public void V04_ElevatedHelperClient_FailsClosedOnTokenPermissionSetupFailure_AndHandlesCleanupFailureSafely()
    {
        // 1. Token permission setup failure aborts before launching UAC
        var failingTokenStore = new FakeBootstrapTokenStore { ThrowOnCreate = true };
        var launcher = new CountingFakeLauncher(ElevatedLaunchOutcome.DeniedByUser);
        using (var client = new ElevatedHelperClient(
            helperExecutablePath: @"C:\Program Files\VERGIL\Elevated\Vergil.Launcher.exe",
            deploymentPolicy: new StubTrustedDeploymentPolicy(true),
            launcher: launcher,
            environmentPolicy: new StubSafeEnvPolicy(true),
            tokenStore: failingTokenStore))
        {
            MonitoringModeStatus status = client.SetMode(new MonitoringModeChangeRequest(MonitoringMode.Advanced));
            Assert.Equal(MonitoringMode.Standard, status.ActiveMode);
            Assert.Equal(ElevationState.Error, status.ElevationState);
            Assert.Equal(0, launcher.Calls);
        }

        // 2. Cleanup failure after denied UAC does not crash or leak token secret
        var cleanupFailStore = new FakeBootstrapTokenStore { FailCleanup = true };
        var activitySink = new CapturingActivitySink();
        var denyLauncher = new CountingFakeLauncher(ElevatedLaunchOutcome.DeniedByUser);
        using (var client = new ElevatedHelperClient(
            helperExecutablePath: @"C:\Program Files\VERGIL\Elevated\Vergil.Launcher.exe",
            deploymentPolicy: new StubTrustedDeploymentPolicy(true),
            launcher: denyLauncher,
            environmentPolicy: new StubSafeEnvPolicy(true),
            activitySink: activitySink,
            tokenStore: cleanupFailStore))
        {
            MonitoringModeStatus status = client.SetMode(new MonitoringModeChangeRequest(MonitoringMode.Advanced));
            Assert.Equal(ElevationState.DeniedByUser, status.ElevationState);
            Assert.Equal(1, cleanupFailStore.CleanupCalls);
            Assert.Contains("--token-id 00000001:0000000000000002", denyLauncher.Arguments);
            Assert.Contains(activitySink.Events, e => e.EventType == "elevation:tokenCleanupFailed");
            // Never record authentication secrets in activity logs
            foreach (var ev in activitySink.Events)
            {
                Assert.DoesNotContain(cleanupFailStore.LastCreatedToken ?? "NEVER", ev.Description, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(cleanupFailStore.LastCreatedToken ?? "NEVER", ev.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    // =========================================================================
    // V-05 — Protect Windows servicing output capture
    // =========================================================================

    [Fact]
    public void V05_ServicingOutputDirectoryProtector_FailsClosedOnUnsafeAncestorUntrustedOwnerAndAclFailure()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), $"vergil-v05-{Guid.NewGuid():N}");
        string fakeProgramData = Path.Combine(sandbox, "ProgramData");
        string vergilDir = Path.Combine(fakeProgramData, "VERGIL");
        string servicingDir = Path.Combine(vergilDir, "servicing");
        Directory.CreateDirectory(servicingDir);

        try
        {
            SecurityDescriptorSnapshot CleanTrustedDir() => new(true, TrustedPrincipalPolicy.BuiltinAdministratorsSid, true,
            [
                new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinAdministratorsSid, 0x001F01FFu, true, false),
                new SecurityDescriptorAce(TrustedPrincipalPolicy.LocalSystemSid, 0x001F01FFu, true, false)
            ]);

            SecurityDescriptorSnapshot CleanProgramData() => new(true, TrustedPrincipalPolicy.LocalSystemSid, true,
            [
                new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinAdministratorsSid, 0x001F01FFu, true, false),
                new SecurityDescriptorAce(TrustedPrincipalPolicy.LocalSystemSid, 0x001F01FFu, true, false),
                new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinUsersSid, 0x00000116u, true, false) // Standard Windows non-destructive ProgramData create mask
            ]);

            // 1. Existing correctly protected directory -> SUCCEEDS without mutating existing objects
            var validFs = new FakeServicingDirectoryFileSystem(fakeProgramData, CleanProgramData(), CleanTrustedDir());
            var validProtector = new WindowsServicingOutputDirectoryProtector(
                fileSystem: validFs,
                programDataRoot: fakeProgramData);
            VerifiedServicingDirectory verified = validProtector.EnsureAndValidateProtectedDirectory(servicingDir);
            Assert.Equal(Path.GetFullPath(servicingDir), verified.CanonicalPath, ignoreCase: true);

            // 2. Unsafe directory ancestor (ProgramData grants FILE_DELETE_CHILD to Users) -> FAILS CLOSED
            var unsafeAncestorFs = new FakeServicingDirectoryFileSystem(
                fakeProgramData,
                new SecurityDescriptorSnapshot(true, TrustedPrincipalPolicy.LocalSystemSid, true,
                [
                    new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinUsersSid, 0x00000040u /* FILE_DELETE_CHILD */, true, false)
                ]),
                CleanTrustedDir());
            var unsafeAncestorProtector = new WindowsServicingOutputDirectoryProtector(
                fileSystem: unsafeAncestorFs,
                programDataRoot: fakeProgramData);
            Assert.Throws<InvalidOperationException>(() => unsafeAncestorProtector.EnsureAndValidateProtectedDirectory(servicingDir));

            // 3. Untrusted ownership on existing servicing directory -> FAILS CLOSED without modifying ACL
            var untrustedOwnerFs = new FakeServicingDirectoryFileSystem(fakeProgramData, CleanProgramData(), CleanTrustedDir());
            untrustedOwnerFs.DescriptorOverrides[Path.GetFullPath(servicingDir)] = new SecurityDescriptorSnapshot(true, UnrelatedUserSid, true,
            [
                new SecurityDescriptorAce(TrustedPrincipalPolicy.BuiltinAdministratorsSid, 0x001F01FFu, true, false)
            ]);
            var untrustedOwnerProtector = new WindowsServicingOutputDirectoryProtector(
                fileSystem: untrustedOwnerFs,
                programDataRoot: fakeProgramData);
            Assert.Throws<InvalidOperationException>(() => untrustedOwnerProtector.EnsureAndValidateProtectedDirectory(servicingDir));
            Assert.Equal(0, untrustedOwnerFs.CreatedCount);

            // 4. Security descriptor construction failure -> FAILS CLOSED (never swallowed!)
            var sdFailProtector = new WindowsServicingOutputDirectoryProtector(
                fileSystem: validFs,
                securityDescriptorBuilder: () => throw new UnauthorizedAccessException("Simulated security descriptor failure"),
                programDataRoot: fakeProgramData);
            var sdEx = Assert.Throws<InvalidOperationException>(() => sdFailProtector.EnsureAndValidateProtectedDirectory(servicingDir));
            Assert.Contains("security descriptor", sdEx.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(sandbox, recursive: true); } catch { }
        }
    }

    [Fact]
    public void V05_ServicingCaptureFile_RejectsExistingFileCollision_AndPreventsStartupOnFailedSecurityPrecondition()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"vergil-v05-cap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");

        try
        {
            // 1. Existing output file collision MUST fail closed without overwriting original content!
            string preExisting = Path.Combine(tempDir, "servicing-coll01.log");
            File.WriteAllText(preExisting, "ORIGINAL-CONTENT-MUST-SURVIVE");

            var collisionEx = Assert.Throws<InvalidOperationException>(() =>
                ServicingProcessLauncher.StartDetached(
                    executablePath: pingExe,
                    arguments: "-n 1 127.0.0.1",
                    workingDirectory: Environment.SystemDirectory,
                    outputDirectory: tempDir,
                    jobId: "coll01",
                    applyRestrictiveFileAcl: false));
            Assert.Contains("already exists", collisionEx.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("ORIGINAL-CONTENT-MUST-SURVIVE", File.ReadAllText(preExisting));

            // 2. Output capture creation failure on non-existent directory -> throws before CreateProcessW
            string missingDir = Path.Combine(tempDir, "does-not-exist");
            Assert.Throws<InvalidOperationException>(() =>
                ServicingProcessLauncher.StartDetached(
                    executablePath: pingExe,
                    arguments: "-n 1 127.0.0.1",
                    workingDirectory: Environment.SystemDirectory,
                    outputDirectory: missingDir,
                    jobId: "miss01",
                    applyRestrictiveFileAcl: false));

            // 3. ElevatedDiagnosticRunner MUST NOT start any servicing process when directory protection fails!
            int detachedStartAttempts = 0;
            using var runner = new ElevatedDiagnosticRunner(
                servicingLogDirectory: tempDir,
                externalServicingActiveCheck: () => false,
                directoryProtector: new FailingDirectoryProtector("Simulated untrusted servicing ancestor"),
                detachedStarter: (_, _, _, _, _) =>
                {
                    detachedStartAttempts++;
                    throw new InvalidOperationException("Should never be reached");
                },
                applyRestrictiveCaptureFileAcl: false);

            var precondEx = Assert.Throws<InvalidOperationException>(() =>
                runner.StartJob(PrivilegedOperations.MaintDismStartComponentCleanup, null));
            Assert.Contains("untrusted servicing ancestor", precondEx.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, detachedStartAttempts);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // V-06 — Establish Defender command provenance
    // =========================================================================

    [Theory]
    [InlineData(PrivilegedOperations.SecDefenderQuickScan, ElevatedSessionScope.DefenderQuickScan, "MSFT_MpScan", "Start", 1)]
    [InlineData(PrivilegedOperations.SecDefenderUpdateSignatures, ElevatedSessionScope.DefenderSignatureUpdate, "MSFT_MpSignature", "Update", null)]
    public async Task V06_DefenderWorker_BindsFixedLocalMethodAndRequiresCompletionEvidence(
        string op, ElevatedSessionScope scope, string className, string methodName, int? scanType)
    {
        Assert.Contains(op, PrivilegedOperations.AllowedOperations);
        Assert.DoesNotContain(op, PrivilegedOperations.WithheldOperations);
        var before = new DefenderStatus(DateTimeOffset.UtcNow, DefenderProtectionState.Active, "Active", "Normal",
            true, true, true, true, true, "1.0", DateTimeOffset.UtcNow.AddDays(-1), null, null,
            [new RegisteredAntivirusProduct("Windows Defender", true, true, true)], "Fixture", false);
        Assert.True(SecurityUpdateValidator.EvaluateDefenderAvailability(before).ElevatedFallbackAvailable);
        string signed = JsonSerializer.Serialize(PrivilegedIpcAuthenticator.CreateSignedRequest(TestSecret, op, "def-1"),
            PrivilegedJson.SerializerOptions);
        foreach (var other in Enum.GetValues<ElevatedSessionScope>())
            Assert.Equal(other == scope, PrivilegedRequestValidator.Validate(signed, TestSecret, other).IsValid);
        var handlers = new RecordingOperationHandlers();
        var dispatcher = new PrivilegedRequestDispatcher(TestSecret, 4231, handlers, scope);
        using var accepted = JsonDocument.Parse(dispatcher.HandleRawMessage(signed, 4231));
        Assert.True(accepted.RootElement.GetProperty("ok").GetBoolean());
        using var duplicate = JsonDocument.Parse(dispatcher.HandleRawMessage(signed, 4231));
        Assert.False(duplicate.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(1, handlers.StartCalls);
        Assert.False(PrivilegedRequestValidator.Validate(signed.Insert(1, "\"command\":\"ignored\","), TestSecret, scope).IsValid);

        bool executed = false;
        int returnCode = 0;
        bool fresh = false;
        using var runner = new ElevatedDiagnosticRunner(
            defenderStatusCheck: () => executed && fresh
                ? before with { CapturedAtUtc = DateTimeOffset.UtcNow, LastQuickScanStartedUtc = DateTimeOffset.UtcNow, LastQuickScanUtc = DateTimeOffset.UtcNow, SignatureVersion = "1.1" }
                : before,
            invokeDefender: method =>
            {
                Assert.Equal(className, method.ClassName);
                Assert.Equal(methodName, method.MethodName);
                Assert.Equal(scanType, (int?)method.ScanType);
                executed = true;
                return returnCode;
            });
        Assert.Throws<InvalidOperationException>(() => runner.StartJob(op, "C:"));
        Assert.Throws<InvalidOperationException>(() => ElevatedDiagnosticRunner.ResolveFixedCommand(op, null));
        foreach (var scenario in new[] { (Code: 0, Fresh: false), (Code: 5, Fresh: false), (Code: 0, Fresh: true) })
        {
            executed = false;
            (returnCode, fresh) = scenario;
            var job = runner.StartJob(op, null);
            ElevatedDiagnosticJobStatusPayload result;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!(result = runner.PollJob(job.JobId)).IsCompleted) await Task.Delay(10, timeout.Token);
            Assert.True(executed);
            Assert.Equal(returnCode, result.ExitCode);
            Assert.Equal(returnCode == 0 && !fresh, result.Error != null);
        }

        // 5. Read-only Defender status & standard monitoring operations remain allowed in ReadOnly scope!
        Assert.True(PrivilegedOperations.IsAllowedInScope(PrivilegedOperations.GetDefenderStatus, ElevatedSessionScope.ReadOnlyMonitoringAndDiagnostics));
        Assert.True(PrivilegedOperations.IsAllowedInScope(PrivilegedOperations.SampleAdvancedSensors, ElevatedSessionScope.ReadOnlyMonitoringAndDiagnostics));
    }

    // =========================================================================
    // V-13 — Strengthen IPC identity and authorization
    // =========================================================================

    [Fact]
    public void V13_PrivilegedRequestDispatcher_EnforcesScopeDuplicateMutationProtectionAndSessionTermination()
    {
        var handlers = new RecordingOperationHandlers();

        // 1. Read-only session attempting a mutating operation -> REJECTED!
        var readOnlyDispatcher = new PrivilegedRequestDispatcher(
            TestSecret, Environment.ProcessId, handlers, ElevatedSessionScope.ReadOnlyMonitoringAndDiagnostics);

        string sfcScanReq = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(TestSecret, PrivilegedOperations.MaintSfcScanNow, "mut-1"),
            PrivilegedJson.SerializerOptions);
        using (var resp = JsonDocument.Parse(readOnlyDispatcher.HandleRawMessage(sfcScanReq, Environment.ProcessId)))
        {
            Assert.False(resp.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("scope", resp.RootElement.GetProperty("error").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, handlers.StartCalls);
        }

        // 2. Scoped mutating session allows ONLY its authorized mutation once, rejects duplicate requestId, and rejects second mutation!
        var maintDispatcher = new PrivilegedRequestDispatcher(
            TestSecret, Environment.ProcessId, handlers, ElevatedSessionScope.MaintenanceSfcScanNow);

        // First ping completes handshake
        string pingReq = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(TestSecret, PrivilegedOperations.Ping, "p-1"),
            PrivilegedJson.SerializerOptions);
        using (var pingResp = JsonDocument.Parse(maintDispatcher.HandleRawMessage(pingReq, Environment.ProcessId)))
        {
            Assert.True(pingResp.RootElement.GetProperty("ok").GetBoolean());
        }

        // Wrong mutating operation (DISM RestoreHealth on SFC ScanNow scope) -> REJECTED
        string wrongMutReq = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(TestSecret, PrivilegedOperations.MaintDismRestoreHealth, "mut-wrong"),
            PrivilegedJson.SerializerOptions);
        using (var wrongMutResp = JsonDocument.Parse(maintDispatcher.HandleRawMessage(wrongMutReq, Environment.ProcessId)))
        {
            Assert.False(wrongMutResp.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(0, handlers.StartCalls);
        }

        // Authorized SFC ScanNow -> SUCCEEDS once
        using (var okMutResp = JsonDocument.Parse(maintDispatcher.HandleRawMessage(sfcScanReq, Environment.ProcessId)))
        {
            Assert.True(okMutResp.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(1, handlers.StartCalls);
        }

        // Duplicate mutating requestId -> REJECTED (handler NOT invoked again!)
        using (var dupResp = JsonDocument.Parse(maintDispatcher.HandleRawMessage(sfcScanReq, Environment.ProcessId)))
        {
            Assert.False(dupResp.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("duplicate", dupResp.RootElement.GetProperty("error").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, handlers.StartCalls);
        }

        // Different requestId for a second mutating execution in same scoped session -> REJECTED!
        string secondMutReq = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(TestSecret, PrivilegedOperations.MaintSfcScanNow, "mut-2"),
            PrivilegedJson.SerializerOptions);
        using (var secondResp = JsonDocument.Parse(maintDispatcher.HandleRawMessage(secondMutReq, Environment.ProcessId)))
        {
            Assert.False(secondResp.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(1, handlers.StartCalls);
        }

        // 3. Raw plaintext token (without HMAC proof) -> REJECTED!
        string rawTokenReq = JsonSerializer.Serialize(
            new PrivilegedRequest(PrivilegedOperations.Ping, "raw-1", TestSecret),
            PrivilegedJson.SerializerOptions);
        using (var rawResp = JsonDocument.Parse(maintDispatcher.HandleRawMessage(rawTokenReq, Environment.ProcessId)))
        {
            Assert.False(rawResp.RootElement.GetProperty("ok").GetBoolean());
        }

        // 4. Expired / terminated session rejects subsequent requests!
        maintDispatcher.MarkSessionTerminated();
        string postTermPing = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(TestSecret, PrivilegedOperations.Ping, "p-after"),
            PrivilegedJson.SerializerOptions);
        using (var termResp = JsonDocument.Parse(maintDispatcher.HandleRawMessage(postTermPing, Environment.ProcessId)))
        {
            Assert.False(termResp.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("terminated", termResp.RootElement.GetProperty("error").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task V13_ElevatedPipeTransport_VerifiesServerIdentityRequestIdAndResponseOperation()
    {
        var userSid = WindowsIdentity.GetCurrent().User!;
        int myPid = Environment.ProcessId;
        var loopbackVerifier = new WindowsPipeServerIdentityVerifier(
            expectedServerImagePath: Environment.ProcessPath,
            allowedOwnerSids: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { userSid.Value },
            rejectSameProcessAsServer: false);

        // 1. Unexpected server identity (production verifier expects Administrators/SYSTEM owner, rejects standard user pipe!)
        string roguePipe = $"vergil-elevated-rogue-{Guid.NewGuid():N}";
        bool rogueServerReceivedBytes = false;
        using var rogueCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task rogueServer = Task.Run(async () =>
        {
            await using var s = new NamedPipeServerStream(roguePipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await s.WaitForConnectionAsync(rogueCts.Token);
            byte[] buf = new byte[16];
            int n = await s.ReadAsync(buf, rogueCts.Token);
            if (n > 0) rogueServerReceivedBytes = true;
        });

        // Strict verifier requiring BUILTIN\Administrators owner rejects a non-admin server BEFORE sending any bytes!
        bool isCurrentAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        var strictVerifier = new WindowsPipeServerIdentityVerifier(
            expectedServerImagePath: @"C:\Program Files\VERGIL\Elevated\Vergil.Elevated.exe",
            allowedOwnerSids: isCurrentAdmin
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { TrustedPrincipalPolicy.TrustedInstallerSid }
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { TrustedPrincipalPolicy.BuiltinAdministratorsSid, TrustedPrincipalPolicy.LocalSystemSid },
            rejectSameProcessAsServer: true);

        PipeExchangeResult rogueRes = await ElevatedPipeTransport.SendRequestAsync(
            roguePipe, TestSecret, PrivilegedOperations.Ping, strictVerifier);
        await rogueServer.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(rogueRes.Succeeded);
        Assert.Contains("ipc-server-identity", rogueRes.FailureStage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(rogueServerReceivedBytes); // Client MUST NOT transmit any bytes to an unverified server!

        // 2. Mismatched RequestId in server response -> REJECTED
        string badReqIdPipe = $"vergil-elevated-badreqid-{Guid.NewGuid():N}";
        Task badReqIdServer = RunSingleShotCustomResponseServerAsync(badReqIdPipe, req =>
        {
            string wrongId = "WRONG-REQUEST-ID";
            string proof = PrivilegedIpcAuthenticator.ComputeResponseProof(TestSecret, req.Operation, true, wrongId, null, "{}", myPid);
            return new PrivilegedResponse(req.Operation, true, wrongId, null, "{}", myPid, proof);
        });

        PipeExchangeResult badReqIdRes = await ElevatedPipeTransport.SendRequestAsync(
            badReqIdPipe, TestSecret, PrivilegedOperations.Ping, loopbackVerifier, explicitRequestId: "expected-id-1");
        await badReqIdServer.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(badReqIdRes.Succeeded);
        Assert.Contains("ipc-auth", badReqIdRes.FailureStage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 3. Mismatched Response Operation -> REJECTED
        string badOpPipe = $"vergil-elevated-badop-{Guid.NewGuid():N}";
        Task badOpServer = RunSingleShotCustomResponseServerAsync(badOpPipe, req =>
        {
            string wrongOp = PrivilegedOperations.Shutdown;
            string proof = PrivilegedIpcAuthenticator.ComputeResponseProof(TestSecret, wrongOp, true, req.RequestId, null, "{}", myPid);
            return new PrivilegedResponse(wrongOp, true, req.RequestId, null, "{}", myPid, proof);
        });

        PipeExchangeResult badOpRes = await ElevatedPipeTransport.SendRequestAsync(
            badOpPipe, TestSecret, PrivilegedOperations.Ping, loopbackVerifier, explicitRequestId: "expected-id-2");
        await badOpServer.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(badOpRes.Succeeded);
        Assert.Contains("ipc-auth", badOpRes.FailureStage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void V13_MaintenanceService_RequiresNativeHostAuthorization_BeyondFrontendConfirmedFlag()
    {
        var fakeElevated = new TrackingScopedElevatedClient();
        var denyAuthorizer = new FakeMutationAuthorizer(allow: false);
        using var service = new MaintenanceService(
            fakeElevated,
            mutationAuthorizer: denyAuthorizer);

        // Even when frontend sends Confirmed=true, native host denial MUST block elevated servicing!
        MaintenanceExecuteResponse resp = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.SfcScanNow, Confirmed: true));
        Assert.False(resp.Started);
        Assert.Equal(1, denyAuthorizer.PromptCount);
        Assert.Equal(0, fakeElevated.ScopedStartCalls);
    }

    // =========================================================================
    // V-14 — Bound IPC messages and deadlines
    // =========================================================================

    [Fact]
    public async Task V14_PrivilegedIpcFraming_RejectsOversizedIncompleteAndTimedOutFrames_AndSupportsCancellation()
    {
        // 1. Oversized request header (>16 KiB) rejected BEFORE payload allocation
        byte[] hugeHeader = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(hugeHeader, PrivilegedIpcFraming.MaxRequestBytes + 1);
        using (var ms = new MemoryStream(hugeHeader))
        {
            IpcFrameReadResult res = await PrivilegedIpcFraming.ReadFrameAsync(ms, PrivilegedIpcFraming.MaxRequestBytes, TimeSpan.FromSeconds(1));
            Assert.Equal(IpcFrameReadStatus.Oversized, res.Status);
        }

        // 2. Oversized response header (>256 KiB) rejected BEFORE payload allocation
        byte[] hugeRespHeader = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(hugeRespHeader, PrivilegedIpcFraming.MaxResponseBytes + 1024);
        using (var ms = new MemoryStream(hugeRespHeader))
        {
            IpcFrameReadResult res = await PrivilegedIpcFraming.ReadFrameAsync(ms, PrivilegedIpcFraming.MaxResponseBytes, TimeSpan.FromSeconds(1));
            Assert.Equal(IpcFrameReadStatus.Oversized, res.Status);
        }

        // 3. Incomplete frame (declares 100 bytes, stream ends after 10 bytes) -> deterministic IncompleteFrame
        byte[] truncated = new byte[14];
        BinaryPrimitives.WriteUInt32LittleEndian(truncated.AsSpan(0, 4), 100);
        using (var ms = new MemoryStream(truncated))
        {
            IpcFrameReadResult res = await PrivilegedIpcFraming.ReadFrameAsync(ms, PrivilegedIpcFraming.MaxRequestBytes, TimeSpan.FromSeconds(1));
            Assert.Equal(IpcFrameReadStatus.IncompleteFrame, res.Status);
        }

        // 4. Clean disconnect (0 bytes) -> Disconnected
        using (var ms = new MemoryStream())
        {
            IpcFrameReadResult res = await PrivilegedIpcFraming.ReadFrameAsync(ms, PrivilegedIpcFraming.MaxRequestBytes, TimeSpan.FromSeconds(1));
            Assert.Equal(IpcFrameReadStatus.Disconnected, res.Status);
        }

        // 5. Write rejects oversized message before sending
        using (var ms = new MemoryStream())
        {
            IpcFrameWriteResult w = await PrivilegedIpcFraming.WriteFrameAsync(
                ms, new string('x', PrivilegedIpcFraming.MaxRequestBytes + 5), PrivilegedIpcFraming.MaxRequestBytes, TimeSpan.FromSeconds(1));
            Assert.Equal(IpcFrameWriteStatus.Oversized, w.Status);
            Assert.Equal(0, ms.Length);
        }
    }

    [Fact]
    public async Task V14_ElevatedPipeServer_RejectsUnexpectedPeerEarly_HandlesStalledAndOversizedPeers_AndCancelsCleanly()
    {
        var userSid = WindowsIdentity.GetCurrent().User!;
        int myPid = Environment.ProcessId;
        var loopbackVerifier = new WindowsPipeServerIdentityVerifier(
            expectedServerImagePath: Environment.ProcessPath,
            allowedOwnerSids: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { userSid.Value },
            rejectSameProcessAsServer: false);

        // 1. Unexpected peer rejected BEFORE reading request body; server immediately serves next legitimate peer
        string pipeName = $"vergil-elevated-v14-{Guid.NewGuid():N}";
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var handlers = new RecordingOperationHandlers(serverCts);
        var dispatcher = new PrivilegedRequestDispatcher(TestSecret, myPid, handlers);
        var togglingVerifier = new SequenceClientIdentityVerifier(firstAccept: false, subsequentAccept: true);
        var server = new ElevatedPipeServer(
            pipeName,
            userSid,
            dispatcher,
            clientIdentityVerifier: togglingVerifier,
            readTimeout: TimeSpan.FromMilliseconds(350),
            writeTimeout: TimeSpan.FromMilliseconds(500));

        Task serverTask = server.RunAsync(serverCts.Token);

        // Connection 1: rejected early by peer verifier without waiting for a request body!
        using (var unexpectedClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await unexpectedClient.ConnectAsync(2000);
            // Server should disconnect immediately without us sending anything.
            byte[] probe = new byte[1];
            int n = await unexpectedClient.ReadAsync(probe, serverCts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, n);
        }

        // Connection 2: stalled unresponsive peer sends nothing -> server times out within ~350ms and stays healthy!
        using (var stalledClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await stalledClient.ConnectAsync(2000);
            byte[] probe = new byte[1];
            int n = await stalledClient.ReadAsync(probe, serverCts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, n);
        }

        // Connection 3: oversized frame header -> server disconnects immediately without crashing!
        using (var oversizedClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await oversizedClient.ConnectAsync(2000);
            byte[] hugeLen = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(hugeLen, PrivilegedIpcFraming.MaxRequestBytes + 999);
            await oversizedClient.WriteAsync(hugeLen, serverCts.Token);
            await oversizedClient.FlushAsync(serverCts.Token);
            byte[] probe = new byte[1];
            int n = await oversizedClient.ReadAsync(probe, serverCts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, n);
        }

        // Connection 4: legitimate client still succeeds immediately!
        PipeExchangeResult okRes = await ElevatedPipeTransport.SendRequestAsync(
            pipeName, TestSecret, PrivilegedOperations.Ping, loopbackVerifier);
        Assert.True(okRes.Succeeded, okRes.FailureStage);
        Assert.True(okRes.Response!.Ok);

        // Shutdown server cleanly
        PipeExchangeResult shutRes = await ElevatedPipeTransport.SendRequestAsync(
            pipeName, TestSecret, PrivilegedOperations.Shutdown, loopbackVerifier, pinnedServerPid: okRes.VerifiedServerPid);
        Assert.True(shutRes.Succeeded);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task V14_ClientHandlesUnresponsiveServerDeadline_AndCancellationDuringShutdownWithoutDeadlock()
    {
        var userSid = WindowsIdentity.GetCurrent().User!;
        var loopbackVerifier = new WindowsPipeServerIdentityVerifier(
            expectedServerImagePath: Environment.ProcessPath,
            allowedOwnerSids: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { userSid.Value },
            rejectSameProcessAsServer: false);

        // 1. Unresponsive server (accepts request, never replies) -> client times out within bounded read deadline!
        string stalledPipe = $"vergil-elevated-stalled-{Guid.NewGuid():N}";
        using var holdServer = new ManualResetEventSlim(false);
        Task stalledServer = Task.Run(async () =>
        {
            await using var s = new NamedPipeServerStream(stalledPipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await s.WaitForConnectionAsync();
            _ = await PrivilegedIpcFraming.ReadFrameAsync(s, PrivilegedIpcFraming.MaxRequestBytes, TimeSpan.FromSeconds(2));
            holdServer.Wait(TimeSpan.FromSeconds(5));
        });

        var sw = Stopwatch.StartNew();
        PipeExchangeResult timeoutRes = await ElevatedPipeTransport.SendRequestAsync(
            stalledPipe,
            TestSecret,
            PrivilegedOperations.Ping,
            loopbackVerifier,
            readTimeout: TimeSpan.FromMilliseconds(300));
        sw.Stop();
        holdServer.Set();
        await stalledServer.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(timeoutRes.Succeeded);
        Assert.Contains("TimedOut", timeoutRes.FailureStage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected bounded timeout, took {sw.Elapsed}");

        // 2. Shutdown cancellation while IPC read is pending completes promptly!
        string cancelPipe = $"vergil-elevated-cancel-{Guid.NewGuid():N}";
        using var cancelHold = new ManualResetEventSlim(false);
        Task cancelServer = Task.Run(async () =>
        {
            await using var s = new NamedPipeServerStream(cancelPipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await s.WaitForConnectionAsync();
            _ = await PrivilegedIpcFraming.ReadFrameAsync(s, PrivilegedIpcFraming.MaxRequestBytes, TimeSpan.FromSeconds(2));
            cancelHold.Wait(TimeSpan.FromSeconds(5));
        });

        using var shutdownCts = new CancellationTokenSource();
        Task<PipeExchangeResult> pendingCall = ElevatedPipeTransport.SendRequestAsync(
            cancelPipe,
            TestSecret,
            PrivilegedOperations.Ping,
            loopbackVerifier,
            readTimeout: TimeSpan.FromSeconds(30),
            cancellationToken: shutdownCts.Token);

        await Task.Delay(150);
        shutdownCts.Cancel();
        PipeExchangeResult cancelRes = await pendingCall.WaitAsync(TimeSpan.FromSeconds(2));
        cancelHold.Set();
        await cancelServer.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(cancelRes.Succeeded);
        Assert.Contains("Cancelled", cancelRes.FailureStage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // V-15 — Process containment & unresolved detached servicing semantics
    // =========================================================================

    [Fact]
    public async Task V15_DetachedServicing_WorkerDisposeMarksPendingReconciliation_WithoutKillingInertChildOrDeletingCaptureLog()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"vergil-v15-det-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");

        try
        {
            Process? spawnedInertChild = null;
            string? createdCapturePath = null;

            using var runner = new ElevatedDiagnosticRunner(
                servicingLogDirectory: tempDir,
                externalServicingActiveCheck: () => false,
                directoryProtector: new PassThroughProtector(),
                detachedStarter: (_, _, _, outDir, jobId) =>
                {
                    // Launch harmless inert ping.exe (never SFC/DISM) with exclusive capture file.
                    string captureFile = Path.Combine(outDir, $"servicing-{jobId}.log");
                    File.WriteAllText(captureFile, "Inert servicing fixture started\n");
                    createdCapturePath = captureFile;

                    spawnedInertChild = Process.Start(new ProcessStartInfo
                    {
                        FileName = pingExe,
                        Arguments = "-n 4 127.0.0.1",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    })!;

                    // Give DetachedServicingHandle an independent OS handle (matching CreateProcessW ownership semantics)
                    // so disposing the runner's handle never invalidates the test's observation handle.
                    using Process independentView = Process.GetProcessById(spawnedInertChild.Id);
                    var ownedCopy = new Microsoft.Win32.SafeHandles.SafeProcessHandle(
                        DuplicateCurrentProcessHandle(independentView.SafeHandle.DangerousGetHandle()),
                        ownsHandle: true);

                    return new ServicingProcessLauncher.DetachedServicingHandle
                    {
                        ProcessId = spawnedInertChild.Id,
                        ProcessHandle = ownedCopy,
                        OutputFilePath = captureFile
                    };
                },
                applyRestrictiveCaptureFileAcl: false);

            ElevatedDiagnosticJobStartPayload started = runner.StartJob(PrivilegedOperations.MaintDismStartComponentCleanup, null);

            // Wait until the inert child has launched and been recorded
            var waitUntil = DateTimeOffset.UtcNow.AddSeconds(5);
            while (spawnedInertChild is null && DateTimeOffset.UtcNow < waitUntil)
            {
                await Task.Delay(25);
            }
            Assert.NotNull(spawnedInertChild);

            // Simulate worker shutdown while detached servicing is still running!
            runner.Dispose();
            await Task.Delay(350);

            ElevatedDiagnosticJobStatusPayload pollAfterDispose = runner.PollJob(started.JobId);
            Assert.False(pollAfterDispose.IsCompleted);           // MUST NEVER falsely report Completed!
            Assert.True(pollAfterDispose.PendingReconciliation);  // MUST report PendingReconciliation!
            Assert.Equal(spawnedInertChild!.Id, pollAfterDispose.DetachedProcessId);
            Assert.True(File.Exists(createdCapturePath));         // Capture log preserved for reconciliation!

            // Inert child must NOT have been forcibly terminated by runner.Dispose(); let it exit cleanly.
            Assert.True(spawnedInertChild.WaitForExit(8000));
            Assert.Equal(0, spawnedInertChild.ExitCode);
            spawnedInertChild.Dispose();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task V15_MaintenanceService_RecordsPendingReconciliation_WhenElevatedWorkerDisconnectsMidServicing()
    {
        var disconnectClient = new DisconnectMidServicingElevatedClient();
        using var service = new MaintenanceService(
            disconnectClient,
            mutationAuthorizer: new FakeMutationAuthorizer(allow: true));

        MaintenanceExecuteResponse start = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.DismStartComponentCleanup, Confirmed: true));
        Assert.True(start.Started);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && service.GetStateSnapshot().Progress.IsRunning)
        {
            await Task.Delay(30);
        }

        MaintenanceExecutionResult result = service.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.DismStartComponentCleanup];
        Assert.Equal(MaintenanceOperationStatus.PendingReconciliation, result.Status);
        Assert.NotEqual(MaintenanceOperationStatus.Completed, result.Status);

        IReadOnlyList<DetachedServicingReconciliationRecord> unresolved = service.GetUnresolvedDetachedOperations();
        DetachedServicingReconciliationRecord rec = Assert.Single(unresolved);
        Assert.Equal(MaintenanceOperationIds.DismStartComponentCleanup, rec.OperationId);
        Assert.Equal(43210, rec.DetachedProcessId);
    }

    // =========================================================================
    // Test Doubles & Helpers
    // =========================================================================

    private sealed class FakeTokenInspector(DesktopTokenInspectionResult result) : IProcessTokenInspector
    {
        public DesktopTokenInspectionResult InspectCurrentProcessToken() => result;
    }

    private sealed class ThrowingTokenInspector : IProcessTokenInspector
    {
        public DesktopTokenInspectionResult InspectCurrentProcessToken() =>
            throw new InvalidOperationException("Simulated token query failure");
    }

    private sealed class DictionarySecurityDescriptorReader(SecurityDescriptorSnapshot defaultSnapshot) : ISecurityDescriptorReader
    {
        public Dictionary<string, SecurityDescriptorSnapshot> Overrides { get; } = new(StringComparer.OrdinalIgnoreCase);

        public SecurityDescriptorSnapshot ReadNamedFileSecurityDescriptor(string path) =>
            Overrides.TryGetValue(path, out SecurityDescriptorSnapshot? snap) ? snap : defaultSnapshot;

        public SecurityDescriptorSnapshot ReadHandleSecurityDescriptor(IntPtr handle) => defaultSnapshot;
    }

    private sealed class FakeBootstrapTokenStore : IBootstrapTokenStore
    {
        public bool ThrowOnCreate { get; set; }
        public bool FailCleanup { get; set; }
        public int CleanupCalls { get; private set; }
        public string? LastCreatedToken { get; private set; }

        public BootstrapTokenArtifact CreateProtectedTokenFile(string token)
        {
            if (ThrowOnCreate)
            {
                throw new UnauthorizedAccessException("Simulated ACL setup failure");
            }
            LastCreatedToken = token;
            return new BootstrapTokenArtifact(@"C:\Users\demo\AppData\Local\VERGIL\ipc\token-fake.tmp", new FileObjectIdentity(1, 2));
        }

        public BootstrapTokenCleanupResult CleanupTokenFile(BootstrapTokenArtifact artifact)
        {
            CleanupCalls++;
            return FailCleanup
                ? new BootstrapTokenCleanupResult(false, false, "Simulated cleanup error")
                : new BootstrapTokenCleanupResult(true, false);
        }
    }

    private sealed class CountingFakeLauncher(ElevatedLaunchOutcome outcome) : IElevatedProcessLauncher
    {
        public int Calls { get; private set; }
        public string Arguments { get; private set; } = "";
        public ElevatedLaunchResult LaunchElevated(string executablePath, string arguments)
        {
            Calls++;
            Arguments = arguments;
            return new ElevatedLaunchResult(outcome, null, outcome == ElevatedLaunchOutcome.DeniedByUser ? "Denied" : "Failed");
        }
    }

    private sealed class StubTrustedDeploymentPolicy(bool trusted) : ITrustedDeploymentPolicy
    {
        public TrustedDeploymentCheckResult ValidateElevatedExecutable(string candidatePath) =>
            new(trusted, candidatePath, trusted ? "Trusted" : "Untrusted");
    }

    private sealed class StubSafeEnvPolicy(bool safe) : ILaunchEnvironmentPolicy
    {
        public LaunchEnvironmentCheckResult ValidateLaunchEnvironment() =>
            new(safe, Array.Empty<string>(), safe ? "Clean" : "Unsafe");
    }

    private sealed class CapturingActivitySink : Vergil.Core.Persistence.IActivityEventSink
    {
        public List<Vergil.Core.Persistence.ActivityEventCreateRequest> Events { get; } = new();
        public void RecordEvent(Vergil.Core.Persistence.ActivityEventCreateRequest request) => Events.Add(request);
    }

    private sealed class FakeServicingDirectoryFileSystem(
        string programDataRoot,
        SecurityDescriptorSnapshot programDataSnapshot,
        SecurityDescriptorSnapshot defaultTrustedSnapshot) : IServicingDirectoryFileSystem
    {
        public int CreatedCount { get; private set; }
        public Dictionary<string, SecurityDescriptorSnapshot> DescriptorOverrides { get; } = new(StringComparer.OrdinalIgnoreCase);

        public AtomicDirectoryCreateResult CreateDirectoryWithSecurityDescriptor(string path, byte[] securityDescriptorBytes)
        {
            if (Directory.Exists(path))
            {
                return new AtomicDirectoryCreateResult(AtomicDirectoryCreateStatus.AlreadyExists, 183);
            }
            Directory.CreateDirectory(path);
            CreatedCount++;
            return new AtomicDirectoryCreateResult(AtomicDirectoryCreateStatus.Created);
        }

        public DirectoryHandleInspectionResult InspectDirectoryHandle(string path)
        {
            string full = Path.GetFullPath(path);
            SecurityDescriptorSnapshot snap;
            if (DescriptorOverrides.TryGetValue(full, out SecurityDescriptorSnapshot? custom))
            {
                snap = custom;
            }
            else if (full.TrimEnd('\\').Equals(Path.GetFullPath(programDataRoot).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                snap = programDataSnapshot;
            }
            else
            {
                snap = defaultTrustedSnapshot;
            }

            return new DirectoryHandleInspectionResult(
                Opened: true,
                IsDirectory: true,
                IsReparsePoint: false,
                CanonicalPath: full,
                VolumeSerialNumber: 1,
                FileIndex: (ulong)Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(full)) + 1,
                SecurityDescriptor: snap);
        }
    }

    private sealed class FailingDirectoryProtector(string message) : IServicingOutputDirectoryProtector
    {
        public VerifiedServicingDirectory EnsureAndValidateProtectedDirectory(string directory) => throw new InvalidOperationException(message);
    }

    private sealed class PassThroughProtector : IServicingOutputDirectoryProtector
    {
        public VerifiedServicingDirectory EnsureAndValidateProtectedDirectory(string directory)
        {
            Directory.CreateDirectory(directory);
            return new VerifiedServicingDirectory(Path.GetFullPath(directory), 1, 1);
        }
    }

    private sealed class RecordingOperationHandlers(CancellationTokenSource? cts = null) : IElevatedOperationHandlers
    {
        public int StartCalls { get; private set; }
        public HelperCapabilitiesPayload GetCapabilities() =>
            new(true, false, null, false, PrivilegedOperations.AllowedOperations.ToList());
        public AdvancedSensorSnapshotPayload SampleAdvancedSensors(bool allowActiveGpuPolling, bool includeMotherboardFans) =>
            new(DateTimeOffset.UtcNow, false, null, null, null, null, null, [], [], [], []);
        public DefenderStatus GetDefenderStatus() =>
            new(DateTimeOffset.UtcNow, DefenderProtectionState.Active, "Active", "Normal", true, true, true, true, true, null, null, null, null, [], "Fixture", true);
        public ElevatedDiagnosticJobStartPayload StartDiagnosticJob(string operation, string? volumeLetter)
        {
            StartCalls++;
            return new("0123456789abcdef0123456789abcdef", operation, true, DateTimeOffset.UtcNow);
        }
        public ElevatedDiagnosticJobStatusPayload PollDiagnosticJob(string jobId) =>
            new(jobId, PrivilegedOperations.MaintSfcScanNow, true, false, true, 0, "ok", null, 10);
        public ElevatedDiagnosticCancelPayload CancelDiagnosticJob(string jobId) =>
            new(jobId, false, true, "Deferred");
        public void RequestShutdown() { try { cts?.Cancel(); } catch { } }
    }

    private sealed class SequenceClientIdentityVerifier(bool firstAccept, bool subsequentAccept) : IPipeClientIdentityVerifier
    {
        private int _calls;
        public bool VerifyConnectedClient(int clientPid, out string? failureReason)
        {
            int n = Interlocked.Increment(ref _calls);
            bool ok = n == 1 ? firstAccept : subsequentAccept;
            failureReason = ok ? null : "Rejected unexpected client";
            return ok;
        }
    }

    private sealed class FakeMutationAuthorizer(bool allow) : IPrivilegedMutationAuthorizer
    {
        public int PromptCount { get; private set; }
        public bool ConfirmPrivilegedMutation(string operationId, string displayName, string exactCommandOrScope, string consequences)
        {
            PromptCount++;
            return allow;
        }
    }

    private sealed class TrackingScopedElevatedClient : IElevatedDiagnosticsClient
    {
        public int ScopedStartCalls { get; private set; }
        public bool IsElevatedHelperConnected => false;
        public bool EnsureElevatedForDiagnostics(out string? failureReason) { failureReason = null; return true; }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error)
        {
            payload = null;
            error = "Not used";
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
            return new PrivilegedOperationStartResult(
                PrivilegedOperationStartOutcome.NotStarted,
                Operation: operation,
                RequestId: "track-req-1",
                AttemptedAtUtc: DateTimeOffset.UtcNow,
                Error: "Blocked in test");
        }
    }

    private sealed class DisconnectMidServicingElevatedClient : IElevatedDiagnosticsClient
    {
        public bool IsElevatedHelperConnected => true;
        public bool EnsureElevatedForDiagnostics(out string? failureReason) { failureReason = null; return true; }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error)
        {
            payload = null;
            error = "Use scoped";
            return false;
        }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
        {
            payload = null;
            error = "Disconnected";
            return false;
        }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
        {
            payload = null;
            error = "Disconnected";
            return false;
        }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation)
        {
            return new PrivilegedOperationStartResult(
                PrivilegedOperationStartOutcome.Started,
                Operation: operation,
                RequestId: "mid-serv-req-1",
                AttemptedAtUtc: DateTimeOffset.UtcNow,
                Session: new DisconnectingScopedSession(),
                Payload: new("aaaabbbbccccdddd1111222233334444", operation, true, DateTimeOffset.UtcNow),
                RequestTransmissionAttempted: true);
        }

        private sealed class DisconnectingScopedSession : IElevatedScopedOperationSession
        {
            private int _polls;
            public ElevatedSessionScope Scope => ElevatedSessionScope.MaintenanceDismStartComponentCleanup;
            public bool TryPollJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
            {
                _polls++;
                if (_polls == 1)
                {
                    error = null;
                    payload = new(jobId, PrivilegedOperations.MaintDismStartComponentCleanup, false, false, true, null, null, null, 100,
                        ProgressPercent: 25, DetachedProcessId: 43210, CaptureFilePath: @"C:\ProgramData\VERGIL\servicing\servicing-test.log");
                    return true;
                }
                payload = null;
                error = "Worker shut down while detached servicing remains running.";
                return false;
            }
            public bool TryCancelJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
            {
                payload = new(jobId, false, true, "Deferred");
                error = null;
                return true;
            }
            public void Dispose() { }
        }
    }

    private static Task RunSingleShotCustomResponseServerAsync(
        string pipeName,
        Func<PrivilegedRequest, PrivilegedResponse> buildResponse)
    {
        return Task.Run(async () =>
        {
            await using var s = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await s.WaitForConnectionAsync();
            IpcFrameReadResult reqFrame = await PrivilegedIpcFraming.ReadFrameAsync(s, PrivilegedIpcFraming.MaxRequestBytes, TimeSpan.FromSeconds(2));
            if (reqFrame.Status != IpcFrameReadStatus.Ok || reqFrame.Payload is null) return;
            PrivilegedRequest req = JsonSerializer.Deserialize<PrivilegedRequest>(reqFrame.Payload, PrivilegedJson.DeserializerOptions)!;
            PrivilegedResponse resp = buildResponse(req);
            string respJson = JsonSerializer.Serialize(resp, PrivilegedJson.SerializerOptions);
            await PrivilegedIpcFraming.WriteFrameAsync(s, respJson, PrivilegedIpcFraming.MaxResponseBytes, TimeSpan.FromSeconds(2));
        });
    }

    private static IntPtr DuplicateCurrentProcessHandle(IntPtr sourceHandle)
    {
        IntPtr current = GetCurrentProcess();
        Assert.True(DuplicateHandle(current, sourceHandle, current, out IntPtr target, 0, false, 0x00000002u /* DUPLICATE_SAME_ACCESS */));
        return target;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(
        IntPtr hSourceProcessHandle,
        IntPtr hSourceHandle,
        IntPtr hTargetProcessHandle,
        out IntPtr lpTargetHandle,
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwOptions);

    private static void CreateDirectoryJunction(string junctionPath, string targetDir)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetDir}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        proc.WaitForExit(5000);
        Assert.Equal(0, proc.ExitCode);
    }
}
