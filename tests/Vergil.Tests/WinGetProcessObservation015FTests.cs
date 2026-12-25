using System.Diagnostics;
using System.Runtime.InteropServices;
using Xunit;
using Inspector = Vergil.Infrastructure.Security.WindowsUpdateProcessInspector;
using Status = Vergil.Infrastructure.Security.UpdateProcessInspectionStatus;

namespace Vergil.Tests;

public sealed class WinGetProcessObservation015FTests
{
    [Fact]
    public void ChildStartedInsideSnapshotReader_MatchesNativeSnapshotAndHandle()
    {
        Assert.True(Inspector.TryReadProcessCreationTimeByPid(Environment.ProcessId, out long root, out _));
        using var child = new Process
        {
            StartInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /q /k")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true
            }
        };
        var inspector = new Inspector(snapshotReaderOverride: () =>
        {
            // Force the ordering without sleeps. Keep the child alive until after the probe.
            Assert.True(child.Start());
            var snapshot = Inspector.ReadProcessSnapshotFromWindows();
            Assert.True(snapshot.Succeeded, snapshot.Error);
            // Ignore unrelated children of the parallel test host.
            var entry = Assert.Single(snapshot.Entries, e => e.Pid == child.Id);
            Assert.Equal(Environment.ProcessId, entry.ParentPid);
            Assert.Equal("cmd.exe", entry.ExeName, ignoreCase: true);
            return new(true, [entry]);
        });

        try
        {
            var result = inspector.DiscoverActiveDescendants(Environment.ProcessId, root);
            Assert.False(result.ObservationIncomplete, result.Detail);
            Assert.True(Inspector.TryReadProcessCreationTime(child.Handle, out long creation, out _));
            var active = Assert.Single(result.ActiveDescendants);
            Assert.Equal(child.Id, active.ProcessId);
            Assert.Equal(creation, active.CreationTime100ns);
        }
        finally
        {
            child.StandardInput.Close();
            Assert.True(child.WaitForExit(10000));
        }
    }

    [Theory]
    [InlineData(99, "denied", false)]
    [InlineData(99, "gone", false)]
    [InlineData(99, "replaced", false)]
    [InlineData(100, "denied", true)]
    [InlineData(100, "gone", true)]
    [InlineData(100, "replaced", true)]
    [InlineData(200, "denied", true)]
    [InlineData(200, "gone", true)]
    [InlineData(200, "replaced", true)]
    [InlineData(300, "denied", true)]
    [InlineData(300, "gone", true)]
    [InlineData(300, "replaced", true)]
    [InlineData(301, "denied", false)]
    [InlineData(301, "gone", false)]
    [InlineData(301, "replaced", false)]
    public void CandidateProbeFailure_OnlyAffectsObservationWithinVerifiedParentLifetime(
        long creation, string scenario, bool relevant)
    {
        bool probed = false;
        var tree = new Inspector(
            () => new(true, [new(20, 10, "setup.exe", creation)]),
            _ =>
            {
                probed = true;
                return scenario switch
                {
                    "denied" => new(true, false, false, null, null, "Access denied"),
                    "gone" => new(false, false, false, null, null),
                    "replaced" => new(true, true, true, 400, "setup.exe"),
                    _ => throw new ArgumentOutOfRangeException(nameof(scenario))
                };
            },
            (_, _, _) => new(Status.ConfirmedProcessExited, 100, null, "Root exited", ExitTime100ns: 300))
            .InspectProcessTree(10, 100, null);

        Assert.Equal(relevant, tree.ProcessTreeObservationIncomplete);
        Assert.Equal(relevant && scenario == "denied", tree.HasUnverifiableDescendant);
        Assert.Empty(tree.ActiveDescendants!);
        Assert.Equal(relevant, probed);
    }

    [Theory]
    [InlineData("replaced")]
    [InlineData("gone")]
    [InlineData("denied")]
    public void UnverifiedBootstrapper_PreservesUncertaintyAndOriginalWorkers(string scenario)
    {
        var result = new Inspector(
            () => new(true, [new(20, 10, "setup.exe", 200), new(30, 20, "worker.exe", 210)]),
            pid => pid == 30 ? new(true, true, true, 210, "worker.exe") : scenario switch
            {
                // Same PID and image. Even a coherent exit of the replacement proves nothing about PID 20 at 200.
                "replaced" => new(true, true, false, 220, "setup.exe", ExitTime100ns: 230),
                "gone" => new(false, false, false, null, null),
                _ => new(true, false, false, null, null, "Access denied")
            }).DiscoverActiveDescendants(10, 100);

        Assert.True(result.ObservationIncomplete);
        Assert.Equal(scenario == "denied", result.HasUnverifiableDescendant);
        Assert.Equal(30, Assert.Single(result.ActiveDescendants).ProcessId);
        if (scenario == "replaced")
            Assert.Contains("Snapshot creation=200, handle creation=220", result.Detail);
    }

    [Fact]
    public void ActiveReplacementAndItsChildren_AreNotAttributedToOriginalInstaller()
    {
        var result = new Inspector(
            () => new(true, [new(20, 10, "setup.exe", 200), new(30, 20, "worker.exe", 220)]),
            pid => new(true, true, true, 220, pid == 20 ? "setup.exe" : "worker.exe"))
            .DiscoverActiveDescendants(10, 100);
        Assert.True(result.ObservationIncomplete);
        Assert.Empty(result.ActiveDescendants);
        Assert.Contains("changed during enumeration", result.Detail);
    }

    [Fact]
    public void MissingSnapshotIdentity_CannotBeReconstructedFromLaterHandle()
    {
        var result = new Inspector(
            () => new(true, [new(20, 10, "worker.exe", 0)]),
            _ => new(true, true, false, 200, null, ExitTime100ns: 230))
            .DiscoverActiveDescendants(10, 100);
        Assert.True(result.ObservationIncomplete);
        Assert.Contains("lacks a snapshot creation identity", result.Detail);
    }

    [Theory]
    [InlineData("growth", 3)]
    [InlineData("denied", 1)]
    [InlineData("truncated", 1)]
    [InlineData("badOffset", 1)]
    [InlineData("badName", 1)]
    [InlineData("badLayout", 1)]
    public void FailedNativeSnapshot_IsBoundedAndNeverBecomesEmptySuccess(string scenario, int expectedCalls)
    {
        int calls = 0;
        int Query(int infoClass, IntPtr buffer, int capacity, out int length)
        {
            Assert.Equal(5, infoClass);
            calls++;
            length = capacity + 1;
            if (scenario == "growth") return unchecked((int)0xC0000004);
            if (scenario == "denied") return unchecked((int)0xC0000022);
            length = scenario == "truncated" ? 1 : 128;
            Marshal.Copy(new byte[length], 0, buffer, length);
            if (scenario == "badOffset") Marshal.WriteInt32(buffer, length + 8);
            if (scenario == "badName")
            {
                Marshal.WriteInt16(buffer, 56, 2);
                Marshal.WriteInt16(buffer, 58, 2); // non-empty UNICODE_STRING, null buffer
            }
            return 0;
        }

        var result = new Inspector(() => Inspector.ReadProcessSnapshotFromWindows(Query))
            .DiscoverActiveDescendants(10, 100);
        Assert.Equal(expectedCalls, calls);
        Assert.True(result.ObservationIncomplete);
        Assert.Empty(result.ActiveDescendants);
        Assert.NotEmpty(result.Detail!);
    }
}
