using System.ComponentModel;
using System.Diagnostics;
using Vergil.Core.Telemetry;

namespace Vergil.Infrastructure.Hardware;

/// <summary>
/// Strictly read-only process inventory and CPU/memory sampler.
/// Handles protected/inaccessible/terminated processes cleanly, detects PID reuse via StartTime,
/// and never collects command-line arguments, environment variables, or termination capabilities.
/// </summary>
internal sealed class ProcessMonitor
{
    private readonly ProcessCpuCalculator _calculator;

    public ProcessMonitor(int logicalProcessorCount)
    {
        _calculator = new ProcessCpuCalculator(logicalProcessorCount);
    }

    public ProcessTelemetry Sample(DateTimeOffset capturedAtUtc)
    {
        Process[] processes = Process.GetProcesses();
        var rawSnapshots = new List<RawProcessSnapshot>(processes.Length);
        int inaccessibleCount = 0;

        foreach (Process proc in processes)
        {
            using (proc)
            {
                int pid;
                string name;
                try
                {
                    pid = proc.Id;
                    name = proc.ProcessName;
                }
                catch
                {
                    // Process exited before metadata could be read.
                    continue;
                }

                // Skip System Idle Process (PID 0) from active user process list.
                if (pid == 0)
                {
                    continue;
                }

                long? workingSet = null;
                MetricAvailabilityState memState = MetricAvailabilityState.Available;
                try
                {
                    workingSet = proc.WorkingSet64;
                }
                catch (Win32Exception)
                {
                    memState = MetricAvailabilityState.AccessDenied;
                }
                catch (InvalidOperationException)
                {
                    continue; // Exited mid-sample
                }
                catch
                {
                    memState = MetricAvailabilityState.Error;
                }

                TimeSpan? cpuTime = null;
                long? startTimeTicks = null;
                MetricAvailabilityState cpuState = MetricAvailabilityState.Available;
                string? note = null;

                try
                {
                    cpuTime = proc.TotalProcessorTime;
                    try
                    {
                        startTimeTicks = proc.StartTime.ToUniversalTime().Ticks;
                    }
                    catch
                    {
                        // StartTime can be restricted independently on some system processes; fallback uses name + monotonic time.
                    }
                }
                catch (Win32Exception)
                {
                    cpuState = MetricAvailabilityState.AccessDenied;
                    note = "CPU counters unavailable (access denied under standard user privileges).";
                    inaccessibleCount++;
                }
                catch (UnauthorizedAccessException)
                {
                    cpuState = MetricAvailabilityState.AccessDenied;
                    note = "CPU counters unavailable (access denied).";
                    inaccessibleCount++;
                }
                catch (InvalidOperationException)
                {
                    continue; // Terminated during sampling
                }
                catch
                {
                    cpuState = MetricAvailabilityState.Error;
                    note = "Unable to sample process CPU counters.";
                }

                rawSnapshots.Add(new RawProcessSnapshot(
                    ProcessId: pid,
                    Name: name,
                    StartTimeUtcTicks: startTimeTicks,
                    TotalProcessorTime: cpuTime,
                    CpuAvailability: cpuState,
                    WorkingSetBytes: workingSet,
                    MemoryAvailability: memState,
                    Note: note));
            }
        }

        IReadOnlyList<ProcessSample> computed = _calculator.Compute(rawSnapshots, capturedAtUtc);

        return new ProcessTelemetry(
            CapturedAtUtc: capturedAtUtc,
            TotalProcessCount: computed.Count,
            InaccessibleProcessCount: inaccessibleCount,
            Processes: computed);
    }
}
