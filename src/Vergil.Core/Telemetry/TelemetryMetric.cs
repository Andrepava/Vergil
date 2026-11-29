namespace Vergil.Core.Telemetry;

/// <summary>
/// Explicit sensor and metric availability states. Missing readings must never be substituted with zero.
/// </summary>
public enum MetricAvailabilityState
{
    Available,
    Unsupported,
    AccessDenied,
    TemporarilyUnavailable,
    Stale,
    Error
}

/// <summary>
/// Represents a single strongly typed hardware telemetry measurement with provenance and availability metadata.
/// </summary>
public sealed record TelemetryMetric(
    string DeviceId,
    string SensorId,
    string MetricType,
    double? Value,
    string Unit,
    DateTimeOffset Timestamp,
    string DataSource,
    MetricAvailabilityState Availability,
    string? Reason = null)
{
    /// <summary>
    /// Creates a validated metric from a raw reading, rejecting null or non-finite values without substituting zero.
    /// </summary>
    public static TelemetryMetric FromReading(
        string deviceId,
        string sensorId,
        string metricType,
        double? rawValue,
        string unit,
        DateTimeOffset timestamp,
        string dataSource,
        double? minValid = null,
        double? maxValid = null,
        MetricAvailabilityState missingState = MetricAvailabilityState.TemporarilyUnavailable,
        string? missingReason = null)
    {
        if (!rawValue.HasValue)
        {
            return new TelemetryMetric(
                deviceId,
                sensorId,
                metricType,
                null,
                unit,
                timestamp,
                dataSource,
                missingState,
                missingReason);
        }

        double value = rawValue.Value;
        if (!double.IsFinite(value))
        {
            return new TelemetryMetric(
                deviceId,
                sensorId,
                metricType,
                null,
                unit,
                timestamp,
                dataSource,
                MetricAvailabilityState.Error,
                "Rejected non-finite sensor reading.");
        }

        if ((minValid.HasValue && value < minValid.Value) || (maxValid.HasValue && value > maxValid.Value))
        {
            return new TelemetryMetric(
                deviceId,
                sensorId,
                metricType,
                null,
                unit,
                timestamp,
                dataSource,
                MetricAvailabilityState.Error,
                "Rejected out-of-range sensor reading.");
        }

        return new TelemetryMetric(
            deviceId,
            sensorId,
            metricType,
            Math.Round(value, 2),
            unit,
            timestamp,
            dataSource,
            MetricAvailabilityState.Available,
            null);
    }

    public static TelemetryMetric Unavailable(
        string deviceId,
        string sensorId,
        string metricType,
        string unit,
        DateTimeOffset timestamp,
        string dataSource,
        MetricAvailabilityState state,
        string? reason = null)
    {
        MetricAvailabilityState normalizedState = state == MetricAvailabilityState.Available
            ? MetricAvailabilityState.TemporarilyUnavailable
            : state;

        return new TelemetryMetric(
            deviceId,
            sensorId,
            metricType,
            null,
            unit,
            timestamp,
            dataSource,
            normalizedState,
            reason);
    }

    public TelemetryMetric AsStale(string reason = "Measurement has exceeded freshness window.") =>
        this with
        {
            Availability = MetricAvailabilityState.Stale,
            Reason = reason
        };
}
