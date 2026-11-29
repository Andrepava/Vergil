namespace Vergil.Core.Telemetry;

public readonly record struct RawProcessSnapshot(
    int ProcessId,
    string Name,
    long? StartTimeUtcTicks,
    TimeSpan? TotalProcessorTime,
    MetricAvailabilityState CpuAvailability,
    long? WorkingSetBytes,
    MetricAvailabilityState MemoryAvailability,
    string? Note = null);

/// <summary>
/// Computes per-process CPU utilization from successive TotalProcessorTime deltas while handling
/// PID reuse (via StartTimeUtcTicks), first-seen processes, and inaccessible processes cleanly.
/// </summary>
public sealed class ProcessCpuCalculator
{
    private readonly record struct PreviousSample(
        string Name,
        long? StartTimeUtcTicks,
        TimeSpan TotalProcessorTime,
        DateTimeOffset SampledAtUtc);

    private readonly Dictionary<int, PreviousSample> _previousByPid = new();
    private readonly int _logicalProcessorCount;

    public ProcessCpuCalculator(int logicalProcessorCount)
    {
        _logicalProcessorCount = Math.Max(1, logicalProcessorCount);
    }

    public IReadOnlyList<ProcessSample> Compute(
        IReadOnlyList<RawProcessSnapshot> currentProcesses,
        DateTimeOffset capturedAtUtc)
    {
        var activePids = new HashSet<int>(currentProcesses.Count);
        var results = new List<ProcessSample>(currentProcesses.Count);

        foreach (RawProcessSnapshot raw in currentProcesses)
        {
            activePids.Add(raw.ProcessId);

            if (raw.CpuAvailability != MetricAvailabilityState.Available || !raw.TotalProcessorTime.HasValue)
            {
                _previousByPid.Remove(raw.ProcessId);
                results.Add(new ProcessSample(
                    raw.ProcessId,
                    raw.Name,
                    null,
                    raw.CpuAvailability == MetricAvailabilityState.Available
                        ? MetricAvailabilityState.TemporarilyUnavailable
                        : raw.CpuAvailability,
                    raw.WorkingSetBytes,
                    raw.MemoryAvailability,
                    raw.Note));
                continue;
            }

            double? cpuPercent = null;
            MetricAvailabilityState finalCpuState = MetricAvailabilityState.TemporarilyUnavailable;
            string? note = raw.Note;

            if (_previousByPid.TryGetValue(raw.ProcessId, out PreviousSample prev))
            {
                bool pidReused =
                    (prev.StartTimeUtcTicks.HasValue && raw.StartTimeUtcTicks.HasValue && prev.StartTimeUtcTicks.Value != raw.StartTimeUtcTicks.Value)
                    || (!prev.StartTimeUtcTicks.HasValue && !string.Equals(prev.Name, raw.Name, StringComparison.OrdinalIgnoreCase))
                    || raw.TotalProcessorTime.Value < prev.TotalProcessorTime;

                double elapsedMs = (capturedAtUtc - prev.SampledAtUtc).TotalMilliseconds;

                if (!pidReused && elapsedMs > 50)
                {
                    double cpuDeltaMs = (raw.TotalProcessorTime.Value - prev.TotalProcessorTime).TotalMilliseconds;
                    double percent = (cpuDeltaMs / (elapsedMs * _logicalProcessorCount)) * 100.0;
                    if (double.IsFinite(percent))
                    {
                        cpuPercent = Math.Round(Math.Clamp(percent, 0.0, 100.0), 2);
                        finalCpuState = MetricAvailabilityState.Available;
                    }
                    else
                    {
                        finalCpuState = MetricAvailabilityState.Error;
                        note = "Non-finite CPU delta.";
                    }
                }
                else if (pidReused)
                {
                    note = "Process identifier reused; awaiting next baseline sample.";
                }
            }
            else
            {
                note ??= "Awaiting second sample for CPU delta.";
            }

            _previousByPid[raw.ProcessId] = new PreviousSample(
                raw.Name,
                raw.StartTimeUtcTicks,
                raw.TotalProcessorTime.Value,
                capturedAtUtc);

            results.Add(new ProcessSample(
                raw.ProcessId,
                raw.Name,
                cpuPercent,
                finalCpuState,
                raw.WorkingSetBytes,
                raw.MemoryAvailability,
                note));
        }

        // Prune terminated PIDs to keep memory strictly bounded.
        if (_previousByPid.Count > activePids.Count)
        {
            List<int>? toRemove = null;
            foreach (int pid in _previousByPid.Keys)
            {
                if (!activePids.Contains(pid))
                {
                    toRemove ??= new List<int>();
                    toRemove.Add(pid);
                }
            }

            if (toRemove is not null)
            {
                foreach (int pid in toRemove)
                {
                    _previousByPid.Remove(pid);
                }
            }
        }

        return results;
    }
}
