namespace Vergil.Core.Telemetry;

public sealed record MetricSessionStats(
    string SensorKey,
    string Unit,
    double? Current,
    double? Min,
    double? Avg,
    double? Max,
    int ValidSampleCount);

public sealed record HistorySamplePoint(
    DateTimeOffset Timestamp,
    double? CpuTemperature,
    double? CpuUtilization,
    double? PrimaryGpuTemperature,
    double? PrimaryGpuUtilization,
    double? MemoryUtilization);

public sealed record TelemetryHistoryResponse(
    string Range,
    bool IsAvailable,
    string? UnavailableReason,
    DateTimeOffset SessionStartedUtc,
    DateTimeOffset? WindowStartUtc,
    DateTimeOffset? WindowEndUtc,
    IReadOnlyList<HistorySamplePoint> Points,
    IReadOnlyDictionary<string, MetricSessionStats> Stats);

/// <summary>
/// Thread-safe, bounded in-memory session history and statistics tracker.
/// Stores only genuinely collected, valid, non-stale samples up to MaxCapacity
/// (default: 1800 samples = 1 hour at 2-second sampling interval).
/// Never fabricates, extrapolates, or includes stale/invalid readings in statistics.
/// </summary>
public sealed class TelemetryHistoryTracker
{
    public const int DefaultMaxSamples = 1800; // 1 hour @ 2-second sampling interval
    public static readonly TimeSpan DefaultMaxMetricAge = TimeSpan.FromSeconds(15);

    private readonly object _sync = new();
    private readonly int _maxSamples;
    private readonly TimeSpan _maxMetricAge;
    private readonly LinkedList<HistorySamplePoint> _points = new();
    private DateTimeOffset _sessionStartedUtc;
    private DateTimeOffset? _lastRecordedTimestamp;

    public TelemetryHistoryTracker(
        int maxSamples = DefaultMaxSamples,
        DateTimeOffset? sessionStartedUtc = null,
        TimeSpan? maxMetricAge = null)
    {
        if (maxSamples <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSamples), "Max sample capacity must be positive.");
        }

        _maxSamples = maxSamples;
        _maxMetricAge = maxMetricAge ?? DefaultMaxMetricAge;
        _sessionStartedUtc = sessionStartedUtc ?? DateTimeOffset.UtcNow;
    }

    public int MaxSamples => _maxSamples;

    public DateTimeOffset SessionStartedUtc
    {
        get
        {
            lock (_sync)
            {
                return _sessionStartedUtc;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _points.Count;
            }
        }
    }

    public HistorySamplePoint RecordSample(
        DateTimeOffset timestamp,
        TelemetryMetric? cpuTemperature,
        TelemetryMetric? cpuUtilization,
        TelemetryMetric? primaryGpuTemperature,
        TelemetryMetric? primaryGpuUtilization,
        TelemetryMetric? memoryUtilization)
    {
        double? cpuTempVal = ExtractValidTemperature(cpuTemperature, timestamp, rejectThermalZones: true);
        double? cpuUtilVal = ExtractValidPercent(cpuUtilization, timestamp);
        double? gpuTempVal = ExtractValidTemperature(primaryGpuTemperature, timestamp, rejectThermalZones: false);
        double? gpuUtilVal = ExtractValidPercent(primaryGpuUtilization, timestamp);
        double? memUtilVal = ExtractValidPercent(memoryUtilization, timestamp);

        lock (_sync)
        {
            // Protect history timeline against backwards/duplicate timestamps (e.g., NTP adjustment or stale replay).
            DateTimeOffset effectiveTimestamp = timestamp;
            if (_lastRecordedTimestamp.HasValue && timestamp <= _lastRecordedTimestamp.Value)
            {
                // Stale or duplicate sample timestamp: return a non-recorded missing-value point without corrupting history.
                return new HistorySamplePoint(timestamp, null, null, null, null, null);
            }

            if (_points.Count == 0)
            {
                _sessionStartedUtc = effectiveTimestamp;
            }

            var point = new HistorySamplePoint(
                effectiveTimestamp,
                cpuTempVal,
                cpuUtilVal,
                gpuTempVal,
                gpuUtilVal,
                memUtilVal);

            _points.AddLast(point);
            _lastRecordedTimestamp = effectiveTimestamp;

            while (_points.Count > _maxSamples)
            {
                _points.RemoveFirst();
            }

            return point;
        }
    }

    public IReadOnlyDictionary<string, MetricSessionStats> GetSessionStatsSnapshot()
    {
        lock (_sync)
        {
            return BuildStatsDictionary(_points);
        }
    }

    public TelemetryHistoryResponse QueryRange(string range, DateTimeOffset? nowUtc = null)
    {
        string normalized = (range ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is "24h" or "7d")
        {
            return new TelemetryHistoryResponse(
                Range: normalized,
                IsAvailable: false,
                UnavailableReason: $"Historical range '{normalized}' requires local SQLite persistence, which is not yet implemented.",
                SessionStartedUtc: SessionStartedUtc,
                WindowStartUtc: null,
                WindowEndUtc: null,
                Points: Array.Empty<HistorySamplePoint>(),
                Stats: new Dictionary<string, MetricSessionStats>(StringComparer.Ordinal));
        }

        TimeSpan? duration = normalized switch
        {
            "5m" => TimeSpan.FromMinutes(5),
            "15m" => TimeSpan.FromMinutes(15),
            "1h" => TimeSpan.FromHours(1),
            _ => null
        };

        if (!duration.HasValue)
        {
            return new TelemetryHistoryResponse(
                Range: normalized,
                IsAvailable: false,
                UnavailableReason: $"Unsupported historical range '{range}'. Supported session ranges are 5m, 15m, and 1h.",
                SessionStartedUtc: SessionStartedUtc,
                WindowStartUtc: null,
                WindowEndUtc: null,
                Points: Array.Empty<HistorySamplePoint>(),
                Stats: new Dictionary<string, MetricSessionStats>(StringComparer.Ordinal));
        }

        List<HistorySamplePoint> filtered;
        DateTimeOffset sessionStart;
        DateTimeOffset endTime;
        DateTimeOffset cutoff;

        lock (_sync)
        {
            sessionStart = _sessionStartedUtc;
            endTime = nowUtc ?? (_points.Last?.Value.Timestamp ?? DateTimeOffset.UtcNow);
            cutoff = endTime - duration.Value;
            filtered = new List<HistorySamplePoint>(_points.Count);
            foreach (var p in _points)
            {
                if (p.Timestamp >= cutoff && p.Timestamp <= endTime)
                {
                    filtered.Add(p);
                }
            }
        }

        var rangeStats = BuildStatsDictionary(filtered);

        return new TelemetryHistoryResponse(
            Range: normalized,
            IsAvailable: true,
            UnavailableReason: null,
            SessionStartedUtc: sessionStart,
            WindowStartUtc: filtered.Count > 0 ? filtered[0].Timestamp : null,
            WindowEndUtc: filtered.Count > 0 ? filtered[^1].Timestamp : null,
            Points: filtered,
            Stats: rangeStats);
    }

    private double? ExtractFreshAvailableValue(TelemetryMetric? metric, DateTimeOffset sampleTimestamp)
    {
        if (metric is null || metric.Availability != MetricAvailabilityState.Available || !metric.Value.HasValue)
        {
            return null;
        }

        double value = metric.Value.Value;
        if (!double.IsFinite(value))
        {
            return null;
        }

        // Reject stale readings whose measurement timestamp has exceeded the freshness window.
        TimeSpan age = sampleTimestamp - metric.Timestamp;
        if (age > _maxMetricAge)
        {
            return null;
        }

        return value;
    }

    private double? ExtractValidTemperature(TelemetryMetric? metric, DateTimeOffset sampleTimestamp, bool rejectThermalZones)
    {
        double? val = ExtractFreshAvailableValue(metric, sampleTimestamp);
        if (!val.HasValue)
        {
            return null;
        }

        if (rejectThermalZones && TelemetryValidator.IsUnrelatedThermalZoneSource(metric!.DataSource))
        {
            return null;
        }

        return TelemetryValidator.IsPlausibleOperatingTemperatureC(val.Value) ? val.Value : null;
    }

    private double? ExtractValidPercent(TelemetryMetric? metric, DateTimeOffset sampleTimestamp)
    {
        double? val = ExtractFreshAvailableValue(metric, sampleTimestamp);
        if (!val.HasValue)
        {
            return null;
        }

        // 0% utilization is valid; only negative or >100% readings are invalid.
        return val.Value >= 0.0 && val.Value <= 100.0 ? val.Value : null;
    }

    private static Dictionary<string, MetricSessionStats> BuildStatsDictionary(IEnumerable<HistorySamplePoint> points)
    {
        var list = points as IReadOnlyList<HistorySamplePoint> ?? points.ToList();
        return new Dictionary<string, MetricSessionStats>(StringComparer.Ordinal)
        {
            ["cpu:temperature"] = ComputeStats("cpu:temperature", "°C", list.Select(p => p.CpuTemperature)),
            ["cpu:utilization"] = ComputeStats("cpu:utilization", "%", list.Select(p => p.CpuUtilization)),
            ["gpu:primary:temperature"] = ComputeStats("gpu:primary:temperature", "°C", list.Select(p => p.PrimaryGpuTemperature)),
            ["gpu:primary:utilization"] = ComputeStats("gpu:primary:utilization", "%", list.Select(p => p.PrimaryGpuUtilization)),
            ["memory:utilization"] = ComputeStats("memory:utilization", "%", list.Select(p => p.MemoryUtilization))
        };
    }

    private static MetricSessionStats ComputeStats(string key, string unit, IEnumerable<double?> values)
    {
        double? current = null;
        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
        double sum = 0;
        int count = 0;

        foreach (double? v in values)
        {
            if (v.HasValue && double.IsFinite(v.Value))
            {
                double val = v.Value;
                current = val;
                if (val < min) min = val;
                if (val > max) max = val;
                sum += val;
                count++;
            }
            else
            {
                current = null;
            }
        }

        if (count == 0)
        {
            return new MetricSessionStats(key, unit, null, null, null, null, 0);
        }

        return new MetricSessionStats(
            key,
            unit,
            current.HasValue ? Math.Round(current.Value, 2) : null,
            Math.Round(min, 2),
            Math.Round(sum / count, 2),
            Math.Round(max, 2),
            count);
    }
}
