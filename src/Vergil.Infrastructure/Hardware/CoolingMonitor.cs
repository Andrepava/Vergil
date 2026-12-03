using Vergil.Core.Privilege;
using Vergil.Core.Telemetry;

namespace Vergil.Infrastructure.Hardware;

/// <summary>
/// Read-only cooling telemetry from safe Windows ACPI thermal zones plus read-only elevated fan RPM
/// readings when Advanced Monitoring is explicitly enabled and supported.
/// Never performs fan curve control or hardware tuning.
/// </summary>
internal sealed class CoolingMonitor
{
    private const string ThermalZoneSource = "Windows Thermal Zone (ACPI)";

    public CoolingTelemetry Sample(
        DateTimeOffset timestamp,
        IReadOnlyList<(string ZoneName, double? TempC)> thermalZones,
        AdvancedSensorSnapshotPayload? advanced = null)
    {
        var fans = new List<CoolingSensorTelemetry>();
        if (advanced?.Fans is not null)
        {
            int idx = 0;
            foreach (var fan in advanced.Fans)
            {
                string deviceId = $"cooling:fan:{idx}";
                if (fan.IsMeasuredTachometer)
                {
                    var metric = TelemetryMetric.FromReading(
                        deviceId: deviceId,
                        sensorId: $"{deviceId}:rpm",
                        metricType: "FanSpeed",
                        rawValue: fan.Rpm,
                        unit: "RPM",
                        timestamp: timestamp,
                        dataSource: fan.DataSource,
                        minValid: 0,
                        maxValid: 20000);
                    fans.Add(new CoolingSensorTelemetry(fan.SensorName, fan.DeviceName, metric));
                }
                else
                {
                    // V-21: Win32_Fan.DesiredSpeed is a requested target speed, NOT a measured tachometer RPM.
                    // Represent measured RPM as Unsupported (never 0, never Available) and expose DesiredSpeed only as TargetSpeed.
                    var unavailableMeasuredRpm = TelemetryMetric.Unavailable(
                        deviceId: deviceId,
                        sensorId: $"{deviceId}:rpm",
                        metricType: "FanSpeed",
                        unit: "RPM",
                        timestamp: timestamp,
                        dataSource: fan.DataSource,
                        state: MetricAvailabilityState.Unsupported,
                        reason: "Measured tachometer RPM is unavailable; Windows WMI Win32_Fan.DesiredSpeed reports only a requested target speed.");

                    TelemetryMetric? targetSpeed = fan.DesiredSpeedRpm.HasValue
                        ? TelemetryMetric.FromReading(
                            deviceId: deviceId,
                            sensorId: $"{deviceId}:targetRpm",
                            metricType: "FanTargetSpeed",
                            rawValue: fan.DesiredSpeedRpm.Value,
                            unit: "RPM",
                            timestamp: timestamp,
                            dataSource: fan.DataSource,
                            minValid: 1,
                            maxValid: 20000,
                            missingState: MetricAvailabilityState.Unsupported,
                            missingReason: "Requested target fan speed is out of valid range.")
                        : null;

                    fans.Add(new CoolingSensorTelemetry(fan.SensorName, fan.DeviceName, unavailableMeasuredRpm, TargetSpeed: targetSpeed));
                }
                idx++;
            }
        }

        var thermals = new List<CoolingSensorTelemetry>();
        for (int i = 0; i < thermalZones.Count; i++)
        {
            var (zoneName, tempC) = thermalZones[i];
            var metric = TelemetryMetric.FromReading(
                deviceId: $"cooling:thermal:{i}",
                sensorId: $"cooling:thermal:{i}:temperature",
                metricType: "Temperature",
                rawValue: tempC,
                unit: "°C",
                timestamp: timestamp,
                dataSource: ThermalZoneSource,
                minValid: 1,
                maxValid: 130,
                missingState: MetricAvailabilityState.TemporarilyUnavailable,
                missingReason: "Thermal zone did not return a valid Kelvin reading.");
            thermals.Add(new CoolingSensorTelemetry(zoneName, "ACPI Thermal Zone", metric));
        }

        bool hasMeasuredFans = fans.Any(f => f.Metric.Availability == MetricAvailabilityState.Available);
        bool hasDesiredSpeedOnly = !hasMeasuredFans && fans.Any(f => f.TargetSpeed?.Availability == MetricAvailabilityState.Available);

        string limitationNote = hasMeasuredFans
            ? "Read-only measured fan tachometer RPM sensors reported via Advanced Monitoring. Fan control and curve tuning are permanently disabled."
            : hasDesiredSpeedOnly
                ? "Measured tachometer RPM sensors are not exposed; Windows WMI Win32_Fan reports only requested target speeds (DesiredSpeed), which are excluded from measured RPM telemetry."
                : (advanced is null
                    ? "Motherboard fan RPM sensors are not exposed by Windows user-mode APIs. Supported GPU fan RPM sensors require Advanced Monitoring with active GPU polling; motherboard Super I/O and Embedded Controller fans require kernel drivers that VERGIL does not install."
                    : "Advanced Monitoring is active, but no measured fan tachometer RPM sensors were exposed by supported vendor APIs (NVML/ADL2). Motherboard Super I/O and Embedded Controller fan sensors require kernel drivers that VERGIL intentionally does not install.");

        return new CoolingTelemetry(
            Fans: fans,
            ThermalSensors: thermals,
            LimitationNote: limitationNote);
    }
}
