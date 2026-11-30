import type { MetricAvailabilityState, TelemetryMetric } from '../types/telemetry';
import type { BadgeTone } from '../components/StatusBadge';

export function availabilityLabel(state: MetricAvailabilityState): string {
  switch (state) {
    case 'Available':
      return 'Available';
    case 'Unsupported':
      return 'Unsupported';
    case 'AccessDenied':
      return 'Access denied';
    case 'TemporarilyUnavailable':
      return 'Unavailable';
    case 'Stale':
      return 'Stale';
    case 'Error':
      return 'Sensor error';
  }
}

export function availabilityTone(state: MetricAvailabilityState): BadgeTone {
  switch (state) {
    case 'Available':
      return 'normal';
    case 'AccessDenied':
    case 'Stale':
    case 'Error':
      return 'warning';
    case 'Unsupported':
    case 'TemporarilyUnavailable':
    default:
      return 'neutral';
  }
}

export function formatMetricNumber(metric: TelemetryMetric | null | undefined, decimals = 1): string {
  if (!metric || metric.availability !== 'Available' || metric.value === null || !Number.isFinite(metric.value)) {
    return '--';
  }

  return decimals === 0 ? Math.round(metric.value).toString() : metric.value.toFixed(decimals);
}

export function formatMetricWithUnit(metric: TelemetryMetric | null | undefined, decimals = 1): string {
  if (!metric || metric.availability !== 'Available' || metric.value === null || !Number.isFinite(metric.value)) {
    return '--';
  }

  const formatted = decimals === 0 ? Math.round(metric.value).toString() : metric.value.toFixed(decimals);
  return metric.unit ? `${formatted} ${metric.unit}` : formatted;
}

export function formatBytesGiB(bytes: number | null | undefined, decimals = 1): string {
  if (bytes === null || bytes === undefined || !Number.isFinite(bytes) || bytes < 0) {
    return '--';
  }
  const gib = bytes / (1024 * 1024 * 1024);
  return `${gib.toFixed(decimals)} GiB`;
}

export function formatBytesDecimalGB(bytes: number | null | undefined, decimals = 1): string {
  if (bytes === null || bytes === undefined || !Number.isFinite(bytes) || bytes < 0) {
    return '--';
  }
  const gb = bytes / 1_000_000_000;
  if (gb >= 1000) {
    return `${(gb / 1000).toFixed(2)} TB`;
  }
  return `${gb.toFixed(decimals)} GB`;
}

export function formatBytesMiB(bytes: number | null | undefined): string {
  if (bytes === null || bytes === undefined || !Number.isFinite(bytes) || bytes < 0) {
    return '--';
  }
  const mib = bytes / (1024 * 1024);
  if (mib >= 1024) {
    return `${(mib / 1024).toFixed(2)} GiB`;
  }
  return `${mib.toFixed(1)} MiB`;
}

export function formatFrequency(mhz: number | null | undefined): string {
  if (mhz === null || mhz === undefined || !Number.isFinite(mhz)) {
    return '--';
  }
  if (mhz >= 1000) {
    return `${(mhz / 1000).toFixed(2)} GHz`;
  }
  return `${Math.round(mhz)} MHz`;
}

export function formatNetworkRate(kibPerSec: number | null | undefined): string {
  if (kibPerSec === null || kibPerSec === undefined || !Number.isFinite(kibPerSec)) {
    return '--';
  }
  if (kibPerSec >= 1024) {
    return `${(kibPerSec / 1024).toFixed(2)} MiB/s`;
  }
  return `${kibPerSec.toFixed(1)} KiB/s`;
}

export function formatDurationSeconds(seconds: number | null | undefined): string {
  if (seconds === null || seconds === undefined || !Number.isFinite(seconds) || seconds < 0) {
    return 'Unavailable';
  }
  const totalSec = Math.floor(seconds);
  const days = Math.floor(totalSec / 86400);
  const hours = Math.floor((totalSec % 86400) / 3600);
  const mins = Math.floor((totalSec % 3600) / 60);

  if (days > 0) {
    return `${days}d ${hours}h ${mins}m`;
  }
  if (hours > 0) {
    return `${hours}h ${mins}m`;
  }
  return `${mins}m`;
}

export function formatTimestampTime(iso: string | null | undefined): string {
  if (!iso) return '--:--:--';
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return '--:--:--';
  return date.toLocaleTimeString([], { hour12: false, hour: '2-digit', minute: '2-digit', second: '2-digit' });
}

export function formatTimestampDateTime(iso: string | null | undefined): string {
  if (!iso) return '--';
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return '--';
  const datePart = date.toLocaleDateString([], { month: 'short', day: '2-digit' });
  const timePart = date.toLocaleTimeString([], { hour12: false, hour: '2-digit', minute: '2-digit' });
  return `${datePart} ${timePart}`;
}

export function formatBytesCompact(bytes: number | null | undefined): string {
  if (bytes === null || bytes === undefined || !Number.isFinite(bytes) || bytes < 0) {
    return '--';
  }
  if (bytes < 1024) return `${Math.round(bytes)} B`;
  const kib = bytes / 1024;
  if (kib < 1024) return `${kib.toFixed(1)} KiB`;
  const mib = kib / 1024;
  if (mib < 1024) return `${mib.toFixed(2)} MiB`;
  return `${(mib / 1024).toFixed(2)} GiB`;
}

/**
 * Concise card-level provenance label that avoids horizontal clipping; full API provenance
 * remains accessible in tooltips and collapsible Advanced Details panels.
 */
export function shortDataSource(source: string | null | undefined): string {
  if (!source) return '';
  if (source.includes('NtQuerySystemInformation')) return 'Windows Kernel';
  if (source.includes('CallNtPowerInformation')) return 'Windows Power API';
  if (source.includes('GlobalMemoryStatusEx')) return 'Windows Memory API';
  if (source.includes('GPU Engine')) return 'Windows PDH (GPU)';
  if (source.includes('GPU Adapter Memory')) return 'Windows PDH (Memory)';
  if (source.includes('PhysicalDisk')) return 'Windows PDH (Disk)';
  if (source.includes('DriveInfo')) return 'Windows DriveInfo';
  if (source.includes('MSFT_StorageReliabilityCounter')) return 'Windows Storage WMI';
  if (source.includes('MSFT_PhysicalDisk')) return 'Windows Storage WMI';
  if (source.includes('GetSystemPowerStatus')) return 'Windows Power API';
  if (source.includes('Battery Class Driver')) return 'Windows Battery API';
  if (source.includes('NetworkInterface')) return 'Windows Network API';
  if (source.includes('Thermal Zone')) return 'ACPI Thermal Zone';
  return source;
}
