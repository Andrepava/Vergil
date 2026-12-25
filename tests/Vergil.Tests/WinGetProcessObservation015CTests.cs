using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Vergil.Infrastructure.Security;
using Xunit;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;
using Inspector = Vergil.Infrastructure.Security.WindowsUpdateProcessInspector;
using Status = Vergil.Infrastructure.Security.UpdateProcessInspectionStatus;

namespace Vergil.Tests;

public sealed class WinGetProcessObservation015CTests
{
    private const uint Signaled = 0, NotSignaled = 258;
    private readonly record struct Sample(uint Signal, uint Code, int Created, int Exit, string? Failure = null);

    // Advance only on a wait. Every status and time query must use that exact handle.
    private sealed class Script(params Sample[] samples)
    {
        private int _index = -1;
        private IntPtr _current;
        public List<uint> Waits { get; } = [];
        public List<SafeProcessHandle> Handles { get; } = [];

        public Inspector Inspector(
            Func<Inspector.ProcessSnapshotReadResult>? snapshot = null,
            Func<int, Inspector.ChildProcessProbeResult>? child = null) =>
            new(snapshot ?? (() => new(true, [])), child, readExitCode: Code, readProcessTimes: Times,
                wait: Wait, openProcess: Open);

        private SafeProcessHandle Open(uint rights, bool inherit, uint pid)
        {
            Assert.Equal(0x00101000u, rights);
            Assert.False(inherit);
            // These scripted handles are never passed to Windows.
            var handle = new SafeProcessHandle((IntPtr)(1000 + Handles.Count), ownsHandle: false);
            Handles.Add(handle);
            return handle;
        }

        private uint Wait(IntPtr handle, uint timeout)
        {
            Assert.False(Handles[^1].IsClosed);
            Assert.Equal(Handles[^1].DangerousGetHandle(), handle);
            if (timeout != 0)
                Assert.Equal(_current, handle);
            _current = handle;
            Waits.Add(timeout);
            return samples[++_index].Signal;
        }

        private bool Code(IntPtr handle, out uint code)
        {
            Assert.Equal(_current, handle);
            code = samples[_index].Code;
            return samples[_index].Failure != "GetExitCodeProcess";
        }

        private bool Times(IntPtr handle, out FILETIME creation, out FILETIME exit, out FILETIME kernel, out FILETIME user)
        {
            Assert.Equal(_current, handle);
            creation = new() { dwLowDateTime = samples[_index].Created };
            exit = new() { dwLowDateTime = samples[_index].Exit };
            kernel = user = default;
            return samples[_index].Failure != "GetProcessTimes";
        }
    }

    [Theory]
    [InlineData(0u, 0)]
    [InlineData(23u, 110)]
    public void TerminalCodeBeforeSignal_UsesOnlyFreshSignaledTimes(uint code, int earlyExit)
    {
        var script = new Script(new(NotSignaled, code, 100, earlyExit), new(Signaled, code, 100, 140));
        var tree = script.Inspector(
            () => new(true, [new(20, 10, "worker", 120), new(30, 10, "later", 150)]),
            pid => new(true, true, true, pid == 20 ? 120 : 150, null)).InspectProcessTree(10, 100, null);

        Assert.Equal(Status.ConfirmedProcessExited, tree.RootStatus);
        Assert.Equal(20, Assert.Single(tree.ActiveDescendants!).ProcessId);
        Assert.False(tree.ProcessTreeObservationIncomplete);
        Assert.Contains($"NotSignaled code={code} creation=100 exit=0x{earlyExit:X16}", tree.Detail);
        Assert.Contains($"Signaled code={code} creation=100 exit=0x000000000000008C", tree.Detail);
        Assert.Equal(new uint[] { 0, 50 }, script.Waits);
        Assert.True(Assert.Single(script.Handles).IsClosed);
    }

    [Theory]
    [InlineData(Signaled, Signaled, 100, 0, 0u)]
    [InlineData(Signaled, Signaled, 100, 99, 0u)]
    [InlineData(NotSignaled, NotSignaled, 100, 140, 0u)]
    [InlineData(NotSignaled, Signaled, 101, 140, 0u)]
    [InlineData(NotSignaled, Signaled, 100, 140, 2u)]
    [InlineData(NotSignaled, uint.MaxValue, 100, 140, 0u)]
    public void ContradictionAfterOneRecheck_RemainsUnverifiable(
        uint initial, uint next, int created, int exit, uint code)
    {
        var script = new Script(new(initial, 0, 100, 0), new(next, code, created, exit));
        var tree = script.Inspector().InspectProcessTree(10, 100, null);

        Assert.Equal(Status.AccessDeniedOrUnverifiable, tree.RootStatus);
        Assert.True(tree.HasAnyActiveOrUnverifiableProcess);
        Assert.Contains("exit=0x0000000000000000 ->", tree.Detail);
        Assert.Equal(new uint[] { 0, initial == Signaled ? 0u : 50u }, script.Waits);
        Assert.True(Assert.Single(script.Handles).IsClosed);
    }

    [Fact]
    public void SignaledWithInvalidTimes_CanRecoverOnNonblockingResample()
    {
        var script = new Script(new(Signaled, 259, 100, 0), new(Signaled, 259, 100, 130));
        var tree = script.Inspector().InspectProcessTree(10, 100, null);
        Assert.Equal(Status.ConfirmedProcessExited, tree.RootStatus);
        Assert.Contains("exit code 259", tree.Detail);
        Assert.Equal(new uint[] { 0, 0 }, script.Waits);
    }

    [Fact]
    public void LiveProcess_OnlyPolledOnceWithoutBlocking()
    {
        int waits = 0;
        var inspector = new Inspector(() => new(true, []), wait: (_, timeout) =>
        {
            Assert.Equal(0u, timeout);
            waits++;
            return NotSignaled;
        });
        Assert.True(Inspector.TryReadProcessCreationTimeByPid(Environment.ProcessId, out long creation, out _));
        var tree = inspector.InspectProcessTree(Environment.ProcessId, creation, null);
        Assert.Equal(Status.RunningMatchingProcess, tree.RootStatus);
        Assert.Equal(1, waits);
    }

    [Fact]
    public void NativeSignaledProcess_WithExitCode259_IsTerminal()
    {
        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /c exit 259") { UseShellExecute = false, CreateNoWindow = true })!;
        Assert.True(Inspector.TryReadProcessCreationTime(child.Handle, out long creation, out _));
        Assert.True(child.WaitForExit(10000));
        Assert.Equal(259, child.ExitCode);
        var tree = new Inspector(() => new(true, [])).InspectProcessTree(child.Id, creation, "cmd.exe");
        Assert.Equal(Status.ConfirmedProcessExited, tree.RootStatus);
        Assert.False(tree.HasAnyActiveOrUnverifiableProcess);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void OpenFailure_IsNotAbsence(int error)
    {
        var inspector = new Inspector(() => new(true, [new(20, 10, "worker", 200)]), openProcess: (rights, _, _) =>
        {
            Assert.Equal(0x00101000u, rights);
            var invalid = new SafeProcessHandle();
            Marshal.SetLastPInvokeError(error);
            return invalid;
        });
        var tree = inspector.InspectProcessTree(10, 100, null);
        Assert.Equal(Status.AccessDeniedOrUnverifiable, tree.RootStatus);
        Assert.True(tree.ProcessTreeObservationIncomplete);
        Assert.True(tree.HasUnverifiableDescendant);
    }

    [Theory]
    [InlineData(uint.MaxValue, "WaitForSingleObject")]
    [InlineData(128u, "WaitForSingleObject")]
    [InlineData(Signaled, "GetProcessTimes")]
    [InlineData(Signaled, "GetExitCodeProcess")]
    public void NativeFailure_BlocksBothPaths(uint signal, string failure)
    {
        var sample = new Sample(signal, 0, 100, 200, failure);
        var script = new Script(sample, sample);
        var tree = script.Inspector(() => new(true, [new(20, 10, "worker", 200)])).InspectProcessTree(10, 100, null);
        Assert.Equal(Status.AccessDeniedOrUnverifiable, tree.RootStatus);
        Assert.Contains(failure, tree.Detail);
        Assert.True(tree.HasUnverifiableDescendant);
        Assert.True(tree.ProcessTreeObservationIncomplete);
        Assert.All(script.Handles, h => Assert.True(h.IsClosed));
    }

    [Fact]
    public void ReusedParent_ExcludesChildrenOfReplacement()
    {
        var script = new Script(new Sample(NotSignaled, 259, 200, 0));
        var tree = script.Inspector(
            () => new(true, [new(20, 10, "worker", 150), new(30, 10, "worker", 200)]),
            pid => new(true, true, true, pid == 20 ? 150 : 200, null)).InspectProcessTree(10, 100, null);
        Assert.Equal(Status.PidReusedByDifferentProcess, tree.RootStatus);
        Assert.Equal(20, Assert.Single(tree.ActiveDescendants!).ProcessId);
    }

    [Fact]
    public void ExitingKnownDescendant_RetainsGrandchildrenAndCreationBounds()
    {
        var script = new Script(new(Signaled, 0, 100, 250),
            new(NotSignaled, 0, 200, 0), new(Signaled, 0, 200, 300));
        var tree = script.Inspector(() =>
        {
            Assert.False(script.Handles[1].IsClosed);
            return new(true, [new(20, 10, "bootstrap", 200), new(30, 20, "worker", 300), new(40, 20, "later", 400)]);
        }, ProbeNew).InspectProcessTree(10, 100, null, [new(20, 200, "bootstrap")]);

        Inspector.ChildProcessProbeResult ProbeNew(int pid)
        {
            Assert.NotEqual(20, pid); // Reopening after the snapshot could find the PID gone.
            return new(true, true, true, pid * 10, null);
        }

        Assert.False(tree.ProcessTreeObservationIncomplete);
        Assert.False(tree.HasUnverifiableDescendant);
        Assert.Contains("PID 20 verification", tree.Detail);
        Assert.Equal(30, Assert.Single(tree.ActiveDescendants!).ProcessId);
        Assert.All(script.Handles, h => Assert.True(h.IsClosed));
    }

    [Fact]
    public void PinnedDescendant_ConflictingSnapshotIdentityRemainsIncompleteWithoutReopening()
    {
        var script = new Script(new(Signaled, 0, 100, 250), new(Signaled, 0, 200, 240));
        var tree = script.Inspector(() =>
        {
            Assert.False(script.Handles[1].IsClosed);
            return new(true, [new(20, 10, "bootstrap", 201)]);
        }).InspectProcessTree(10, 100, null, [new(20, 200, "bootstrap")]);

        Assert.True(tree.ProcessTreeObservationIncomplete);
        Assert.Contains("Pinned descendant PID 20", tree.Detail);
        Assert.Equal(2, script.Handles.Count);
        Assert.All(script.Handles, h => Assert.True(h.IsClosed));
    }

    [Fact]
    public void ExitedCandidate_TraversesGrandchildBornOnSameClockTickButNotLaterPidReuse()
    {
        var discovery = new Inspector(
            () => new(true, [new(20, 10, "bootstrap", 200), new(30, 20, "worker", 300), new(40, 20, "later", 301)]),
            pid => pid == 20
                ? new(true, true, false, 200, null, ExitTime100ns: 300)
                : new(true, true, true, pid == 30 ? 300 : 301, null))
            .DiscoverActiveDescendants(10, 100);
        Assert.False(discovery.ObservationIncomplete);
        Assert.Equal(30, Assert.Single(discovery.ActiveDescendants).ProcessId);
    }

    [Fact]
    public void InconsistentExit_WithStableIdentity_StillFindsWorkersAndBlocksRecovery()
    {
        var discovery = new Inspector(
            () => new(true, [new(20, 10, "bootstrap", 200), new(30, 20, "worker", 300)]),
            pid => pid == 20
                ? new(true, false, false, 200, null, "Invalid exit time")
                : new(true, true, true, 300, null))
            .DiscoverActiveDescendants(10, 100);
        Assert.True(discovery.ObservationIncomplete);
        Assert.True(discovery.HasUnverifiableDescendant);
        Assert.Equal(30, Assert.Single(discovery.ActiveDescendants).ProcessId);
    }

    [Fact]
    public void NewlyDiscoveredChild_RequiresSignalEvenForZeroExitCode()
    {
        var script = new Script(new(NotSignaled, 0, 200, 0), new(Signaled, 0, 200, 350));
        var discovery = script.Inspector(() => new(true, [new(20, 10, "bootstrap", 200)]))
            .DiscoverActiveDescendants(10, 100);
        Assert.False(discovery.ObservationIncomplete);
        Assert.False(discovery.HasUnverifiableDescendant);
        Assert.Empty(discovery.ActiveDescendants);
        Assert.Contains("PID 20 verification", discovery.Detail);
        Assert.Equal(new uint[] { 0, 50 }, script.Waits);
        Assert.True(Assert.Single(script.Handles).IsClosed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisappearedCandidate_WithoutPinnedIdentity_RemainsIncomplete(bool historicalPid)
    {
        var inspector = new Inspector(
            () => new(true, [new(20, 10, "worker", 200), new(30, 20, "grandchild", 300)]),
            pid => pid == 20 ? new(false, true, false, null, null) : new(true, true, true, 300, null),
            (_, _, _) => new(Status.ProcessNotFound, null, null, "gone"));
        var tree = inspector.InspectProcessTree(10, 100, null, historicalPid ? [new(20, 200, "worker")] : null);

        Assert.True(tree.ProcessTreeObservationIncomplete);
        Assert.Contains("disappeared", tree.Detail);
        if (historicalPid)
            Assert.Equal(30, Assert.Single(tree.ActiveDescendants!).ProcessId);
    }

    [Fact]
    public void ContradictoryChildren_ShareOneTreeWaitBudget()
    {
        var sample = new Sample(NotSignaled, 0, 200, 0);
        var script = new Script(sample, sample, sample, sample, sample);
        var discovery = script.Inspector(() => new(true,
            [new(20, 10, "a", 200), new(30, 10, "b", 200), new(40, 10, "c", 200)])).DiscoverActiveDescendants(10, 100);

        Assert.Equal(new uint[] { 0, 50, 0, 50, 0 }, script.Waits);
        Assert.True(discovery.ObservationIncomplete);
        Assert.True(discovery.HasUnverifiableDescendant);
        Assert.Contains("budget exhausted", discovery.Detail);
    }
}
