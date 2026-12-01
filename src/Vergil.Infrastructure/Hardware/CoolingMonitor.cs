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
                var metric = TelemetryMetric.FromReading(
                    deviceId: $"cooling:fan:{idx}",
                    sensorId: $"cooling:fan:{idx}:rpm",
                    metricType: "FanSpeed",
                    rawValue: fan.Rpm,
                    unit: "RPM",
                    timestamp: timestamp,
                    dataSource: fan.DataSource,
                    minValid: 0,
                    maxValid: 20000);
                fans.Add(new CoolingSensorTelemetry(fan.SensorName, fan.DeviceName, metric));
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

        string limitationNote = fans.Count > 0
            ? "Read-only fan RPM sensors reported via Advanced Monitoring. Fan control and curve tuning are permanently disabled."
            : (advanced is null
                ? "Motherboard fan RPM sensors are not exposed by Windows user-mode APIs. Supported GPU fan RPM sensors require Advanced Monitoring with active GPU polling; motherboard Super I/O and Embedded Controller fans require kernel drivers that VERGIL does not install."
                : "Advanced Monitoring is active, but no fan RPM sensors were exposed by supported vendor APIs (NVML/ADL2). Motherboard Super I/O and Embedded Controller fan sensors require kernel drivers that VERGIL intentionally does not install.");

        return new CoolingTelemetry(
            Fans: fans,
            ThermalSensors: thermals,
            LimitationNote: limitationNote);
    }
}
