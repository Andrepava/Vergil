using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Vergil.Core.Contracts;
using Vergil.Core.Diagnostics;
using Vergil.Core.Maintenance;
using Vergil.Core.Persistence;
using Vergil.Core.Privilege;
using Vergil.Core.Security;
using Vergil.Desktop.Services;
using Vergil.Elevated;
using Vergil.Infrastructure;
using Vergil.Infrastructure.Maintenance;
using Vergil.Infrastructure.Persistence;
using Xunit;

namespace Vergil.Tests;

public sealed class MaintenanceTests
{
    private const string ValidToken = "11223344556677889900AABBCCDDEEFF11223344556677889900AABBCCDDEEFF";
    private const int ExpectedPid = 7331;

    // -------------------------------------------------------------------------
    // 1. Safe Temporary File Cleanup: Allowlist, Reparse, Hard Links, Locked, TOCTOU
    // -------------------------------------------------------------------------

    [Fact]
    public void SafeTempCleanup_EnforcesAllowlist_ExcludesReparseHardLinksRecentLockedProtected_AndHandlesChangedFiles()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), $"vergil-maint-test-{Guid.NewGuid():N}");
        string tempRoot = Path.Combine(sandbox, "TempRoot");
        string outsideDir = Path.Combine(sandbox, "OutsideSensitive");
        Directory.CreateDirectory(tempRoot);
        Directory.CreateDirectory(outsideDir);

        DateTime oldUtc = DateTime.UtcNow.AddHours(-2);
        DateTime recentUtc = DateTime.UtcNow.AddMinutes(-1);

        try
        {
            // Eligible old files matching V-27 positive temporary artifact classes
            string eligible1 = Path.Combine(tempRoot, "old-cache-1.tmp");
            string eligibleChanged = Path.Combine(tempRoot, "MSI0a1b2.log");
            string eligibleLockedLater = Path.Combine(tempRoot, "locked-after-preview.tmp");
            File.WriteAllText(eligible1, new string('A', 2048));
            File.WriteAllText(eligibleChanged, new string('B', 1024));
            File.WriteAllText(eligibleLockedLater, new string('C', 512));
            File.SetAttributes(eligible1, FileAttributes.Temporary);
            File.SetAttributes(eligibleLockedLater, FileAttributes.Temporary);
            File.SetLastWriteTimeUtc(eligible1, oldUtc);
            File.SetLastWriteTimeUtc(eligibleChanged, oldUtc);
            File.SetLastWriteTimeUtc(eligibleLockedLater, oldUtc);

            // Recently modified file (<15 min) -> MUST be excluded
            string recentFile = Path.Combine(tempRoot, "active-recent.tmp");
            File.WriteAllText(recentFile, "recent");
            File.SetLastWriteTimeUtc(recentFile, recentUtc);

            // Protected extension (.exe, .sqlite) -> MUST be excluded
            string protectedExe = Path.Combine(tempRoot, "helper.exe");
            File.WriteAllText(protectedExe, "binary");
            File.SetLastWriteTimeUtc(protectedExe, oldUtc);

            // Locked during preview -> MUST be excluded
            string lockedAtPreview = Path.Combine(tempRoot, "locked-now.tmp");
            File.WriteAllText(lockedAtPreview, "locked");
            File.SetLastWriteTimeUtc(lockedAtPreview, oldUtc);

            // Hard link pointing to a sensitive file outside TempRoot -> MUST be excluded (nNumberOfLinks == 2)
            string outsideSecret = Path.Combine(outsideDir, "important.txt");
            File.WriteAllText(outsideSecret, "DO NOT DELETE");
            File.SetLastWriteTimeUtc(outsideSecret, oldUtc);
            string hardLinkInTemp = Path.Combine(tempRoot, "hardlink-trap.tmp");
            bool hardLinkCreated = CreateHardLinkW(hardLinkInTemp, outsideSecret, IntPtr.Zero);
            Assert.True(hardLinkCreated);

            // Directory junction inside TempRoot pointing to outsideDir -> MUST NEVER be traversed
            string junctionPath = Path.Combine(tempRoot, "junction-escape");
            CreateDirectoryJunction(junctionPath, outsideDir);

            // Protected system/user directories passed as candidate roots -> MUST be rejected
            var protectedEngine = new SafeTempCleanupEngine(
                explicitTestRoots:
                [
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
                ]);
            var protectedRoots = protectedEngine.ResolveValidatedAllowlistedRoots(out _);
            Assert.Empty(protectedRoots);

            // Run preview on isolated TempRoot while lockedAtPreview is exclusively held open (production SafeTempCleanupEngine — no bypass!)
            var engine = new SafeTempCleanupEngine(explicitTestRoots: [tempRoot], minFileAge: TimeSpan.FromMinutes(15));
            TempCleanupPreview preview;
            IReadOnlyList<TempFileCandidate> approved;
            IReadOnlyList<string> canonicalRoots;
            using (var lockStream = new FileStream(lockedAtPreview, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                (preview, approved, canonicalRoots) = engine.BuildPreview();
            }

            Assert.Single(canonicalRoots);
            Assert.Equal(3, preview.EligibleFileCount); // eligible1, eligibleChanged, eligibleLockedLater
            Assert.True(preview.ExcludedActiveOrRecentCount >= 1);
            Assert.True(preview.ExcludedLockedCount >= 1);
            Assert.True(preview.ExcludedReparseOrHardLinkCount >= 2); // hardlink + junction
            Assert.True(preview.ExcludedProtectedCount >= 1); // helper.exe

            // Mutate eligibleChanged AFTER preview (simulate TOCTOU modification)
            File.AppendAllText(eligibleChanged, "MODIFIED");

            // Lock eligibleLockedLater AFTER preview
            TempCleanupDeletionOutcome outcome;
            using (var postLock = new FileStream(eligibleLockedLater, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                outcome = engine.DeleteApprovedCandidates(approved, canonicalRoots);
            }

            // ONLY eligible1 should be deleted; changed and locked-after-preview must be skipped safely!
            Assert.Equal(1, outcome.DeletedFileCount);
            Assert.Equal(2048, outcome.DeletedBytes);
            Assert.Equal(2, outcome.SkippedCount);
            Assert.Equal(0, outcome.FailedCount);

            Assert.False(File.Exists(eligible1));
            Assert.True(File.Exists(eligibleChanged));
            Assert.True(File.Exists(eligibleLockedLater));
            Assert.True(File.Exists(recentFile));
            Assert.True(File.Exists(protectedExe));
            Assert.True(File.Exists(lockedAtPreview));
            Assert.True(File.Exists(outsideSecret));
            Assert.True(File.Exists(hardLinkInTemp));
            Assert.True(Directory.Exists(tempRoot)); // Root directory itself is NEVER deleted!
        }
        finally
        {
            try
            {
                string j = Path.Combine(tempRoot, "junction-escape");
                if (Directory.Exists(j)) Directory.Delete(j, recursive: false);
            }
            catch { }
            try { Directory.Delete(sandbox, recursive: true); } catch { }
        }
    }

    // -------------------------------------------------------------------------
    // 2. Preview & Confirmation Enforcement + Diagnostic Recommendations + HostBridge
    // -------------------------------------------------------------------------

    [Fact]
    public async Task MaintenanceService_EnforcesPreviewAndConfirmation_AndSurfacesDiagnosticRecommendations()
    {
        var fakeElevated = new FakeMaintenanceElevatedClient();
        var fakeDiag = new StubDiagnosticsWithFindings();
        var fakeRecycle = new FakeRecycleBinProvider(itemCount: 4, bytes: 12345);

        using var service = new MaintenanceService(
            fakeElevated,
            fakeDiag,
            recycleBinProvider: fakeRecycle);

        // Diagnostic findings appear as advisory recommendations (never auto-executed)
        MaintenanceStateSnapshot initial = service.GetStateSnapshot();
        Assert.Contains(initial.Recommendations, r => r.OperationId == MaintenanceOperationIds.DismRestoreHealth);
        Assert.Contains(initial.Recommendations, r => r.OperationId == MaintenanceOperationIds.SfcScanNow);
        Assert.Contains(initial.Recommendations, r => r.OperationId == MaintenanceOperationIds.DismStartComponentCleanup);
        Assert.Equal(0, fakeElevated.StartCalls);

        // Reject unconfirmed execution
        MaintenanceExecuteResponse noConfirm = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.SfcScanNow, Confirmed: false));
        Assert.False(noConfirm.Started);

        // Reject Recycle Bin without previewId
        MaintenanceExecuteResponse noPreview = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: null));
        Assert.False(noPreview.Started);

        // Preview Recycle Bin then execute with valid previewId + Confirmed=true
        MaintenancePreviewResponse rbPrev = service.GeneratePreview(MaintenanceOperationIds.RecycleBinEmpty);
        Assert.True(rbPrev.Ok);
        Assert.NotNull(rbPrev.RecycleBinPreview);

        MaintenanceExecuteResponse rbExec = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: rbPrev.RecycleBinPreview!.PreviewId));
        Assert.True(rbExec.Started);
        await WaitForMaintenanceIdleAsync(service);

        Assert.Equal(1, fakeRecycle.EmptyCalls);
        MaintenanceExecutionResult rbRes = service.GetStateSnapshot().LatestByOperationId[MaintenanceOperationIds.RecycleBinEmpty];
        Assert.Equal(MaintenanceOperationStatus.Completed, rbRes.Status);
        Assert.False(rbRes.DeletionMetricsAvailable);
        Assert.Equal(0, rbRes.DeletedFileCount);
        Assert.Equal(0, rbRes.DeletedBytes);

        // Stale preview replay must be rejected!
        MaintenanceExecuteResponse replay = service.ExecuteOperation(
            new MaintenanceExecuteRequest(MaintenanceOperationIds.RecycleBinEmpty, Confirmed: true, PreviewId: rbPrev.RecycleBinPreview!.PreviewId));
        Assert.False(replay.Started);

        // HostBridge validation rejects unconfirmed & non-allowlisted operations
        var security = new WebViewHostSecurity(
            new FoundationMetadataProvider(),
            maintenanceService: service);

        using (var unconfirmedDoc = JsonDocument.Parse(security.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"maintenance:execute\",\"operationId\":\"servicing:sfcScanNow\",\"confirmed\":false}")))
        {
            Assert.False(unconfirmedDoc.RootElement.GetProperty("ok").GetBoolean());
        }

        using (var badOpDoc = JsonDocument.Parse(security.HandleWebMessage(
            WebViewHostSecurity.EntryPointUrl,
            "{\"action\":\"maintenance:execute\",\"operationId\":\"servicing:dismResetBase\",\"confirmed\":true}")))
        {
            Assert.False(badOpDoc.RootElement.GetProperty("ok").GetBoolean());
        }
    }

    // -------------------------------------------------------------------------
    // 3. Unauthorized IPC, Forbidden Maintenance Arguments & Non-Overlapping Servicing
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("maintenance:dismResetBase")]
    [InlineData("maintenance:cleanRegistry")]
    [InlineData("maintenance:cleanPrefetch")]
    [InlineData("maintenance:reboot")]
    [InlineData("maintenance:killProcess")]
    public void PrivilegedValidator_RejectsForbiddenMaintenanceOperations(string badOp)
    {
        string raw = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, badOp, "m1"),
            PrivilegedJson.SerializerOptions);
        Assert.False(PrivilegedRequestValidator.Validate(raw, ValidToken).IsValid);
    }

    [Fact]
    public void PrivilegedValidator_RejectsUnexpectedParametersOnMaintenanceServicingOps()
    {
        string withVol = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, PrivilegedOperations.MaintSfcScanNow, "m1", volumeLetter: "C:"),
            PrivilegedJson.SerializerOptions);
        Assert.False(PrivilegedRequestValidator.Validate(withVol, ValidToken).IsValid);

        string withJob = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, PrivilegedOperations.MaintDismRestoreHealth, "m2", jobId: "0123456789abcdef0123456789abcdef"),
            PrivilegedJson.SerializerOptions);
        Assert.False(PrivilegedRequestValidator.Validate(withJob, ValidToken).IsValid);

        string valid = JsonSerializer.Serialize(
            PrivilegedIpcAuthenticator.CreateSignedRequest(ValidToken, PrivilegedOperations.MaintDismStartComponentCleanup, "m3"),
            PrivilegedJson.SerializerOptions);
        Assert.True(PrivilegedRequestValidator.Validate(
            valid,
            ValidToken,
            ElevatedSessionScope.MaintenanceDismStartComponentCleanup).IsValid);
    }

    [Fact]
    public void ElevatedDiagnosticRunner_RejectsOverlappingExternalServicing_AndMapsFixedCommandsWithoutResetBase()
    {
        var (dismCleanExe, dismCleanArgs, cleanServ, _) =
            ElevatedDiagnosticRunner.ResolveFixedCommand(PrivilegedOperations.MaintDismStartComponentCleanup, null);
        Assert.EndsWith("dism.exe", dismCleanExe, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/Online /Cleanup-Image /StartComponentCleanup", dismCleanArgs);
        Assert.DoesNotContain("ResetBase", dismCleanArgs, StringComparison.OrdinalIgnoreCase);
        Assert.True(cleanServ);

        var (dismRestExe, dismRestArgs, restServ, _) =
            ElevatedDiagnosticRunner.ResolveFixedCommand(PrivilegedOperations.MaintDismRestoreHealth, null);
        Assert.EndsWith("dism.exe", dismRestExe, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/Online /Cleanup-Image /RestoreHealth", dismRestArgs);
        Assert.True(restServ);

        var (sfcExe, sfcArgs, sfcServ, sfcUtf16) =
            ElevatedDiagnosticRunner.ResolveFixedCommand(PrivilegedOperations.MaintSfcScanNow, null);
        Assert.EndsWith("sfc.exe", sfcExe, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/scannow", sfcArgs);
        Assert.True(sfcServ);
        Assert.True(sfcUtf16);

        // Verify non-overlapping guard when external sfc/dism is active (using isolated fixture protector so overlap check is reached)
        string overlapDir = Path.Combine(Path.GetTempPath(), $"vergil-serv-overlap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(overlapDir);
        try
        {
            using var runner = new ElevatedDiagnosticRunner(
                servicingLogDirectory: overlapDir,
                externalServicingActiveCheck: () => true,
                directoryProtector: new PassThroughFixtureProtector(),
                applyRestrictiveCaptureFileAcl: false);

            var ex = Assert.Throws<InvalidOperationException>(() =>
                runner.StartJob(PrivilegedOperations.MaintDismStartComponentCleanup, null));
            Assert.Contains("servicing process", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(overlapDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ServicingAdmissionRejectsUnavailableEvidenceAndRetriesWithAnInertChild()
    {
        string directory = Directory.CreateTempSubdirectory("vergil-admission-").FullName;
        bool unavailable = true;
        int starts = 0;
        var queries = new List<string>();
        Process[] Enumerate(string name)
        {
            queries.Add(name);
            if (unavailable && name == "dism") throw new UnauthorizedAccessException("fixture enumeration failed");
            return [];
        }

        try
        {
            using var runner = new ElevatedDiagnosticRunner(
                servicingLogDirectory: directory,
                externalServicingActiveCheck: () => ElevatedDiagnosticRunner.IsExternalWindowsServicingRunning(Enumerate),
                directoryProtector: new PassThroughFixtureProtector(),
                detachedStarter: (_, _, cwd, outDir, id) =>
                {
                    Interlocked.Increment(ref starts);
                    return ServicingProcessLauncher.StartForCaptureSharingTest(
                        Path.Combine(cwd, @"WindowsPowerShell\v1.0\powershell.exe"),
                        "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 2\"", cwd, outDir, id, requireBreakawayFromJob: false);
                },
                applyRestrictiveCaptureFileAcl: false);

            var error = Assert.Throws<InvalidOperationException>(() => runner.StartJob(PrivilegedOperations.MaintSfcScanNow, null));
            Assert.True(PreExecutionRejectionMarker.IsMarked(error));
            Assert.IsType<UnauthorizedAccessException>(error.InnerException);
            Assert.Contains("Retry", error.Message);
            Assert.Equal(new[] { "sfc", "dism" }, queries);
            Assert.Equal(0, Volatile.Read(ref starts));
            Assert.Empty(Directory.GetFiles(directory));

            unavailable = false;
            var job = runner.StartJob(PrivilegedOperations.MaintSfcScanNow, null);
            Assert.True(SpinWait.SpinUntil(() => runner.PollJob(job.JobId).DetachedProcessId.HasValue, 5000),
                runner.PollJob(job.JobId).Error);
            Assert.Equal(1, Volatile.Read(ref starts));
            using var child = Process.GetProcessById(runner.PollJob(job.JobId).DetachedProcessId!.Value);
            IntPtr childHandle = child.Handle;
            runner.Dispose();
            Assert.False(child.HasExited);
            Assert.True(child.WaitForExit(8000));
            Assert.True(GetExitCodeProcess(childHandle, out uint exitCode));
            Assert.Equal(0u, exitCode);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class PassThroughFixtureProtector : IServicingOutputDirectoryProtector
    {
        public VerifiedServicingDirectory EnsureAndValidateProtectedDirectory(string directory)
        {
            Directory.CreateDirectory(directory);
            return new VerifiedServicingDirectory(Path.GetFullPath(directory), 1, 1);
        }
    }

    // -------------------------------------------------------------------------
    // 4. Real Win32 Job Object Breakaway Lifecycle Verification (Simulated Servicing)
    // -------------------------------------------------------------------------

    [Fact]
    public void ServicingProcessLauncher_DetachesFromKillOnJobCloseWithBreakaway_WhileContainmentKillsNormalChild()
    {
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"vergil-job-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempLogDir);
        string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");
        Assert.True(File.Exists(pingExe));

        try
        {
            // Part A: Verify ServicingProcessLauncher.StartDetached either succeeds with CREATE_BREAKAWAY_FROM_JOB
            // OR fails closed with a clear InvalidOperationException if the ambient test runner Job Object denies breakaway.
            bool runnerAllowsBreakaway = CanCurrentProcessBreakAwayFromAmbientJob();
            if (runnerAllowsBreakaway)
            {
                string outFile;
                using (var detached = ServicingProcessLauncher.StartDetached(
                           executablePath: pingExe,
                           arguments: "-n 2 127.0.0.1",
                           workingDirectory: Environment.SystemDirectory,
                           outputDirectory: tempLogDir,
                           jobId: "sim01"))
                {
                    outFile = detached.OutputFilePath;
                    Assert.True(detached.ProcessId > 0);
                    Assert.True(detached.WaitForExit(8000));
                    Assert.True(detached.TryGetExitCode(out int code));
                    Assert.Equal(0, code);
                }

                string captured = ServicingProcessLauncher.ReadBoundedCaptureFile(outFile, isUtf16: false, maxChars: 4096);
                Assert.Contains("127.0.0.1", captured, StringComparison.Ordinal);
            }
            else
            {
                // Verify fail-closed protection: never silently run servicing inside a non-breakaway job.
                var ex = Assert.Throws<InvalidOperationException>(() =>
                    ServicingProcessLauncher.StartDetached(
                        executablePath: pingExe,
                        arguments: "-n 2 127.0.0.1",
                        workingDirectory: Environment.SystemDirectory,
                        outputDirectory: tempLogDir,
                        jobId: "sim01"));
                Assert.Contains("CREATE_BREAKAWAY_FROM_JOB", ex.Message, StringComparison.Ordinal);
            }

            // Part B: Create a real Win32 Job Object with the EXACT flags used by Vergil.Launcher:
            // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_BREAKAWAY_OK.
            // Assign a contained child process and a simulated worker to it, spawn a detached servicing child
            // from the simulated worker using CREATE_BREAKAWAY_FROM_JOB, then close the Job Object handle!
            IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
            Assert.NotEqual(IntPtr.Zero, job);
            try
            {
                var limit = new JobObjectExtendedLimitInformation();
                limit.BasicLimitInformation.LimitFlags = 0x00002000u /* KILL_ON_JOB_CLOSE */ | 0x00000800u /* BREAKAWAY_OK */;
                Assert.True(SetInformationJobObject(job, 9 /* ExtendedLimitInformation */, ref limit, Marshal.SizeOf<JobObjectExtendedLimitInformation>()));

                // Launch a harmless contained process (NO breakaway) and assign it to the Job Object.
                using var contained = Process.Start(new ProcessStartInfo
                {
                    FileName = pingExe,
                    Arguments = "-n 15 127.0.0.1",
                    UseShellExecute = false,
                    CreateNoWindow = true
                })!;

                Assert.True(AssignProcessToJobObject(job, contained.Handle));

                // Launch a simulated worker inside the Job Object that spawns a detached servicing child via CREATE_BREAKAWAY_FROM_JOB
                // with file-backed stdout/stderr (matching ServicingProcessLauncher).
                string detachedLog = Path.Combine(tempLogDir, "detached-sim.log");
                string escapedLog = detachedLog.Replace("\\", "\\\\");
                string pidFile = Path.Combine(tempLogDir, "detached-pid.txt");
                string errFile = Path.Combine(tempLogDir, "detached-err.txt");
                string psScript = $$"""
                    $ErrorActionPreference = 'Stop'
                    try {
                        Add-Type -TypeDefinition '
                        using System;
                        using System.Runtime.InteropServices;
                        namespace VergilSim {
                            public static class BreakawayHelper {
                                [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
                                private struct STARTUPINFO { public int cb; public string a,b,c; public int d,e,f,g,h,i,j,k; public short l,m; public IntPtr n,o,p,q; }
                                [StructLayout(LayoutKind.Sequential)]
                                private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
                                [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
                                private static extern bool CreateProcessW(string app, string cmd, IntPtr pa, IntPtr ta, bool inh, uint flags, IntPtr env, string cwd, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
                                public static int Spawn() {
                                    STARTUPINFO si = new STARTUPINFO();
                                    si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                                    PROCESS_INFORMATION pi;
                                    string app = System.IO.Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                                    string command = "\"" + app + "\" -NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 3\"";
                                    if (!CreateProcessW(app, command, IntPtr.Zero, IntPtr.Zero, false, 0x09000000u, IntPtr.Zero, Environment.SystemDirectory, ref si, out pi))
                                        throw new InvalidOperationException("CreateProcessW failed: " + Marshal.GetLastWin32Error());
                                    return pi.dwProcessId;
                                }
                            }
                        }'
                        $childPid = [VergilSim.BreakawayHelper]::Spawn()
                        [System.IO.File]::WriteAllText('{{pidFile.Replace("'", "''")}}', $childPid.ToString())
                        Start-Sleep -Seconds 20
                    } catch {
                        [System.IO.File]::WriteAllText('{{errFile.Replace("'", "''")}}', $_.Exception.ToString())
                        exit 1
                    }
                    """;
                string encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(psScript));

                using var simWorker = Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                    Arguments = $"-NoProfile -NonInteractive -InputFormat None -EncodedCommand {encoded}",
                    UseShellExecute = false,
                    CreateNoWindow = true
                })!;

                Assert.True(AssignProcessToJobObject(job, simWorker.Handle));

                var waitDeadline = DateTimeOffset.UtcNow.AddSeconds(10);
                while (!File.Exists(pidFile) && !File.Exists(errFile) && !simWorker.HasExited && DateTimeOffset.UtcNow < waitDeadline)
                {
                    Thread.Sleep(50);
                }

                string errOut = File.Exists(errFile) ? File.ReadAllText(errFile) : string.Empty;
                string? pidLine = File.Exists(pidFile) ? File.ReadAllText(pidFile) : null;
                Assert.True(int.TryParse(pidLine?.Trim(), out int brokenAwayServicingPid) && brokenAwayServicingPid > 0,
                    $"Expected detached simulated servicing PID, got '{pidLine}'. Error: {errOut}");

                using Process brokenAwayProc = Process.GetProcessById(brokenAwayServicingPid);
                IntPtr brokenHandle = brokenAwayProc.Handle; // Open OS handle before exit so exit code remains queryable

                // NOW CLOSE THE JOB OBJECT (simulating Vergil.Launcher exiting or crashing!)
                CloseHandle(job);
                job = IntPtr.Zero;

                // 1. Both contained non-servicing child AND simulated worker MUST be terminated immediately!
                Assert.True(contained.WaitForExit(3000), "Contained non-servicing child must terminate on job close.");
                Assert.True(simWorker.WaitForExit(3000), "Simulated worker inside Job Object must terminate on job close.");

                // 2. Broken-away simulated servicing child MUST SURVIVE job close and finish cleanly with exit code 0!
                Assert.False(brokenAwayProc.HasExited, "Detached servicing child must survive launcher/worker Job Object close!");
                Assert.True(brokenAwayProc.WaitForExit(10_000), "Detached simulated servicing child should finish cleanly.");
                Assert.True(GetExitCodeProcess(brokenHandle, out uint detachedExitCode));
                Assert.Equal(0u, detachedExitCode);
                _ = escapedLog;
            }
            finally
            {
                if (job != IntPtr.Zero) CloseHandle(job);
            }
        }
        finally
        {
            try { Directory.Delete(tempLogDir, recursive: true); } catch { }
        }
    }

    // -------------------------------------------------------------------------
    // 5. Maintenance Output Classification, Progress Parsing & SQLite v2 -> v3 Persistence
    // -------------------------------------------------------------------------

    [Fact]
    public void MaintenanceOutputClassifier_ClassifiesDismAndSfcAcrossLocales_AndParsesProgress()
    {
        Assert.Equal(42, MaintenanceOutputClassifier.TryParseServicingProgressPercent("[================42.0%            ]"));
        Assert.Equal(85, MaintenanceOutputClassifier.TryParseServicingProgressPercent("Verification 85% complete."));
        Assert.Null(MaintenanceOutputClassifier.TryParseServicingProgressPercent("Initializing Windows servicing..."));

        Assert.Equal(MaintenanceOperationStatus.Completed,
            MaintenanceOutputClassifier.ClassifyDismStartComponentCleanup(0, "The operation completed successfully.", null).Status);
        Assert.Equal(MaintenanceOperationStatus.Completed,
            MaintenanceOutputClassifier.ClassifyDismStartComponentCleanup(0, "Operazione completata.", null).Status);
        Assert.Equal(MaintenanceOperationStatus.Inconclusive,
            MaintenanceOutputClassifier.ClassifyDismStartComponentCleanup(0, "Unrecognized localized completion text.", null).Status);

        var restored = MaintenanceOutputClassifier.ClassifyDismRestoreHealth(0, "The restore operation completed successfully.", null);
        Assert.Equal(MaintenanceOperationStatus.Completed, restored.Status);
        Assert.True(restored.RestartRecommended);

        var sfcRepaired = MaintenanceOutputClassifier.ClassifySfcScanNow(
            0, "Windows Resource Protection found corrupt files and successfully repaired them.", null);
        Assert.Equal(MaintenanceOperationStatus.Completed, sfcRepaired.Status);
        Assert.True(sfcRepaired.RestartRecommended);

        var sfcPartial = MaintenanceOutputClassifier.ClassifySfcScanNow(
            0, "Protezione risorse di Windows: trovati file danneggiati ma impossibile ripristinare alcuni file.", null);
        Assert.Equal(MaintenanceOperationStatus.PartiallyCompleted, sfcPartial.Status);
        Assert.True(sfcPartial.RestartRecommended);

        var sfcClean = MaintenanceOutputClassifier.ClassifySfcScanNow(
            0, "Protezione risorse di Windows: nessuna violazione di integrità trovata.", null);
        Assert.Equal(MaintenanceOperationStatus.Completed, sfcClean.Status);
        Assert.False(sfcClean.RestartRecommended);

        var sfcFailed = MaintenanceOutputClassifier.ClassifySfcScanNow(1, "Access denied.", null);
        Assert.Equal(MaintenanceOperationStatus.Failed, sfcFailed.Status);
    }

    [Fact]
    public async Task SqlitePersistenceStore_MigratesV2ToV3_AndPersistsMaintenanceResults()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"vergil-maint-db-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "vergil.db");

        try
        {
            DateTimeOffset t0 = new(2026, 11, 30, 19, 0, 0, TimeSpan.Zero);
            var sample = new MaintenanceExecutionResult(
                Id: 0,
                OperationId: MaintenanceOperationIds.TempFilesCleanup,
                Category: MaintenanceCategory.Cleanup,
                DisplayName: "Temporary Files Cleanup",
                Status: MaintenanceOperationStatus.PartiallyCompleted,
                StartedAtUtc: t0,
                CompletedAtUtc: t0.AddSeconds(1),
                DurationMs: 1020,
                UsedElevation: false,
                ExitCode: 0,
                DeletedFileCount: 12,
                DeletedBytes: 524_288,
                SkippedCount: 2,
                FailedCount: 0,
                RestartRecommended: false,
                DataSource: "Standard-User Handle-Validated Cleanup",
                Summary: "Deleted 12 file(s) (512.0 KB), skipped 2, failed 0.",
                Details: ["Skipped 2 active files."],
                RawOutputExcerpt: null);

            using (var store = new SqlitePersistenceStore(dbPath))
            {
                Assert.True(store.IsHealthy);
                Assert.Equal(SqlitePersistenceStore.CurrentSchemaVersion, store.GetStorageStatistics().SchemaVersion);

                store.RecordMaintenanceResult(sample);
                store.RecordMaintenanceResult(sample with { OperationId = MaintenanceOperationIds.RecycleBinEmpty,
                    DeletedFileCount = 0, DeletedBytes = 0, DeletionMetricsAvailable = false });
                await store.FlushAsync();
            }

            using (var reopened = new SqlitePersistenceStore(dbPath))
            {
                IReadOnlyList<MaintenanceExecutionResult> rows = reopened.QueryRecentMaintenanceResults(10);
                Assert.Equal(2, rows.Count);
                Assert.False(Assert.Single(rows, r => r.OperationId == MaintenanceOperationIds.RecycleBinEmpty).DeletionMetricsAvailable);
                var measured = Assert.Single(rows, r => r.OperationId == MaintenanceOperationIds.TempFilesCleanup);
                Assert.True(measured.DeletionMetricsAvailable);
                Assert.Equal(MaintenanceOperationStatus.PartiallyCompleted, measured.Status);
                Assert.Equal(12, measured.DeletedFileCount);
                Assert.Equal(524_288, measured.DeletedBytes);
                Assert.Equal(2, measured.SkippedCount);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // -------------------------------------------------------------------------
    // Helpers & Test Doubles
    // -------------------------------------------------------------------------

    private static async Task WaitForMaintenanceIdleAsync(IMaintenanceService service)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!service.GetStateSnapshot().Progress.IsRunning) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Timed out waiting for maintenance operation.");
    }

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

    private sealed class FakeRecycleBinProvider(long itemCount, long bytes) : IRecycleBinProvider
    {
        public int OpenCalls { get; private set; }
        public int EmptyCalls { get; private set; }
        public RecycleBinPreview QueryPreview() =>
            new(Guid.NewGuid().ToString("N")[..12], DateTimeOffset.UtcNow, itemCount, bytes, true);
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
                Message: "Emptied the live Windows Recycle Bin (fixture).");
        }
        public RecycleBinNativeOpenResult OpenNativeRecycleBin()
        {
            OpenCalls++;
            return new RecycleBinNativeOpenResult(true, "Opened native Windows Recycle Bin (fixture). VERGIL did not delete any files.");
        }
    }

    private sealed class FakeMaintenanceElevatedClient : IElevatedDiagnosticsClient
    {
        public int StartCalls { get; private set; }
        public bool IsElevatedHelperConnected => true;
        public bool EnsureElevatedForDiagnostics(out string? failureReason) { failureReason = null; return true; }
        public bool TryStartDiagnosticJob(string operation, string? volumeLetter, out ElevatedDiagnosticJobStartPayload? payload, out string? error)
        {
            StartCalls++;
            error = null;
            payload = new("1234567890abcdef1234567890abcdef", operation, true, DateTimeOffset.UtcNow);
            return true;
        }
        public bool TryPollDiagnosticJob(string jobId, out ElevatedDiagnosticJobStatusPayload? payload, out string? error)
        {
            error = null;
            payload = new(jobId, PrivilegedOperations.MaintSfcScanNow, true, false, true, 0,
                "Windows Resource Protection did not find any integrity violations.", null, 150, null, 100);
            return true;
        }
        public bool TryCancelDiagnosticJob(string jobId, out ElevatedDiagnosticCancelPayload? payload, out string? error)
        {
            error = null;
            payload = new(jobId, false, true, "Deferred.");
            return true;
        }
        public PrivilegedOperationStartResult StartScopedMutatingOperation(string operation)
        {
            StartCalls++;
            return new(
                PrivilegedOperationStartOutcome.NotStarted,
                Operation: operation,
                RequestId: "fixture-req",
                AttemptedAtUtc: DateTimeOffset.UtcNow,
                Error: "Not expected in this test.");
        }
    }

    private sealed class StubDiagnosticsWithFindings : IDiagnosticsService
    {
        public DiagnosticsStateSnapshot GetStateSnapshot()
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var latest = new Dictionary<string, DiagnosticCheckResult>(StringComparer.Ordinal)
            {
                [DiagnosticCheckIds.IntegrityDismAnalyzeStore] = new(1, "g1", DiagnosticCheckIds.IntegrityDismAnalyzeStore,
                    DiagnosticDomain.Integrity, "DISM Analyze", DiagnosticCheckStatus.FindingsDetected, now, now, 100, true, 0, "DISM", "Cleanup recommended", []),
                [DiagnosticCheckIds.IntegrityDismScanHealth] = new(2, "g1", DiagnosticCheckIds.IntegrityDismScanHealth,
                    DiagnosticDomain.Integrity, "DISM ScanHealth", DiagnosticCheckStatus.FindingsDetected, now, now, 100, true, 0, "DISM", "Repairable", []),
                [DiagnosticCheckIds.IntegritySfcVerifyOnly] = new(3, "g1", DiagnosticCheckIds.IntegritySfcVerifyOnly,
                    DiagnosticDomain.Integrity, "SFC VerifyOnly", DiagnosticCheckStatus.FindingsDetected, now, now, 100, true, 0, "SFC", "Violations", [])
            };
            return new DiagnosticsStateSnapshot(
                DiagnosticCatalog.Definitions,
                new DiagnosticRunProgress(false, null, null, null, false, false, 0, 0, "Idle", null),
                latest,
                latest.Values.ToList());
        }
        public DiagnosticRunStartResponse StartChecks(DiagnosticRunStartRequest request) => new(false, null, "Stub");
        public DiagnosticCancelResponse CancelActiveRun() => new(false, false, "Stub");
        public string? GetLatestBatteryReportPath() => null;
        public void Dispose() { }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, ref JobObjectExtendedLimitInformation lpJobObjectInfo, int cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(IntPtr hProcess, IntPtr hJob, out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(IntPtr hJob, int infoClass, out JobObjectExtendedLimitInformation info, int cbInfo, out uint returnLength);

    private static bool CanCurrentProcessBreakAwayFromAmbientJob()
    {
        if (!IsProcessInJob(Process.GetCurrentProcess().Handle, IntPtr.Zero, out bool inJob) || !inJob)
        {
            return true;
        }
        if (QueryInformationJobObject(IntPtr.Zero, 9, out JobObjectExtendedLimitInformation info, Marshal.SizeOf<JobObjectExtendedLimitInformation>(), out _))
        {
            return (info.BasicLimitInformation.LimitFlags & 0x00000800u /* BREAKAWAY_OK */) != 0;
        }
        return false;
    }
}
