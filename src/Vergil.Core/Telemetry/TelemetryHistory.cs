namespace Vergil.Core.Telemetry;

public sealed record MetricSessionStats(
    string SensorKey,
    string Unit,
    double? Current,
    double? Min,
    double? Avg,
    double? Max,
    int ValidSampleCount,
    string? HardwareName = null,
    string? HardwareId = null,
    bool IsLegacyRoleAggregate = false,
    double? LastKnownValue = null,
    DateTimeOffset? LastKnownTimestampUtc = null);

public sealed record HistorySamplePoint(
    DateTimeOffset Timestamp,
    double? CpuTemperature,
    double? CpuUtilization,
    double? PrimaryGpuTemperature,
    double? PrimaryGpuUtilization,
    double? MemoryUtilization,
    double? IntegratedGpuTemperature = null,
    double? IntegratedGpuUtilization = null,
    double? DedicatedGpuTemperature = null,
    double? DedicatedGpuUtilization = null,
    IReadOnlyDictionary<string, double?>? GpuTemperaturesByDeviceId = null,
    IReadOnlyDictionary<string, double?>? GpuUtilizationsByDeviceId = null);

public sealed record TelemetryHistoryResponse(
    string Range,
    bool IsAvailable,
    string? UnavailableReason,
    DateTimeOffset SessionStartedUtc,
    DateTimeOffset? WindowStartUtc,
    DateTimeOffset? WindowEndUtc,
    IReadOnlyList<HistorySamplePoint> Points,
    IReadOnlyDictionary<string, MetricSessionStats> Stats,
    string? IntegratedGpuName = null,
    string? DedicatedGpuName = null,
    string? PrimaryGpuName = null,
    bool IsPersisted = false,
    IReadOnlyDictionary<string, string>? GpuNamesByDeviceId = null,
    bool HasLegacyRoleGpuHistory = false);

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

    public static string GetGpuAdapterSensorKey(string deviceId, string metricSuffix) =>
        $"gpu:adapter:{deviceId}:{metricSuffix}";

    private readonly object _sync = new();
    private readonly int _maxSamples;
    private readonly TimeSpan _maxMetricAge;
    private readonly LinkedList<HistorySamplePoint> _points = new();
    private readonly Dictionary<string, string> _gpuNamesByDeviceId = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _sessionStartedUtc;
    private DateTimeOffset? _lastRecordedTimestamp;
    private string? _integratedGpuName;
    private string? _dedicatedGpuName;
    private string? _primaryGpuName;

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

    /// <summary>
    /// Seeds the bounded in-memory timeline on startup with recently persisted samples
    /// so session views (5m, 15m, 1h) seamlessly preserve pre-restart history and gap markers.
    /// </summary>
    public void HydrateFromPersistedPoints(
        IEnumerable<HistorySamplePoint> persistedPoints,
        string? integratedGpuName = null,
        string? dedicatedGpuName = null,
        string? primaryGpuName = null,
        IReadOnlyDictionary<string, string>? gpuNamesByDeviceId = null)
    {
        lock (_sync)
        {
            if (_points.Count > 0)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(integratedGpuName)) _integratedGpuName = integratedGpuName;
            if (!string.IsNullOrWhiteSpace(dedicatedGpuName)) _dedicatedGpuName = dedicatedGpuName;
            if (!string.IsNullOrWhiteSpace(primaryGpuName)) _primaryGpuName = primaryGpuName;
            if (gpuNamesByDeviceId is not null)
            {
                foreach (var kv in gpuNamesByDeviceId)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        _gpuNamesByDeviceId[kv.Key] = kv.Value;
                    }
                }
            }

            foreach (var p in persistedPoints.OrderBy(x => x.Timestamp))
            {
                if (_lastRecordedTimestamp.HasValue && p.Timestamp <= _lastRecordedTimestamp.Value)
                {
                    continue;
                }

                if (_points.Count == 0)
                {
                    _sessionStartedUtc = p.Timestamp;
                }

                _points.AddLast(p);
                _lastRecordedTimestamp = p.Timestamp;

                while (_points.Count > _maxSamples)
                {
                    _points.RemoveFirst();
                }
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _points.Clear();
            _gpuNamesByDeviceId.Clear();
            _lastRecordedTimestamp = null;
            _sessionStartedUtc = DateTimeOffset.UtcNow;
        }
    }

    internal Action CaptureClearBoundary()
    {
        LinkedListNode<HistorySamplePoint>? last;
        lock (_sync) { last = _points.Last; }
        return () =>
        {
            lock (_sync)
            {
                // A bounded timeline or a previous clear may already have evicted this point.
                if (last?.List is null) return;
                while (_points.First != last) _points.RemoveFirst();
                _points.RemoveFirst();
                if (_points.First is { } first) _sessionStartedUtc = first.Value.Timestamp;
                else Clear();
            }
        };
    }

    public HistorySamplePoint RecordSample(
        DateTimeOffset timestamp,
        TelemetryMetric? cpuTemperature,
        TelemetryMetric? cpuUtilization,
        TelemetryMetric? primaryGpuTemperature,
        TelemetryMetric? primaryGpuUtilization,
        TelemetryMetric? memoryUtilization,
        TelemetryMetric? integratedGpuTemperature = null,
        TelemetryMetric? integratedGpuUtilization = null,
        TelemetryMetric? dedicatedGpuTemperature = null,
        TelemetryMetric? dedicatedGpuUtilization = null,
        string? integratedGpuName = null,
        string? dedicatedGpuName = null,
        string? primaryGpuName = null,
        IReadOnlyList<GpuTelemetry>? gpus = null)
    {
        double? cpuTempVal = ExtractValidTemperature(cpuTemperature, timestamp, rejectThermalZones: true);
        double? cpuUtilVal = ExtractValidPercent(cpuUtilization, timestamp);
        double? gpuTempVal = ExtractValidTemperature(primaryGpuTemperature, timestamp, rejectThermalZones: false);
        double? gpuUtilVal = ExtractValidPercent(primaryGpuUtilization, timestamp);
        double? memUtilVal = ExtractValidPercent(memoryUtilization, timestamp);
        double? igpuTempVal = ExtractValidTemperature(integratedGpuTemperature, timestamp, rejectThermalZones: false);
        double? igpuUtilVal = ExtractValidPercent(integratedGpuUtilization, timestamp);
        double? dgpuTempVal = ExtractValidTemperature(dedicatedGpuTemperature, timestamp, rejectThermalZones: false);
        double? dgpuUtilVal = ExtractValidPercent(dedicatedGpuUtilization, timestamp);

        Dictionary<string, double?>? perGpuTemps = null;
        Dictionary<string, double?>? perGpuUtils = null;
        if (gpus is not null && gpus.Count > 0)
        {
            perGpuTemps = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
            perGpuUtils = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
            foreach (GpuTelemetry gpu in gpus)
            {
                if (string.IsNullOrWhiteSpace(gpu.DeviceId)) continue;
                perGpuTemps[gpu.DeviceId] = ExtractValidTemperature(gpu.Temperature, timestamp, rejectThermalZones: false);
                perGpuUtils[gpu.DeviceId] = ExtractValidPercent(gpu.Utilization, timestamp);
            }
        }

        lock (_sync)
        {
            if (!string.IsNullOrWhiteSpace(integratedGpuName)) _integratedGpuName = integratedGpuName;
            if (!string.IsNullOrWhiteSpace(dedicatedGpuName)) _dedicatedGpuName = dedicatedGpuName;
            if (!string.IsNullOrWhiteSpace(primaryGpuName)) _primaryGpuName = primaryGpuName;
            if (gpus is not null)
            {
                foreach (GpuTelemetry gpu in gpus)
                {
                    if (!string.IsNullOrWhiteSpace(gpu.DeviceId) && !string.IsNullOrWhiteSpace(gpu.Name))
                    {
                        _gpuNamesByDeviceId[gpu.DeviceId] = gpu.Name;
                    }
                }
            }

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
                memUtilVal,
                igpuTempVal,
                igpuUtilVal,
                dgpuTempVal,
                dgpuUtilVal,
                perGpuTemps,
                perGpuUtils);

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
            return BuildStatsDictionary(_points, _integratedGpuName, _dedicatedGpuName, _primaryGpuName, _gpuNamesByDeviceId);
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
                UnavailableReason: $"Historical range '{normalized}' requires local SQLite persistence, which is unavailable in this configuration.",
                SessionStartedUtc: SessionStartedUtc,
                WindowStartUtc: null,
                WindowEndUtc: null,
                Points: Array.Empty<HistorySamplePoint>(),
                Stats: new Dictionary<string, MetricSessionStats>(StringComparer.Ordinal),
                IntegratedGpuName: _integratedGpuName,
                DedicatedGpuName: _dedicatedGpuName,
                PrimaryGpuName: _primaryGpuName,
                IsPersisted: false);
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
                UnavailableReason: $"Unsupported historical range '{range}'. Supported ranges are 5m, 15m, 1h, 24h, and 7d.",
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
        string? igpuName;
        string? dgpuName;
        string? primaryName;
        Dictionary<string, string> gpuNames;

        lock (_sync)
        {
            sessionStart = _sessionStartedUtc;
            igpuName = _integratedGpuName;
            dgpuName = _dedicatedGpuName;
            primaryName = _primaryGpuName;
            gpuNames = new Dictionary<string, string>(_gpuNamesByDeviceId, StringComparer.OrdinalIgnoreCase);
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

        var rangeStats = BuildStatsDictionary(filtered, igpuName, dgpuName, primaryName, gpuNames);

        return new TelemetryHistoryResponse(
            Range: normalized,
            IsAvailable: true,
            UnavailableReason: null,
            SessionStartedUtc: sessionStart,
            WindowStartUtc: filtered.Count > 0 ? filtered[0].Timestamp : null,
            WindowEndUtc: filtered.Count > 0 ? filtered[^1].Timestamp : null,
            Points: filtered,
            Stats: rangeStats,
            IntegratedGpuName: igpuName,
            DedicatedGpuName: dgpuName,
            PrimaryGpuName: primaryName,
            IsPersisted: false,
            GpuNamesByDeviceId: gpuNames);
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

    public static Dictionary<string, MetricSessionStats> BuildStatsDictionary(
        IEnumerable<HistorySamplePoint> points,
        string? integratedGpuName = null,
        string? dedicatedGpuName = null,
        string? primaryGpuName = null,
        IReadOnlyDictionary<string, string>? gpuNamesByDeviceId = null)
    {
        var list = points as IReadOnlyList<HistorySamplePoint> ?? points.ToList();
        var stats = new Dictionary<string, MetricSessionStats>(StringComparer.Ordinal)
        {
            ["cpu:temperature"] = ComputeStats("cpu:temperature", "°C", list.Select(p => (p.Timestamp, p.CpuTemperature)), "CPU"),
            ["cpu:utilization"] = ComputeStats("cpu:utilization", "%", list.Select(p => (p.Timestamp, p.CpuUtilization)), "CPU"),
            ["gpu:primary:temperature"] = ComputeStats("gpu:primary:temperature", "°C", list.Select(p => (p.Timestamp, p.PrimaryGpuTemperature)), primaryGpuName),
            ["gpu:primary:utilization"] = ComputeStats("gpu:primary:utilization", "%", list.Select(p => (p.Timestamp, p.PrimaryGpuUtilization)), primaryGpuName),
            ["gpu:integrated:temperature"] = ComputeStats("gpu:integrated:temperature", "°C", list.Select(p => (p.Timestamp, p.IntegratedGpuTemperature)), integratedGpuName),
            ["gpu:integrated:utilization"] = ComputeStats("gpu:integrated:utilization", "%", list.Select(p => (p.Timestamp, p.IntegratedGpuUtilization)), integratedGpuName),
            ["gpu:dedicated:temperature"] = ComputeStats("gpu:dedicated:temperature", "°C", list.Select(p => (p.Timestamp, p.DedicatedGpuTemperature)), dedicatedGpuName),
            ["gpu:dedicated:utilization"] = ComputeStats("gpu:dedicated:utilization", "%", list.Select(p => (p.Timestamp, p.DedicatedGpuUtilization)), dedicatedGpuName),
            ["memory:utilization"] = ComputeStats("memory:utilization", "%", list.Select(p => (p.Timestamp, p.MemoryUtilization)), "Memory")
        };

        // V-19: Independent per-adapter GPU statistics keyed by verified device identity.
        var deviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (gpuNamesByDeviceId is not null)
        {
            foreach (string id in gpuNamesByDeviceId.Keys)
            {
                if (!string.IsNullOrWhiteSpace(id)) deviceIds.Add(id);
            }
        }
        foreach (HistorySamplePoint p in list)
        {
            if (p.GpuTemperaturesByDeviceId is not null)
            {
                foreach (string id in p.GpuTemperaturesByDeviceId.Keys) deviceIds.Add(id);
            }
            if (p.GpuUtilizationsByDeviceId is not null)
            {
                foreach (string id in p.GpuUtilizationsByDeviceId.Keys) deviceIds.Add(id);
            }
        }

        foreach (string deviceId in deviceIds)
        {
            string? hwName = null;
            gpuNamesByDeviceId?.TryGetValue(deviceId, out hwName);

            string tempKey = GetGpuAdapterSensorKey(deviceId, "temperature");
            stats[tempKey] = ComputeStats(
                tempKey,
                "°C",
                list.Select(p => (p.Timestamp, p.GpuTemperaturesByDeviceId is not null && p.GpuTemperaturesByDeviceId.TryGetValue(deviceId, out double? v) ? v : (double?)null)),
                hwName,
                hardwareId: deviceId);

            string utilKey = GetGpuAdapterSensorKey(deviceId, "utilization");
            stats[utilKey] = ComputeStats(
                utilKey,
                "%",
                list.Select(p => (p.Timestamp, p.GpuUtilizationsByDeviceId is not null && p.GpuUtilizationsByDeviceId.TryGetValue(deviceId, out double? v) ? v : (double?)null)),
                hwName,
                hardwareId: deviceId);
        }

        return stats;
    }

    private static MetricSessionStats ComputeStats(
        string key,
        string unit,
        IEnumerable<(DateTimeOffset Timestamp, double? Value)> samples,
        string? hardwareName = null,
        string? hardwareId = null,
        bool isLegacyRoleAggregate = false)
    {
        double? current = null;
        double? lastKnown = null;
        DateTimeOffset? lastKnownTimestamp = null;
        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
        double sum = 0;
        int count = 0;

        foreach (var (ts, v) in samples)
        {
            if (v.HasValue && double.IsFinite(v.Value))
            {
                double val = v.Value;
                current = val;
                lastKnown = val;
                lastKnownTimestamp = ts;
                if (val < min) min = val;
                if (val > max) max = val;
                sum += val;
                count++;
            }
            else
            {
                // V-25: Current reflects strictly the latest sampling state; unavailable latest sample yields null Current
                // while preserving earlier valid historical statistics and LastKnownValue + LastKnownTimestampUtc.
                current = null;
            }
        }

        if (count == 0)
        {
            return new MetricSessionStats(key, unit, null, null, null, null, 0, hardwareName, hardwareId, isLegacyRoleAggregate, null, null);
        }

        return new MetricSessionStats(
            key,
            unit,
            current.HasValue ? Math.Round(current.Value, 2) : null,
            Math.Round(min, 2),
            Math.Round(sum / count, 2),
            Math.Round(max, 2),
            count,
            hardwareName,
            hardwareId,
            isLegacyRoleAggregate,
            lastKnown.HasValue ? Math.Round(lastKnown.Value, 2) : null,
            lastKnownTimestamp);
    }
}
