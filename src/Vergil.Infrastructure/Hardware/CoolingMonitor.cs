using Vergil.Core.Telemetry;

namespace Vergil.Infrastructure.Hardware;

/// <summary>
/// Read-only cooling telemetry from safe standard-user sources (Windows ACPI thermal zones).
/// Does not probe motherboard Super I/O or embedded controllers, does not use kernel drivers,
/// and does not infer airflow or cooling health.
/// </summary>
internal sealed class CoolingMonitor
{
    private const string ThermalZoneSource = "Windows Thermal Zone (ACPI)";

    public CoolingTelemetry Sample(
        DateTimeOffset timestamp,
        IReadOnlyList<(string ZoneName, double? TempC)> thermalZones)
    {
        var fans = Array.Empty<CoolingSensorTelemetry>();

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

        const string limitationNote =
            "Fan RPM sensors require motherboard Super I/O or embedded controller access, which is disabled under VERGIL's standard-user read-only guardrails.";

        return new CoolingTelemetry(
            Fans: fans,
            ThermalSensors: thermals,
            LimitationNote: limitationNote);
    }
}
