import type { AppLanguage, MetricAvailabilityState, TelemetryMetric, UnitSystem } from '../types/telemetry';
import type { BadgeTone } from '../components/StatusBadge';
import { translateMessage } from '../i18n/translations';

// Exact mathematical binary -> decimal conversion factors (never merely swap labels).
const KIB_TO_KB = 1024 / 1000; // 1.024
const MIB_TO_MB = (1024 * 1024) / 1_000_000; // 1.048576
const GIB_TO_GB = (1024 * 1024 * 1024) / 1_000_000_000; // 1.073741824
const TIB_TO_TB = (1024 * 1024 * 1024 * 1024) / 1_000_000_000_000; // 1.099511627776

let activeLanguage: AppLanguage = 'en';
let activeLocale: 'en-US' | 'it-IT' = 'en-US';
let activeUnitSystem: UnitSystem = 'binary';

export function setDisplayFormattingPreferences(language: AppLanguage, unitSystem: UnitSystem): void {
  activeLanguage = language === 'it' ? 'it' : 'en';
  activeLocale = activeLanguage === 'it' ? 'it-IT' : 'en-US';
  activeUnitSystem = unitSystem === 'decimal' ? 'decimal' : 'binary';
}

export function getDisplayFormattingPreferences(): {
  language: AppLanguage;
  locale: 'en-US' | 'it-IT';
  unitSystem: UnitSystem;
} {
  return {
    language: activeLanguage,
    locale: activeLocale,
    unitSystem: activeUnitSystem
  };
}

export function formatNumberLocale(
  value: number | null | undefined,
  decimals = 1,
  locale: string = activeLocale
): string {
  if (value === null || value === undefined || !Number.isFinite(value)) {
    return '--';
  }

  return new Intl.NumberFormat(locale, {
    minimumFractionDigits: decimals,
    maximumFractionDigits: decimals
  }).format(value);
}

/**
 * Converts a canonical persisted/telemetry binary metric value into the active display unit system
 * using exact base-1024 <-> base-1000 math.
 */
export function convertMetricForDisplay(
  value: number,
  unit: string,
  unitSystem: UnitSystem = activeUnitSystem
): { value: number; unit: string } {
  if (unitSystem !== 'decimal' || !unit) {
    return { value, unit };
  }

  switch (unit) {
    case 'KiB':
      return { value: value * KIB_TO_KB, unit: 'KB' };
    case 'MiB':
      return { value: value * MIB_TO_MB, unit: 'MB' };
    case 'GiB':
      return { value: value * GIB_TO_GB, unit: 'GB' };
    case 'TiB':
      return { value: value * TIB_TO_TB, unit: 'TB' };
    case 'KiB/s':
      return { value: value * KIB_TO_KB, unit: 'KB/s' };
    case 'MiB/s':
      return { value: value * MIB_TO_MB, unit: 'MB/s' };
    case 'GiB/s':
      return { value: value * GIB_TO_GB, unit: 'GB/s' };
    default:
      return { value, unit };
  }
}

export function availabilityLabel(
  state: MetricAvailabilityState,
  language: AppLanguage = activeLanguage
): string {
  return translateMessage(language, `avail.${state}`, undefined, state);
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

export function formatMetricNumber(
  metric: TelemetryMetric | null | undefined,
  decimals = 1,
  unitSystem: UnitSystem = activeUnitSystem,
  locale: string = activeLocale
): string {
  if (!metric || metric.availability !== 'Available' || metric.value === null || !Number.isFinite(metric.value)) {
    return '--';
  }

  const converted = convertMetricForDisplay(metric.value, metric.unit, unitSystem);
  return formatNumberLocale(converted.value, decimals, locale);
}

export function formatMetricWithUnit(
  metric: TelemetryMetric | null | undefined,
  decimals = 1,
  unitSystem: UnitSystem = activeUnitSystem,
  locale: string = activeLocale
): string {
  if (!metric || metric.availability !== 'Available' || metric.value === null || !Number.isFinite(metric.value)) {
    return '--';
  }

  const converted = convertMetricForDisplay(metric.value, metric.unit, unitSystem);
  const formatted = formatNumberLocale(converted.value, decimals, locale);
  return converted.unit ? `${formatted} ${converted.unit}` : formatted;
}

export function formatBytesDecimalExplicit(
  bytes: number | null | undefined,
  decimals = 1,
  locale: string = activeLocale
): string {
  if (bytes === null || bytes === undefined || !Number.isFinite(bytes) || bytes < 0) {
    return '--';
  }
  const gb = bytes / 1_000_000_000;
  if (gb >= 1000) {
    return `${formatNumberLocale(gb / 1000, 2, locale)} TB`;
  }
  return `${formatNumberLocale(gb, decimals, locale)} GB`;
}

export function formatBytesBinaryExplicit(
  bytes: number | null | undefined,
  decimals = 1,
  locale: string = activeLocale
): string {
  if (bytes === null || bytes === undefined || !Number.isFinite(bytes) || bytes < 0) {
    return '--';
  }
  const gib = bytes / (1024 * 1024 * 1024);
  if (gib >= 1024) {
    return `${formatNumberLocale(gib / 1024, 2, locale)} TiB`;
  }
  return `${formatNumberLocale(gib, decimals, locale)} GiB`;
}

export function formatBytesGiB(
  bytes: number | null | undefined,
  decimals = 1,
  unitSystem: UnitSystem = activeUnitSystem,
  locale: string = activeLocale
): string {
  if (unitSystem === 'decimal') {
    return formatBytesDecimalExplicit(bytes, decimals, locale);
  }
  return formatBytesBinaryExplicit(bytes, decimals, locale);
}

export function formatBytesDecimalGB(
  bytes: number | null | undefined,
  decimals = 1,
  locale: string = activeLocale
): string {
  return formatBytesDecimalExplicit(bytes, decimals, locale);
}

export function formatLinkSpeedBits(
  mbps: number | null | undefined,
  locale: string = activeLocale
): string {
  if (mbps === null || mbps === undefined || !Number.isFinite(mbps) || mbps <= 0) {
    return '--';
  }
  if (mbps >= 1000) {
    return `${formatNumberLocale(mbps / 1000, mbps % 1000 === 0 ? 0 : 1, locale)} Gbps`;
  }
  return `${formatNumberLocale(Math.round(mbps), 0, locale)} Mbps`;
}

export function formatBytesMiB(
  bytes: number | null | undefined,
  unitSystem: UnitSystem = activeUnitSystem,
  locale: string = activeLocale
): string {
  if (bytes === null || bytes === undefined || !Number.isFinite(bytes) || bytes < 0) {
    return '--';
  }

  if (unitSystem === 'decimal') {
    const mb = bytes / 1_000_000;
    if (mb >= 1000) {
      return `${formatNumberLocale(mb / 1000, 2, locale)} GB`;
    }
    return `${formatNumberLocale(mb, 1, locale)} MB`;
  }

  const mib = bytes / (1024 * 1024);
  if (mib >= 1024) {
    return `${formatNumberLocale(mib / 1024, 2, locale)} GiB`;
  }
  return `${formatNumberLocale(mib, 1, locale)} MiB`;
}

export function formatFrequency(mhz: number | null | undefined, locale: string = activeLocale): string {
  if (mhz === null || mhz === undefined || !Number.isFinite(mhz)) {
    return '--';
  }
  if (mhz >= 1000) {
    return `${formatNumberLocale(mhz / 1000, 2, locale)} GHz`;
  }
  return `${formatNumberLocale(Math.round(mhz), 0, locale)} MHz`;
}

export function formatNetworkRate(
  kibPerSec: number | null | undefined,
  unitSystem: UnitSystem = activeUnitSystem,
  locale: string = activeLocale
): string {
  if (kibPerSec === null || kibPerSec === undefined || !Number.isFinite(kibPerSec)) {
    return '--';
  }

  if (unitSystem === 'decimal') {
    const kbPerSec = kibPerSec * KIB_TO_KB;
    if (kbPerSec >= 1000) {
      return `${formatNumberLocale(kbPerSec / 1000, 2, locale)} MB/s`;
    }
    return `${formatNumberLocale(kbPerSec, 1, locale)} KB/s`;
  }

  if (kibPerSec >= 1024) {
    return `${formatNumberLocale(kibPerSec / 1024, 2, locale)} MiB/s`;
  }
  return `${formatNumberLocale(kibPerSec, 1, locale)} KiB/s`;
}

export function formatDurationSeconds(
  seconds: number | null | undefined,
  language: AppLanguage = activeLanguage
): string {
  if (seconds === null || seconds === undefined || !Number.isFinite(seconds) || seconds < 0) {
    return translateMessage(language, 'common.unavailable');
  }
  const totalSec = Math.floor(seconds);
  const days = Math.floor(totalSec / 86400);
  const hours = Math.floor((totalSec % 86400) / 3600);
  const mins = Math.floor((totalSec % 3600) / 60);

  const dLabel = language === 'it' ? 'g' : 'd';
  if (days > 0) {
    return `${days}${dLabel} ${hours}h ${mins}m`;
  }
  if (hours > 0) {
    return `${hours}h ${mins}m`;
  }
  return `${mins}m`;
}

export function formatTimestampTime(iso: string | null | undefined, locale: string = activeLocale): string {
  if (!iso) return '--:--:--';
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return '--:--:--';
  return date.toLocaleTimeString(locale, { hour12: false, hour: '2-digit', minute: '2-digit', second: '2-digit' });
}

export function formatTimestampDateTime(iso: string | null | undefined, locale: string = activeLocale): string {
  if (!iso) return '--';
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return '--';
  const datePart = date.toLocaleDateString(locale, { month: 'short', day: '2-digit' });
  const timePart = date.toLocaleTimeString(locale, { hour12: false, hour: '2-digit', minute: '2-digit' });
  return `${datePart} ${timePart}`;
}

export function formatBytesCompact(
  bytes: number | null | undefined,
  unitSystem: UnitSystem = activeUnitSystem,
  locale: string = activeLocale
): string {
  if (bytes === null || bytes === undefined || !Number.isFinite(bytes) || bytes < 0) {
    return '--';
  }

  if (unitSystem === 'decimal') {
    if (bytes < 1000) return `${Math.round(bytes)} B`;
    const kb = bytes / 1000;
    if (kb < 1000) return `${formatNumberLocale(kb, 1, locale)} KB`;
    const mb = kb / 1000;
    if (mb < 1000) return `${formatNumberLocale(mb, 2, locale)} MB`;
    const gb = mb / 1000;
    if (gb < 1000) return `${formatNumberLocale(gb, 2, locale)} GB`;
    return `${formatNumberLocale(gb / 1000, 2, locale)} TB`;
  }

  if (bytes < 1024) return `${Math.round(bytes)} B`;
  const kib = bytes / 1024;
  if (kib < 1024) return `${formatNumberLocale(kib, 1, locale)} KiB`;
  const mib = kib / 1024;
  if (mib < 1024) return `${formatNumberLocale(mib, 2, locale)} MiB`;
  const gib = mib / 1024;
  if (gib < 1024) return `${formatNumberLocale(gib, 2, locale)} GiB`;
  return `${formatNumberLocale(gib / 1024, 2, locale)} TiB`;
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
