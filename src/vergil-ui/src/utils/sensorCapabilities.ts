import type { BatteryDeviceTelemetry, CoolingTelemetry, CpuTelemetry, GpuTelemetry, PhysicalDriveTelemetry, TelemetryMetric } from '../types/telemetry';

/**
 * Capability-aware hardware rendering rules.
 *
 * Strictly distinguishes permanently unsupported sensors (`availability === 'Unsupported'`)
 * from temporarily unavailable, sleeping (D3), stale, permission-restricted (`AccessDenied`),
 * or disabled sensors — NEVER hiding supported sensors merely because they currently lack a reading.
 */
export function isMetricPermanentlyUnsupported(metric: TelemetryMetric | null | undefined): boolean {
  return metric !== null && metric !== undefined && metric.availability === 'Unsupported';
}

export function shouldShowMetricCard(metric: TelemetryMetric | null | undefined): boolean {
  return !isMetricPermanentlyUnsupported(metric);
}

export function shouldShowTemperatureChart(
  sensorMetric: TelemetryMetric | null | undefined,
  hasHistoricalPoints: boolean
): boolean {
  if (hasHistoricalPoints) {
    return true;
  }
  return !isMetricPermanentlyUnsupported(sensorMetric);
}

export function adaptiveGridClass(visibleCardCount: number): string {
  if (visibleCardCount <= 1) return 'vergil-grid-1';
  if (visibleCardCount === 2) return 'vergil-grid-2';
  if (visibleCardCount === 3) return 'vergil-grid-3';
  return 'vergil-grid-4';
}

export interface UnsupportedSensorEntry {
  key: string;
  labelKey: string;
  metric: TelemetryMetric;
}

export function getCpuCapabilitySummary(cpu: CpuTelemetry, hasTempHistory: boolean) {
  const showTemperatureCard = shouldShowMetricCard(cpu.temperature);
  const showPackagePowerCard = shouldShowMetricCard(cpu.packagePower);
  const showTemperatureChart = shouldShowTemperatureChart(cpu.temperature, hasTempHistory);
  const showThrottlingBadge = !isMetricPermanentlyUnsupported(cpu.thermalThrottling);

  const unsupportedSensors: UnsupportedSensorEntry[] = [];
  if (!showTemperatureCard) {
    unsupportedSensors.push({ key: 'cpuTemp', labelKey: 'hw.cpu.tempLabel', metric: cpu.temperature });
  }
  if (!showPackagePowerCard) {
    unsupportedSensors.push({ key: 'cpuPower', labelKey: 'hw.cpu.powerLabel', metric: cpu.packagePower });
  }
  if (!showThrottlingBadge) {
    unsupportedSensors.push({ key: 'cpuThrottle', labelKey: 'hw.cpu.throttlingName', metric: cpu.thermalThrottling });
  }

  // Utilization and Frequency cards are always preserved
  const visiblePrimaryCardCount = 2 + (showTemperatureCard ? 1 : 0) + (showPackagePowerCard ? 1 : 0);

  return {
    showTemperatureCard,
    showPackagePowerCard,
    showTemperatureChart,
    showThrottlingBadge,
    visiblePrimaryCardCount,
    unsupportedSensors
  };
}

export function getGpuCapabilitySummary(gpu: GpuTelemetry, hasAdapterTempHistory: boolean) {
  const showTemperatureCard = shouldShowMetricCard(gpu.temperature);
  const showCoreClockCard = shouldShowMetricCard(gpu.coreFrequency);
  const showTemperatureChart = shouldShowTemperatureChart(gpu.temperature, hasAdapterTempHistory);

  const showHotspotCard = shouldShowMetricCard(gpu.hotspotTemperature);
  const showMemoryClockCard = shouldShowMetricCard(gpu.memoryFrequency);
  const showPowerCard = shouldShowMetricCard(gpu.power);
  const showFanSpeedCard = shouldShowMetricCard(gpu.fanSpeed);

  const visibleExtendedCount =
    (showHotspotCard ? 1 : 0) +
    (showMemoryClockCard ? 1 : 0) +
    (showPowerCard ? 1 : 0) +
    (showFanSpeedCard ? 1 : 0);

  const unsupportedSensors: UnsupportedSensorEntry[] = [];
  if (!showTemperatureCard) {
    unsupportedSensors.push({ key: 'gpuTemp', labelKey: 'hw.gpu.tempLabel', metric: gpu.temperature });
  }
  if (!showCoreClockCard) {
    unsupportedSensors.push({ key: 'gpuCoreClock', labelKey: 'hw.gpu.coreClockLabel', metric: gpu.coreFrequency });
  }
  if (!showHotspotCard) {
    unsupportedSensors.push({ key: 'gpuHotspot', labelKey: 'hw.gpu.hotspot', metric: gpu.hotspotTemperature });
  }
  if (!showMemoryClockCard) {
    unsupportedSensors.push({ key: 'gpuMemClock', labelKey: 'hw.gpu.memClock', metric: gpu.memoryFrequency });
  }
  if (!showPowerCard) {
    unsupportedSensors.push({ key: 'gpuPower', labelKey: 'hw.gpu.power', metric: gpu.power });
  }
  if (!showFanSpeedCard) {
    unsupportedSensors.push({ key: 'gpuFan', labelKey: 'hw.gpu.fanSpeed', metric: gpu.fanSpeed });
  }

  // Working utilization and VRAM/memory cards are always preserved
  const visiblePrimaryCardCount = 2 + (showTemperatureCard ? 1 : 0) + (showCoreClockCard ? 1 : 0);

  return {
    showTemperatureCard,
    showCoreClockCard,
    showTemperatureChart,
    showHotspotCard,
    showMemoryClockCard,
    showPowerCard,
    showFanSpeedCard,
    showExtendedPanel: visibleExtendedCount > 0,
    visiblePrimaryCardCount,
    visibleExtendedCount,
    unsupportedSensors
  };
}

export function getCoolingCapabilitySummary(cooling: CoolingTelemetry) {
  const supportedFans = cooling.fans.filter((fan) => !isMetricPermanentlyUnsupported(fan.metric));
  const unsupportedFans = cooling.fans.filter((fan) => isMetricPermanentlyUnsupported(fan.metric));

  return {
    showFanPanel: supportedFans.length > 0,
    supportedFans,
    unsupportedFans
  };
}

export function storageEvidence(drive: Pick<PhysicalDriveTelemetry, 'windowsHealthStatus' | 'nvmeHealth' | 'isNvme'>) {
  return {
    windowsStatus: drive.windowsHealthStatus ?? null,
    controllerStatus: drive.nvmeHealth ? (drive.nvmeHealth.isPartialCoverage ? 'partial' : 'available')
      : drive.isNvme ? 'unavailable' : null
  } as const;
}

export function batteryPackStatusLabel(pack: Pick<BatteryDeviceTelemetry, 'observationFailed' | 'chargeState'>) {
  if (pack.observationFailed) return 'common.unavailable';
  switch (pack.chargeState) {
    case 'Charging': return 'hw.power.packCharging';
    case 'Discharging': return 'hw.power.packDischarging';
    case 'Idle': return 'hw.power.packIdle';
    default: return 'common.unknown';
  }
}
