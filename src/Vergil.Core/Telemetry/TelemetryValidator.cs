namespace Vergil.Core.Telemetry;

/// <summary>
/// Metric-specific and source-specific telemetry validation rules.
/// Never globally rejects zero values (0% CPU utilization, 0 KB/s network, 0 MiB/s disk, 0 RPM fan stop
/// are valid), while strictly rejecting physically invalid or unverified thermal and package-power readings
/// such as 0.0 °C or 0.0 W emitted when low-level sensor access is unavailable.
/// </summary>
public static class TelemetryValidator
{
    public const double MinValidCpuTemperatureC = 1.0;
    public const double MaxValidCpuTemperatureC = 130.0;
    public const double MinValidCpuPackagePowerW = 0.05;
    public const double MaxValidCpuPackagePowerW = 1000.0;

    /// <summary>
    /// Validates a CPU package temperature reading against both source provenance and plausible operating bounds.
    /// Rejects ACPI thermal zone fallbacks (which do not represent verified CPU package temperature),
    /// non-finite readings, and 0.0 °C / sub-1 °C zero-fill artifacts.
    /// </summary>
    public static TelemetryMetric ValidateCpuTemperature(
        string deviceId,
        string sensorId,
        double? rawTempC,
        DateTimeOffset timestamp,
        string? dataSource,
        bool isVerifiedCpuThermalSource,
        MetricAvailabilityState unavailableState = MetricAvailabilityState.AccessDenied,
        string? unavailableReason = null)
    {
        string safeSource = string.IsNullOrWhiteSpace(dataSource) ? "CPU Thermal Sensor" : dataSource;

        if (!isVerifiedCpuThermalSource || IsUnrelatedThermalZoneSource(safeSource))
        {
            return TelemetryMetric.Unavailable(
                deviceId,
                sensorId,
                "Temperature",
                "°C",
                timestamp,
                safeSource,
                unavailableState,
                unavailableReason ?? "Verified CPU package thermal sensor is unavailable under standard user privileges.");
        }

        if (!rawTempC.HasValue)
        {
            return TelemetryMetric.Unavailable(
                deviceId,
                sensorId,
                "Temperature",
                "°C",
                timestamp,
                safeSource,
                unavailableState,
                unavailableReason ?? "CPU package temperature sensor returned no reading.");
        }

        double val = rawTempC.Value;
        if (!double.IsFinite(val))
        {
            return TelemetryMetric.Unavailable(
                deviceId,
                sensorId,
                "Temperature",
                "°C",
                timestamp,
                safeSource,
                MetricAvailabilityState.Error,
                "Rejected non-finite CPU temperature reading.");
        }

        if (val < MinValidCpuTemperatureC || val > MaxValidCpuTemperatureC)
        {
            return TelemetryMetric.Unavailable(
                deviceId,
                sensorId,
                "Temperature",
                "°C",
                timestamp,
                safeSource,
                unavailableState,
                unavailableReason ?? $"Rejected implausible CPU temperature reading ({val:F1} °C); low-level sensor access may be unavailable.");
        }

        return new TelemetryMetric(
            deviceId,
            sensorId,
            "Temperature",
            Math.Round(val, 2),
            "°C",
            timestamp,
            safeSource,
            MetricAvailabilityState.Available,
            null);
    }

    /// <summary>
    /// Validates a CPU package power reading against both source provenance and active operating bounds.
    /// Rejects 0.0 W zero-fill artifacts from unavailable RAPL/SMU counters because an active CPU executing
    /// Windows cannot draw 0.0 W.
    /// </summary>
    public static TelemetryMetric ValidateCpuPackagePower(
        string deviceId,
        string sensorId,
        double? rawPowerW,
        DateTimeOffset timestamp,
        string? dataSource,
        bool isVerifiedCpuPowerSource,
        MetricAvailabilityState unavailableState = MetricAvailabilityState.AccessDenied,
        string? unavailableReason = null)
    {
        string safeSource = string.IsNullOrWhiteSpace(dataSource) ? "CPU RAPL MSR" : dataSource;

        if (!isVerifiedCpuPowerSource)
        {
            return TelemetryMetric.Unavailable(
                deviceId,
                sensorId,
                "Power",
                "W",
                timestamp,
                safeSource,
                unavailableState,
                unavailableReason ?? "CPU package power (RAPL MSR) requires kernel-level access unavailable under standard user privileges.");
        }

        if (!rawPowerW.HasValue)
        {
            return TelemetryMetric.Unavailable(
                deviceId,
                sensorId,
                "Power",
                "W",
                timestamp,
                safeSource,
                unavailableState,
                unavailableReason ?? "CPU package power sensor returned no reading.");
        }

        double val = rawPowerW.Value;
        if (!double.IsFinite(val))
        {
            return TelemetryMetric.Unavailable(
                deviceId,
                sensorId,
                "Power",
                "W",
                timestamp,
                safeSource,
                MetricAvailabilityState.Error,
                "Rejected non-finite CPU package power reading.");
        }

        if (val < MinValidCpuPackagePowerW || val > MaxValidCpuPackagePowerW)
        {
            return TelemetryMetric.Unavailable(
                deviceId,
                sensorId,
                "Power",
                "W",
                timestamp,
                safeSource,
                unavailableState,
                unavailableReason ?? $"Rejected implausible CPU package power reading ({val:F2} W); low-level RAPL/SMU access may be unavailable.");
        }

        return new TelemetryMetric(
            deviceId,
            sensorId,
            "Power",
            Math.Round(val, 2),
            "W",
            timestamp,
            safeSource,
            MetricAvailabilityState.Available,
            null);
    }

    /// <summary>
    /// Returns true if a data source string represents a generic Windows ACPI thermal zone
    /// rather than a verified CPU package sensor.
    /// </summary>
    public static bool IsUnrelatedThermalZoneSource(string? dataSource)
    {
        if (string.IsNullOrWhiteSpace(dataSource))
        {
            return false;
        }

        return dataSource.Contains("Thermal Zone", StringComparison.OrdinalIgnoreCase)
            || dataSource.Contains("ACPI", StringComparison.OrdinalIgnoreCase)
            || dataSource.Contains("\\_TZ", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validates whether a recorded temperature value is plausible for inclusion in session history statistics.
    /// </summary>
    public static bool IsPlausibleOperatingTemperatureC(double value) =>
        double.IsFinite(value) && value >= MinValidCpuTemperatureC && value <= MaxValidCpuTemperatureC;
}
