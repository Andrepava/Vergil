using System.IO;
using System.Runtime.InteropServices;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;
using Microsoft.Win32.SafeHandles;
using Vergil.Core.Persistence;
using Vergil.Core.Security;

namespace Vergil.Infrastructure.Security;

public enum UpdateProcessInspectionStatus
{
    RunningMatchingProcess,
    ConfirmedProcessExited,
    PidReusedByDifferentProcess,
    ProcessNotFound,
    AccessDeniedOrUnverifiable
}

public sealed record DescendantDiscoveryResult(
    IReadOnlyList<TrackedUpdateProcessIdentity> ActiveDescendants,
    bool ObservationIncomplete = false,
    bool HasUnverifiableDescendant = false,
    string? Detail = null);

public sealed record UpdateProcessInspectionResult(
    UpdateProcessInspectionStatus RootStatus,
    int ProcessId,
    long? ObservedCreationTime100ns = null,
    string? ObservedImagePath = null,
    IReadOnlyList<TrackedUpdateProcessIdentity>? ActiveDescendants = null,
    bool HasUnverifiableDescendant = false,
    string? Detail = null,
    bool ProcessTreeObservationIncomplete = false)
{
    public bool HasAnyActiveOrUnverifiableProcess =>
        RootStatus is UpdateProcessInspectionStatus.RunningMatchingProcess or UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable
        || (ActiveDescendants is { Count: > 0 })
        || HasUnverifiableDescendant
        || ProcessTreeObservationIncomplete;
}

public interface IUpdateProcessInspector
{
    UpdateProcessInspectionResult InspectProcessTree(
        int processId,
        long expectedCreationTime100ns,
        string? expectedExecutableName,
        IReadOnlyList<TrackedUpdateProcessIdentity>? knownDescendants = null);

    DescendantDiscoveryResult DiscoverActiveDescendants(
        int rootProcessId,
        long rootCreationTime100ns);
}

/// <summary>
/// Read-only Windows process and installer-descendant identity verifier for WinGet operations (V-10 / R-011C-02).
/// - Uses OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE), WaitForSingleObject, GetProcessTimes,
///   QueryFullProcessImageNameW, GetExitCodeProcess, and NtQuerySystemInformation(SystemProcessInformation).
/// - Explicitly distinguishes confirmed absence, confirmed exit, active process, PID reuse,
///   unverifiable process, and incomplete process-tree observation.
/// - Propagates process snapshot failures and inaccessible descendants as uncertainty (never omitted).
/// - Never relies on PID alone and NEVER terminates any process.
/// </summary>
public sealed class WindowsUpdateProcessInspector : IUpdateProcessInspector
{
    private const uint ProcessQueryLimitedInformation = 0x1000u;
    private const uint Synchronize = 0x00100000u;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 258;
    private const uint StillActive = 259u;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidParameter = 87;

    // Narrow seams for deterministic native observation and failure-injection tests.
    private readonly Func<ProcessSnapshotReadResult>? _snapshotReaderOverride;
    private readonly Func<int, ChildProcessProbeResult>? _childProbeOverride;
    private readonly Func<int, long, string?, SingleProcessInspectionOutcome>? _singleProcessOverride;
    internal delegate bool ExitCodeReader(IntPtr handle, out uint code);
    internal delegate bool ProcessTimesReader(IntPtr handle, out FILETIME creation, out FILETIME exit, out FILETIME kernel, out FILETIME user);
    private readonly ExitCodeReader _readExitCode;
    private readonly ProcessTimesReader _readProcessTimes;
    private readonly Func<IntPtr, uint, uint> _wait;
    private readonly Func<uint, bool, uint, SafeProcessHandle> _openProcess;

    internal sealed record SnapshotProcessEntry(int Pid, int ParentPid, string ExeName, long CreationTime100ns);
    internal sealed record ProcessSnapshotReadResult(bool Succeeded, IReadOnlyList<SnapshotProcessEntry> Entries, string? Error = null);
    internal sealed record ChildProcessProbeResult(
        bool Exists,
        bool Accessible,
        bool IsStillActive,
        long? CreationTime100ns,
        string? ImagePath,
        string? Error = null,
        long? ExitTime100ns = null);
    internal sealed record SingleProcessInspectionOutcome(
        UpdateProcessInspectionStatus Status,
        long? ObservedCreationTime100ns,
        string? ObservedImagePath,
        string Detail,
        long? ExitTime100ns = null);

    public WindowsUpdateProcessInspector()
        : this(null, null, null)
    {
    }

    internal WindowsUpdateProcessInspector(
        Func<ProcessSnapshotReadResult>? snapshotReaderOverride = null,
        Func<int, ChildProcessProbeResult>? childProbeOverride = null,
        Func<int, long, string?, SingleProcessInspectionOutcome>? singleProcessOverride = null,
        ExitCodeReader? readExitCode = null,
        ProcessTimesReader? readProcessTimes = null,
        Func<IntPtr, uint, uint>? wait = null,
        Func<uint, bool, uint, SafeProcessHandle>? openProcess = null)
    {
        _snapshotReaderOverride = snapshotReaderOverride;
        _childProbeOverride = childProbeOverride;
        _singleProcessOverride = singleProcessOverride;
        _readExitCode = readExitCode ?? GetExitCodeProcess;
        _readProcessTimes = readProcessTimes ?? GetProcessTimes;
        _wait = wait ?? WaitForSingleObject;
        _openProcess = openProcess ?? OpenProcess;
    }

    // Per tree, never shared between samples or concurrent inspections.
    private sealed class Observation : IDisposable
    {
        // Reserve at most two 50 ms waits across the entire tree. A signaled
        // object with inconsistent times needs only a fresh nonblocking sample.
        public int RemainingWaits = 2;
        public readonly List<string> Transitions = [];
        public readonly Dictionary<int, (long Creation, SafeProcessHandle Handle)> VerifiedDescendants = [];

        public void Dispose()
        {
            foreach (var pinned in VerifiedDescendants.Values)
                pinned.Handle.Dispose();
        }
    }

    public UpdateProcessInspectionResult InspectProcessTree(
        int processId,
        long expectedCreationTime100ns,
        string? expectedExecutableName,
        IReadOnlyList<TrackedUpdateProcessIdentity>? knownDescendants = null)
    {
        using var observation = new Observation();
        SingleProcessInspectionOutcome rootOutcome = InspectSingleProcess(
            processId,
            expectedCreationTime100ns,
            expectedExecutableName,
            observation);

        var activeDescendants = new Dictionary<(int Pid, long CreationTime100ns), TrackedUpdateProcessIdentity>();
        bool hasUnverifiableDescendant = false;
        bool observationIncomplete = false;
        var detailParts = new List<string> { rootOutcome.Detail };

        var rootsToWalk = new List<(int Pid, long MinCreationTime100ns, long? MaxCreationTime100ns)>();
        // 1. Re-verify all previously recorded installer descendants (even if the original WinGet PID exited!).
        if (knownDescendants is not null)
        {
            foreach (TrackedUpdateProcessIdentity desc in knownDescendants)
            {
                if (desc is null || desc.ProcessId <= 0 || desc.CreationTime100ns <= 0)
                {
                    hasUnverifiableDescendant = true;
                    observationIncomplete = true;
                    detailParts.Add("A previously recorded descendant entry has incomplete identity and cannot be verified.");
                    continue;
                }

                SingleProcessInspectionOutcome descOutcome = InspectSingleProcess(
                    desc.ProcessId,
                    desc.CreationTime100ns,
                    desc.ExecutableName,
                    observation,
                    retainDescendant: true);

                rootsToWalk.Add((desc.ProcessId, desc.CreationTime100ns,
                    descOutcome.Status == UpdateProcessInspectionStatus.PidReusedByDifferentProcess
                        ? descOutcome.ObservedCreationTime100ns : ExclusiveExitBound(descOutcome.ExitTime100ns)));

                if (descOutcome.Status == UpdateProcessInspectionStatus.RunningMatchingProcess)
                {
                    activeDescendants[(desc.ProcessId, desc.CreationTime100ns)] = desc with
                    {
                        ImagePath = descOutcome.ObservedImagePath ?? desc.ImagePath
                    };
                }
                else if (descOutcome.Status == UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable)
                {
                    hasUnverifiableDescendant = true;
                    detailParts.Add($"Previously tracked descendant PID {desc.ProcessId} ({desc.ExecutableName ?? "installer"}) could not be verified: {descOutcome.Detail}");
                }
            }
        }

        // 2. Discover newly spawned descendants from the root (even after root exit, because Windows retains
        //    exited parent PIDs in th32ParentProcessID while creation-time bounds guard PID reuse)
        //    and from any still-active descendants.
        //    When PID reuse is detected, any child created at or after ObservedCreationTime100ns belongs
        //    to the NEW unrelated process, not the original process.
        if (processId > 0 && expectedCreationTime100ns > 0)
        {
            long? upperBound = rootOutcome.Status == UpdateProcessInspectionStatus.PidReusedByDifferentProcess
                ? rootOutcome.ObservedCreationTime100ns
                : ExclusiveExitBound(rootOutcome.ExitTime100ns);
            rootsToWalk.Add((processId, expectedCreationTime100ns, upperBound));
        }
        else
        {
            observationIncomplete = true;
            detailParts.Add("Root process identity is missing or incomplete; descendant process-tree inspection cannot be completed.");
        }


        if (rootsToWalk.Count > 0)
        {
            DescendantDiscoveryResult discovered = DiscoverDescendantsFromRoots(rootsToWalk, observation);
            foreach (TrackedUpdateProcessIdentity child in discovered.ActiveDescendants)
            {
                activeDescendants.TryAdd((child.ProcessId, child.CreationTime100ns), child);
            }

            if (discovered.HasUnverifiableDescendant)
            {
                hasUnverifiableDescendant = true;
            }
            if (discovered.ObservationIncomplete)
            {
                observationIncomplete = true;
            }
            if (!string.IsNullOrWhiteSpace(discovered.Detail))
            {
                detailParts.Add(discovered.Detail);
            }
        }

        if (activeDescendants.Count > 0)
        {
            string names = string.Join(", ", activeDescendants.Values.Select(d => $"{d.ExecutableName ?? "installer"} (PID {d.ProcessId})"));
            detailParts.Add($"Active installer descendant(s) detected: {names}.");
        }

        return new UpdateProcessInspectionResult(
            RootStatus: rootOutcome.Status,
            ProcessId: processId,
            ObservedCreationTime100ns: rootOutcome.ObservedCreationTime100ns,
            ObservedImagePath: rootOutcome.ObservedImagePath,
            ActiveDescendants: activeDescendants.Values.ToList(),
            HasUnverifiableDescendant: hasUnverifiableDescendant,
            Detail: string.Join(" ", detailParts.Where(s => !string.IsNullOrWhiteSpace(s))),
            ProcessTreeObservationIncomplete: observationIncomplete);
    }

    public DescendantDiscoveryResult DiscoverActiveDescendants(
        int rootProcessId,
        long rootCreationTime100ns)
    {
        if (rootProcessId <= 0 || rootCreationTime100ns <= 0)
        {
            return new DescendantDiscoveryResult(
                Array.Empty<TrackedUpdateProcessIdentity>(),
                ObservationIncomplete: true,
                HasUnverifiableDescendant: false,
                Detail: "Cannot enumerate descendants without valid root PID and creation time.");
        }

        using var observation = new Observation();
        return DiscoverDescendantsFromRoots([(rootProcessId, rootCreationTime100ns, null)], observation);
    }

    internal static bool TryReadProcessCreationTime(IntPtr processHandle, out long creationTime100ns, out DateTimeOffset creationTimeUtc)
    {
        creationTime100ns = 0;
        creationTimeUtc = default;
        if (processHandle == IntPtr.Zero)
        {
            return false;
        }

        if (!GetProcessTimes(processHandle, out System.Runtime.InteropServices.ComTypes.FILETIME creation, out _, out _, out _))
        {
            return false;
        }

        creationTime100ns = (((long)creation.dwHighDateTime) << 32) | unchecked((uint)creation.dwLowDateTime);
        if (creationTime100ns <= 0)
        {
            return false;
        }

        creationTimeUtc = DateTimeOffset.FromFileTime(creationTime100ns).ToUniversalTime();
        return true;
    }

    internal static bool TryReadProcessCreationTimeByPid(int processId, out long creationTime100ns, out DateTimeOffset creationTimeUtc)
    {
        creationTime100ns = 0;
        creationTimeUtc = default;
        if (processId <= 0)
        {
            return false;
        }

        using var hProc = OpenProcess(ProcessQueryLimitedInformation, false, unchecked((uint)processId));
        if (hProc.IsInvalid)
        {
            return false;
        }

        return TryReadProcessCreationTime(hProc.DangerousGetHandle(), out creationTime100ns, out creationTimeUtc);
    }

    private SingleProcessInspectionOutcome InspectSingleProcess(
        int processId,
        long expectedCreationTime100ns,
        string? expectedExecutableName,
        Observation observation,
        bool retainDescendant = false)
    {
        if (_singleProcessOverride is not null)
        {
            return _singleProcessOverride(processId, expectedCreationTime100ns, expectedExecutableName);
        }

        if (processId <= 0 || expectedCreationTime100ns <= 0)
        {
            return new SingleProcessInspectionOutcome(
                UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable,
                null,
                null,
                "Persisted process identity is incomplete (missing PID or creation time).");
        }

        return InspectOnWindows(processId, expectedCreationTime100ns, expectedExecutableName, observation, retainDescendant);
    }

    private SingleProcessInspectionOutcome InspectOnWindows(
        int processId, long? expectedCreationTime100ns, string? expectedExecutableName,
        Observation observation, bool retainDescendant)
    {
        var handle = _openProcess(ProcessQueryLimitedInformation | Synchronize, false, unchecked((uint)processId));
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (err == ErrorInvalidParameter)
            {
                return new SingleProcessInspectionOutcome(
                    UpdateProcessInspectionStatus.ProcessNotFound,
                    null,
                    null,
                    $"Process PID {processId} does not currently exist (confirmed absent).");
            }

            if (err == ErrorAccessDenied)
            {
                return new SingleProcessInspectionOutcome(
                    UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable,
                    null,
                    null,
                    $"Access denied inspecting PID {processId}; active execution cannot be excluded.");
            }

            return new SingleProcessInspectionOutcome(
                UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable,
                null,
                null,
                $"OpenProcess failed for PID {processId} (Win32 error {err}).");
        }

        bool pinned = false;
        try
        {
            var result = InspectHandle(handle.DangerousGetHandle(), processId, expectedCreationTime100ns,
                expectedExecutableName, observation);
            if (retainDescendant && result.ObservedCreationTime100ns is long creation
                && result.Status is (UpdateProcessInspectionStatus.RunningMatchingProcess
                or UpdateProcessInspectionStatus.ConfirmedProcessExited))
            {
                pinned = observation.VerifiedDescendants.TryAdd(processId, (creation, handle));
            }
            return result;
        }
        finally
        {
            if (!pinned)
                handle.Dispose();
        }
    }

    private readonly record struct ProcessSample(bool Signaled, uint ExitCode, long Creation, long Exit)
    {
        public bool CoherentExit => Signaled && Exit >= Creation;
        public override string ToString() =>
            $"{(Signaled ? "Signaled" : "NotSignaled")} code={ExitCode} creation={Creation} exit=0x{Exit:X16}";
    }

    private ProcessSample? ReadSample(IntPtr handle, uint timeoutMs, out string? error)
    {
        // The signal must precede the timing query. An unsignaled object's exit
        // FILETIME is useful for diagnostics only, even when it looks plausible.
        uint wait = _wait(handle, timeoutMs);
        if (wait is not (WaitObject0 or WaitTimeout))
        {
            error = $"WaitForSingleObject returned 0x{wait:X8} (Win32 error {Marshal.GetLastWin32Error()}).";
            return null;
        }
        if (!_readExitCode(handle, out uint code))
        {
            error = $"GetExitCodeProcess failed (Win32 error {Marshal.GetLastWin32Error()}).";
            return null;
        }
        if (!_readProcessTimes(handle, out var creation, out var exit, out _, out _))
        {
            error = $"GetProcessTimes failed (Win32 error {Marshal.GetLastWin32Error()}).";
            return null;
        }

        static long FileTime(FILETIME time) => ((long)time.dwHighDateTime << 32) | (uint)time.dwLowDateTime;
        error = null;
        return new ProcessSample(wait == WaitObject0, code, FileTime(creation), FileTime(exit));
    }

    private SingleProcessInspectionOutcome InspectHandle(
        IntPtr hProc, int processId, long? expectedCreationTime100ns, string? expectedExecutableName,
        Observation observation)
    {
        SingleProcessInspectionOutcome Unverified(string reason, long? creation = null) =>
            new(UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable, creation, null, $"PID {processId}: {reason}");

        if (ReadSample(hProc, 0, out var error) is not { } sample)
            return Unverified(error!);

        long actualCreationTime100ns = sample.Creation;
        if (actualCreationTime100ns <= 0)
            return Unverified($"Invalid creation time ({sample}).");
        if (expectedCreationTime100ns.HasValue && actualCreationTime100ns != expectedCreationTime100ns)
        {
            return new SingleProcessInspectionOutcome(
                UpdateProcessInspectionStatus.PidReusedByDifferentProcess,
                actualCreationTime100ns,
                null,
                $"PID {processId} creation time mismatch (expected {expectedCreationTime100ns}, observed {actualCreationTime100ns}); PID was reused by a different process.");
        }

        if (sample.Signaled || sample.ExitCode != StillActive)
        {
            if (!sample.CoherentExit)
            {
                uint timeoutMs = 0;
                if (!sample.Signaled)
                {
                    if (observation.RemainingWaits == 0)
                        return Unverified($"Verification wait budget exhausted ({sample}).", actualCreationTime100ns);
                    observation.RemainingWaits--;
                    timeoutMs = 50;
                }

                var followUp = ReadSample(hProc, timeoutMs, out error);
                observation.Transitions.Add($"PID {processId} verification ({timeoutMs} ms): {sample} -> {followUp?.ToString() ?? error}.");
                if (followUp is not { } verified || !verified.CoherentExit
                    || verified.Creation != actualCreationTime100ns || verified.ExitCode != sample.ExitCode)
                {
                    return Unverified("Termination evidence remained inconsistent or unavailable.",
                        followUp?.Creation == actualCreationTime100ns ? actualCreationTime100ns : null);
                }
                sample = verified;
            }

            return new SingleProcessInspectionOutcome(
                UpdateProcessInspectionStatus.ConfirmedProcessExited,
                actualCreationTime100ns,
                null,
                $"Process PID {processId} confirmed exited (exit code {unchecked((int)sample.ExitCode)}).",
                sample.Exit);
        }

        string? observedImage = TryQueryFullProcessImageName(hProc);
        if (!string.IsNullOrWhiteSpace(expectedExecutableName))
        {
            if (string.IsNullOrWhiteSpace(observedImage))
            {
                return new SingleProcessInspectionOutcome(
                    UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable,
                    actualCreationTime100ns,
                    null,
                    $"Unable to verify executable image path for PID {processId}.");
            }

            string actualFileName = Path.GetFileName(observedImage);
            if (!actualFileName.Equals(expectedExecutableName, StringComparison.OrdinalIgnoreCase))
            {
                return new SingleProcessInspectionOutcome(
                    UpdateProcessInspectionStatus.PidReusedByDifferentProcess,
                    actualCreationTime100ns,
                    observedImage,
                    $"PID {processId} image mismatch (expected '{expectedExecutableName}', observed '{actualFileName}').");
            }
        }

        return new SingleProcessInspectionOutcome(
            UpdateProcessInspectionStatus.RunningMatchingProcess,
            actualCreationTime100ns,
            observedImage,
            $"Confirmed active matching process PID {processId} ({observedImage ?? expectedExecutableName ?? "verified"}).");
    }

    // Traversal uses exclusive upper bounds for PID reuse. A child created on the
    // same clock tick as its parent's exit, however, cannot safely be excluded.
    private static long? ExclusiveExitBound(long? exit) => exit is < long.MaxValue ? exit + 1 : null;

    private DescendantDiscoveryResult DiscoverDescendantsFromRoots(
        IReadOnlyList<(int Pid, long MinCreationTime100ns, long? MaxCreationTime100ns)> roots,
        Observation observation)
    {
        var results = new List<TrackedUpdateProcessIdentity>();
        var issues = new List<string>();
        bool observationIncomplete = false;
        bool hasUnverifiableDescendant = false;

        ProcessSnapshotReadResult snapshot = _snapshotReaderOverride is not null
            ? _snapshotReaderOverride()
            : ReadProcessSnapshotFromWindows();

        if (!snapshot.Succeeded)
        {
            observationIncomplete = true;
            issues.Add(snapshot.Error ?? "Process snapshot enumeration failed; installer descendants could not be fully observed.");
        }

        var childrenByParent = new Dictionary<int, List<SnapshotProcessEntry>>();
        foreach (SnapshotProcessEntry entry in snapshot.Entries)
        {
            if (entry.Pid > 0 && entry.ParentPid > 0 && entry.Pid != entry.ParentPid)
            {
                if (!childrenByParent.TryGetValue(entry.ParentPid, out var list))
                {
                    list = [];
                    childrenByParent[entry.ParentPid] = list;
                }
                list.Add(entry);
            }
        }

        var queue = new Queue<(int Pid, long MinCreationTime100ns, long? MaxCreationTime100ns)>();
        var visited = new HashSet<(int, long)>();
        foreach (var r in roots)
        {
            if (r.Pid > 0 && r.MinCreationTime100ns > 0 && visited.Add((r.Pid, r.MinCreationTime100ns)))
            {
                queue.Enqueue(r);
            }
        }

        while (queue.Count > 0)
        {
            var (parentPid, parentMinCreation100ns, parentMaxCreation100ns) = queue.Dequeue();
            if (!childrenByParent.TryGetValue(parentPid, out var children))
            {
                continue;
            }

            foreach (var child in children)
            {
                int childPid = child.Pid;
                string exeName = child.ExeName;
                // A matched, still-open process object pins the PID across the snapshot.
                // Its identity is already a traversal root. Keep an active sample active
                // until the next inspection, even if it exits during enumeration.
                if (observation.VerifiedDescendants.TryGetValue(childPid, out var pinned))
                {
                    if (child.CreationTime100ns != pinned.Creation)
                    {
                        observationIncomplete = true;
                        issues.Add($"Pinned descendant PID {childPid} disagrees with snapshot creation time.");
                    }
                    continue;
                }

                long childCreation100ns = child.CreationTime100ns;
                if (childCreation100ns <= 0)
                {
                    observationIncomplete = true;
                    issues.Add($"Candidate descendant PID {childPid} lacks a snapshot creation identity.");
                    continue;
                }

                // Exclude unrelated snapshot rows before a probe failure can mark the tree incomplete.
                if (childCreation100ns < parentMinCreation100ns
                    || (parentMaxCreation100ns.HasValue && childCreation100ns >= parentMaxCreation100ns.Value))
                {
                    continue;
                }

                ChildProcessProbeResult probe = _childProbeOverride is not null
                    ? _childProbeOverride(childPid)
                    : ProbeChildProcessOnWindows(childPid, observation);

                // A child can start while Windows is collecting the snapshot. Correlate
                // the handle with the original row, independent of wall-clock precision.
                bool verified = probe.Exists && probe.Accessible && probe.CreationTime100ns == childCreation100ns;
                if (!probe.Exists)
                {
                    observationIncomplete = true;
                    issues.Add($"Candidate descendant PID {childPid} disappeared during inspection.");
                }
                else if (!probe.Accessible || probe.CreationTime100ns is not > 0)
                {
                    // R-011C-02: NEVER silently omit an inaccessible/unverifiable descendant (e.g. elevated child)!
                    hasUnverifiableDescendant = true;
                    observationIncomplete = true;
                    issues.Add($"Inaccessible candidate descendant PID {childPid} ({exeName}): {probe.Error ?? "access denied or creation time unreadable"}.");
                }
                else if (!verified)
                {
                    observationIncomplete = true;
                    issues.Add($"Candidate descendant PID {childPid} changed during enumeration. " +
                        $"Snapshot creation={childCreation100ns}, handle creation={probe.CreationTime100ns}.");
                }

                if (!visited.Add((childPid, childCreation100ns)))
                {
                    continue;
                }

                // Still walk the original lineage on failure. A later replacement's
                // creation bounds that lineage, but its exit proves nothing about it.
                if (!verified || !probe.IsStillActive)
                {
                    long? upperBound = verified ? ExclusiveExitBound(probe.ExitTime100ns) : null;
                    if (probe.CreationTime100ns > childCreation100ns)
                        upperBound = probe.CreationTime100ns;
                    queue.Enqueue((childPid, childCreation100ns, upperBound));
                    continue;
                }

                string effectiveName = !string.IsNullOrWhiteSpace(probe.ImagePath)
                    ? Path.GetFileName(probe.ImagePath)
                    : exeName;

                results.Add(new TrackedUpdateProcessIdentity(
                    ProcessId: childPid,
                    CreationTime100ns: childCreation100ns,
                    ExecutableName: effectiveName,
                    ImagePath: probe.ImagePath));

                queue.Enqueue((childPid, childCreation100ns, null));
            }
        }

        issues.AddRange(observation.Transitions);
        return new DescendantDiscoveryResult(
            ActiveDescendants: results,
            ObservationIncomplete: observationIncomplete,
            HasUnverifiableDescendant: hasUnverifiableDescendant,
            Detail: issues.Count > 0 ? string.Join(" ", issues) : null);
    }

    // Toolhelp has no creation time. A second PID/name/parent observation cannot
    // distinguish two successive invocations of the same installer. Capture the
    // creation FILETIME in the same native record as the parent and child PIDs.
    internal static ProcessSnapshotReadResult ReadProcessSnapshotFromWindows(SystemInformationReader? query = null)
    {
        const int systemProcessInformation = 5;
        const int statusInfoLengthMismatch = unchecked((int)0xC0000004);
        const int maxBytes = 32 * 1024 * 1024;
        query ??= NtQuerySystemInformation;
        int capacity = 1024 * 1024;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            IntPtr buffer = Marshal.AllocHGlobal(capacity);
            try
            {
                int status = query(systemProcessInformation, buffer, capacity, out int length);
                if (status == statusInfoLengthMismatch && length > 0 && length <= maxBytes)
                {
                    capacity = Math.Min(maxBytes, Math.Max(capacity * 2, length + 65536));
                    continue;
                }
                if (status != 0 || length <= 0 || length > capacity)
                    return new(false, [], $"SystemProcessInformation failed (NTSTATUS 0x{status:X8}, length {length}).");

                return ParseProcessSnapshot(buffer, length);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        return new(false, [], "Process snapshot exceeded the bounded buffer retries.");
    }

    private static ProcessSnapshotReadResult ParseProcessSnapshot(IntPtr buffer, int length)
    {
        int headerSize = Marshal.SizeOf<ProcessInformationHeader>();
        var entries = new List<SnapshotProcessEntry>();
        int offset = 0;
        while (offset <= length - headerSize)
        {
            var row = Marshal.PtrToStructure<ProcessInformationHeader>(buffer + offset);
            int size = row.NextEntryOffset == 0 ? length - offset : row.NextEntryOffset;
            if (size < headerSize || size > length - offset
                || row.Pid < 0 || row.Pid > int.MaxValue || row.ParentPid < 0 || row.ParentPid > int.MaxValue)
                break;

            string name = string.Empty;
            if (row.NameLength != 0)
            {
                long nameOffset = row.NameBuffer.ToInt64() - (buffer + offset).ToInt64();
                if (row.NameLength % 2 != 0 || row.NameLength > row.NameCapacity
                    || nameOffset < headerSize || nameOffset > size - row.NameLength)
                    break;
                name = Marshal.PtrToStringUni(row.NameBuffer, row.NameLength / 2)!;
            }
            entries.Add(new((int)row.Pid, (int)row.ParentPid, name, row.CreateTime));
            if (row.NextEntryOffset == 0)
            {
                // CreateTime is in the SDK's reserved prefix. Fail closed if this
                // Windows layout cannot reproduce our own independent handle time.
                if (!TryReadProcessCreationTime(GetCurrentProcess(), out long creation, out _)
                    || !entries.Any(e => e.Pid == Environment.ProcessId && e.CreationTime100ns == creation))
                    return new(false, [], "Could not verify process snapshot creation-time layout.");
                return new(true, entries);
            }
            offset += size;
        }
        return new(false, [], "Malformed or truncated SystemProcessInformation snapshot.");
    }

    private ChildProcessProbeResult ProbeChildProcessOnWindows(int childPid, Observation observation)
    {
        var result = InspectOnWindows(childPid, null, null, observation, retainDescendant: false);
        return new ChildProcessProbeResult(
            Exists: result.Status != UpdateProcessInspectionStatus.ProcessNotFound,
            Accessible: result.Status is UpdateProcessInspectionStatus.RunningMatchingProcess
                or UpdateProcessInspectionStatus.ConfirmedProcessExited,
            IsStillActive: result.Status == UpdateProcessInspectionStatus.RunningMatchingProcess,
            CreationTime100ns: result.ObservedCreationTime100ns,
            ImagePath: result.ObservedImagePath,
            Error: result.Status == UpdateProcessInspectionStatus.AccessDeniedOrUnverifiable ? result.Detail : null,
            ExitTime100ns: result.ExitTime100ns);
    }

    private static string? TryQueryFullProcessImageName(IntPtr hProc)
    {
        char[] buf = new char[1024];
        uint len = (uint)buf.Length;
        if (!QueryFullProcessImageNameW(hProc, 0, buf, ref len) || len == 0)
        {
            return null;
        }
        return new string(buf, 0, (int)len);
    }

    // SYSTEM_PROCESS_INFORMATION through InheritedFromUniqueProcessId.
    // The native UNICODE_STRING and HANDLE fields use platform pointer alignment.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformationHeader
    {
        public int NextEntryOffset, NumberOfThreads;
        public long WorkingSetPrivateSize;
        public uint HardFaultCount, NumberOfThreadsHighWatermark;
        public ulong CycleTime;
        public long CreateTime, UserTime, KernelTime;
        public ushort NameLength, NameCapacity;
        public IntPtr NameBuffer;
        public int BasePriority;
        public nint Pid, ParentPid;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        IntPtr hProcess,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpCreationTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpExitTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpKernelTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpUserTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    internal delegate int SystemInformationReader(int infoClass, IntPtr buffer, int capacity, out int length);

    [DllImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int capacity, out int length);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentProcess();
}

public sealed record InstalledPackageVersionObservation(
    bool QuerySucceeded,
    bool PackageFound,
    string? ObservedVersion,
    string? ErrorMessage = null);

public interface IWinGetPackageVersionProvider
{
    InstalledPackageVersionObservation QueryInstalledVersion(
        string winGetExecutablePath,
        string packageId,
        string source);
}

internal sealed class WinGetCommandPackageVersionProvider : IWinGetPackageVersionProvider
{
    private readonly ISecurityCommandRunner _runner;

    public WinGetCommandPackageVersionProvider(ISecurityCommandRunner runner)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    }

    public InstalledPackageVersionObservation QueryInstalledVersion(
        string winGetExecutablePath,
        string packageId,
        string source)
    {
        if (string.IsNullOrWhiteSpace(winGetExecutablePath)
            || !SecurityUpdateValidator.IsValidPackageId(packageId)
            || !SecurityUpdateValidator.IsApprovedSource(source))
        {
            return new InstalledPackageVersionObservation(false, false, null, "Invalid WinGet executable or package parameters for version observation.");
        }

        // Strictly read-only WinGet query for exact installed version evidence.
        CommandExecutionOutput output = _runner.RunProcess(
            winGetExecutablePath,
            ["list", "--id", packageId.Trim(), "--exact", "--source", source.Trim(), "--disable-interactivity"],
            TimeSpan.FromSeconds(30));

        if (!output.Started || output.ExitCode != 0 || output.TimedOut || output.CommunicationFailed
            || output.LaunchUncertain || output.OutputObservationFailed || output.ProcessTreeObservationIncomplete
            || output.HasUnverifiableDescendant || output.ActiveDescendants is { Count: > 0 }
            || !string.IsNullOrWhiteSpace(output.LaunchError))
        {
            return new InstalledPackageVersionObservation(
                false,
                false,
                null,
                output.LaunchError ?? $"WinGet version query did not complete cleanly (exit code 0x{output.ExitCode:X8}).");
        }

        ParsedInstalledPackageQuery parsed = WinGetOutputParser.ParseInstalledPackageList(output.StdOut, packageId, source);
        if (!parsed.HeaderRecognized)
        {
            return new InstalledPackageVersionObservation(
                false,
                false,
                null,
                parsed.AmbiguityReason ?? $"Unable to parse WinGet list output (exit code 0x{unchecked((uint)output.ExitCode):X8}).");
        }

        if (!parsed.PackageFound)
        {
            return new InstalledPackageVersionObservation(true, false, null, parsed.AmbiguityReason);
        }

        if (parsed.IsAmbiguous || string.IsNullOrWhiteSpace(parsed.ObservedVersion))
        {
            return new InstalledPackageVersionObservation(
                false,
                true,
                null,
                parsed.AmbiguityReason ?? "Observed package version was ambiguous or unknown.");
        }

        return new InstalledPackageVersionObservation(true, true, parsed.ObservedVersion);
    }
}

/// <summary>
/// Supported Windows OS boot-session evidence for verifying whether a real Windows reboot
/// occurred strictly after an interrupted WinGet operation (011C-R3).
/// Uses read-only kernel SystemTimeOfDayInformation.BootTime and optional PrefetchParameters\BootId.
/// Never relies solely on application restart or wall-clock elapsed time, and never initiates a reboot.
/// </summary>
public sealed record WindowsBootSessionInfo(
    bool IsAvailable,
    DateTimeOffset? BootTimeUtc,
    int? BootId,
    string Source,
    string? Error = null);

public interface IWindowsBootSessionProvider
{
    WindowsBootSessionInfo GetCurrentBootSession();
}

public sealed class WindowsBootSessionProvider : IWindowsBootSessionProvider
{
    private const int SystemTimeOfDayInformationClass = 3;
    private static readonly TimeSpan BootClockSkewMargin = TimeSpan.FromSeconds(5);

    public WindowsBootSessionInfo GetCurrentBootSession()
    {
        try
        {
            var info = new SystemTimeOfDayInformation();
            int size = Marshal.SizeOf<SystemTimeOfDayInformation>();
            int ntStatus = NtQuerySystemInformation(SystemTimeOfDayInformationClass, ref info, size, out _);
            if (ntStatus != 0 || info.BootTime <= 0)
            {
                return new WindowsBootSessionInfo(
                    IsAvailable: false,
                    BootTimeUtc: null,
                    BootId: null,
                    Source: "ntdll!NtQuerySystemInformation(SystemTimeOfDayInformation)",
                    Error: $"Unable to query Windows kernel boot time (NTSTATUS 0x{unchecked((uint)ntStatus):X8}).");
            }

            DateTimeOffset bootUtc = DateTimeOffset.FromFileTime(info.BootTime).ToUniversalTime();
            int? bootId = TryReadWindowsBootId();
            string src = bootId.HasValue
                ? $"Windows Kernel BootTime + BootId #{bootId.Value}"
                : "Windows Kernel BootTime (SystemTimeOfDayInformation)";

            return new WindowsBootSessionInfo(
                IsAvailable: true,
                BootTimeUtc: bootUtc,
                BootId: bootId,
                Source: src);
        }
        catch (Exception ex)
        {
            return new WindowsBootSessionInfo(
                IsAvailable: false,
                BootTimeUtc: null,
                BootId: null,
                Source: "Windows Kernel BootTime",
                Error: $"Failed reading Windows boot-session evidence: {ex.Message}");
        }
    }

    public static bool IsConfirmedSubsequentReboot(
        DurableSoftwareUpdateOperationRecord record,
        WindowsBootSessionInfo currentBoot,
        out string detail)
    {
        if (!currentBoot.IsAvailable || !currentBoot.BootTimeUtc.HasValue)
        {
            detail = currentBoot.Error ?? "Reliable Windows boot-session evidence is currently unavailable.";
            return false;
        }

        DateTimeOffset anchorUtc = record.CreatedAtUtc;
        if (record.DispatchedAtUtc.HasValue && record.DispatchedAtUtc.Value > anchorUtc)
        {
            anchorUtc = record.DispatchedAtUtc.Value;
        }
        if (record.ProcessCreationTimeUtc.HasValue && record.ProcessCreationTimeUtc.Value > anchorUtc)
        {
            anchorUtc = record.ProcessCreationTimeUtc.Value;
        }

        if (record.BootId.HasValue && currentBoot.BootId.HasValue)
        {
            if (currentBoot.BootId.Value <= record.BootId.Value)
            {
                detail = $"Current Windows boot session (BootId #{currentBoot.BootId.Value}, booted {currentBoot.BootTimeUtc.Value:O}) matches or precedes the interrupted operation's boot session (BootId #{record.BootId.Value}); application restart alone does not establish a Windows reboot.";
                return false;
            }

            if (currentBoot.BootTimeUtc.Value <= anchorUtc)
            {
                detail = $"Windows kernel boot timestamp ({currentBoot.BootTimeUtc.Value:O}) is not subsequent to the interrupted operation timestamp ({anchorUtc:O}).";
                return false;
            }

            detail = $"Confirmed subsequent Windows reboot via {currentBoot.Source} (BootId #{record.BootId.Value} -> #{currentBoot.BootId.Value}, booted {currentBoot.BootTimeUtc.Value:O} after interruption at {anchorUtc:O}).";
            return true;
        }

        if (currentBoot.BootTimeUtc.Value > anchorUtc + BootClockSkewMargin)
        {
            detail = $"Confirmed subsequent Windows reboot via {currentBoot.Source} (booted {currentBoot.BootTimeUtc.Value:O} strictly after interruption at {anchorUtc:O}).";
            return true;
        }

        detail = $"Windows last booted at {currentBoot.BootTimeUtc.Value:O}, which is not subsequent to the interrupted operation at {anchorUtc:O}; a manual Windows reboot is required before clearing this lock.";
        return false;
    }

    private static int? TryReadWindowsBootId()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters",
                writable: false);
            object? val = key?.GetValue("BootId");
            return val is int i && i > 0 ? i : null;
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTimeOfDayInformation
    {
        public long BootTime;
        public long CurrentTime;
        public long TimeZoneBias;
        public uint TimeZoneId;
        public uint Reserved;
        public ulong BootTimeBias;
        public ulong SleepTimeBias;
    }

    [DllImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtQuerySystemInformation(
        int systemInformationClass,
        ref SystemTimeOfDayInformation systemInformation,
        int systemInformationLength,
        out int returnLength);
}

/// <summary>
/// Concurrency-safe coordinator for WinGet software updates and interrupted-update recovery (V-10 / 011C-R3).
/// Kept strictly separate from privileged Windows servicing (ServicingOperationCoordinator).
/// Enforces single-flight update/recovery execution and fail-closed blocking whenever any durable or
/// in-memory WinGet operation remains unresolved.
/// </summary>
public interface ISoftwareUpdateCoordinator
{
    bool HasBlockingCondition(out string? blockingReason);
    bool TryReserveUpdate(string batchId, out IDisposable? lease, out string? blockingReason);
    bool TryReserveRecovery(string operationInstanceId, out IDisposable? lease, out string? blockingReason)
    {
        lease = null;
        blockingReason = "Recovery reservation is not supported by this coordinator.";
        return false;
    }
    void RegisterInMemoryUnresolvedCheck(Func<IReadOnlyList<DurableSoftwareUpdateOperationRecord>> unresolvedProvider);
}

public sealed class SoftwareUpdateCoordinator : ISoftwareUpdateCoordinator
{
    private readonly object _gate = new();
    private readonly IPersistenceStore? _persistenceStore;
    private Func<IReadOnlyList<DurableSoftwareUpdateOperationRecord>>? _inMemoryUnresolvedProvider;
    private ActiveUpdateLease? _activeLease;

    public SoftwareUpdateCoordinator(IPersistenceStore? persistenceStore = null)
    {
        _persistenceStore = persistenceStore;
    }

    public void RegisterInMemoryUnresolvedCheck(Func<IReadOnlyList<DurableSoftwareUpdateOperationRecord>> unresolvedProvider)
    {
        lock (_gate)
        {
            _inMemoryUnresolvedProvider = unresolvedProvider;
        }
    }

    public bool HasBlockingCondition(out string? blockingReason)
    {
        lock (_gate)
        {
            return IsBlockedLocked(out blockingReason);
        }
    }

    public bool TryReserveUpdate(string batchId, out IDisposable? lease, out string? blockingReason)
    {
        lease = null;
        lock (_gate)
        {
            if (IsBlockedLocked(out blockingReason))
            {
                return false;
            }

            var created = new ActiveUpdateLease(this, batchId, isRecovery: false);
            _activeLease = created;
            lease = created;
            blockingReason = null;
            return true;
        }
    }

    public bool TryReserveRecovery(string operationInstanceId, out IDisposable? lease, out string? blockingReason)
    {
        lease = null;
        lock (_gate)
        {
            if (_activeLease is not null)
            {
                blockingReason = _activeLease.IsRecovery
                    ? "Another interrupted-update recovery request is already in progress."
                    : $"Cannot clear an interrupted update lock while WinGet update batch ('{_activeLease.BatchId}') is actively executing.";
                return false;
            }

            var created = new ActiveUpdateLease(this, $"recovery:{operationInstanceId}", isRecovery: true);
            _activeLease = created;
            lease = created;
            blockingReason = null;
            return true;
        }
    }

    private bool IsBlockedLocked(out string? blockingReason)
    {
        if (_activeLease is not null)
        {
            blockingReason = _activeLease.IsRecovery
                ? "An interrupted-update lock recovery is currently in progress. Wait for recovery to complete before starting another update."
                : $"Another WinGet software update batch ('{_activeLease.BatchId}') is already running. Wait for it to finish before starting another update.";
            return true;
        }

        if (_inMemoryUnresolvedProvider is not null)
        {
            try
            {
                IReadOnlyList<DurableSoftwareUpdateOperationRecord> inMem = _inMemoryUnresolvedProvider();
                if (inMem.Count > 0)
                {
                    DurableSoftwareUpdateOperationRecord latest = inMem[^1];
                    blockingReason = FormatUnresolvedBlockingMessage(latest);
                    return true;
                }
            }
            catch (Exception ex)
            {
                blockingReason = $"Unable to verify unresolved WinGet update state ({ex.Message}); blocking new updates conservatively.";
                return true;
            }
        }

        if (_persistenceStore is not null)
        {
            try
            {
                IReadOnlyList<DurableSoftwareUpdateOperationRecord> durable = _persistenceStore.QueryUnresolvedSoftwareUpdateOperations();
                if (durable.Count > 0)
                {
                    DurableSoftwareUpdateOperationRecord latest = durable[^1];
                    blockingReason = FormatUnresolvedBlockingMessage(latest);
                    return true;
                }
            }
            catch (Exception ex)
            {
                blockingReason = $"Unable to read durable WinGet update safety records ({ex.Message}); blocking new updates until local storage is accessible.";
                return true;
            }
        }

        blockingReason = null;
        return false;
    }

    private static string FormatUnresolvedBlockingMessage(DurableSoftwareUpdateOperationRecord record)
    {
        string pidPart = record.ProcessId.HasValue ? $" (PID {record.ProcessId.Value})" : string.Empty;
        return $"A previous WinGet update for '{record.PackageId}' -> {record.TargetVersion}{pidPart} is unresolved in state {record.ReconciliationState}. Additional WinGet updates are blocked until read-only reconciliation confirms completion or you explicitly acknowledge and clear the interrupted lock.";
    }

    private void ReleaseLease(ActiveUpdateLease lease)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_activeLease, lease))
            {
                _activeLease = null;
            }
        }
    }

    private sealed class ActiveUpdateLease(SoftwareUpdateCoordinator owner, string batchId, bool isRecovery) : IDisposable
    {
        private int _released;
        public string BatchId { get; } = batchId;
        public bool IsRecovery { get; } = isRecovery;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.ReleaseLease(this);
            }
        }
    }
}
