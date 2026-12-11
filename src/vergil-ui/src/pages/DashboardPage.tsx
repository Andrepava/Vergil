import {
  Activity,
  BatteryCharging,
  Cpu,
  HardDrive,
  List,
  MemoryStick,
  Monitor,
  Wrench
} from 'lucide-react';
import type { NavigationSectionId } from '../types/vergil';
import type {
  ActivityEventRecord,
  HistoryRange,
  HistorySamplePoint,
  MetricSessionStats,
  MonitoringModeStatus,
  TelemetrySnapshotEnvelope
} from '../types/telemetry';
import { PageHeader } from '../components/PageHeader';
import { TelemetryMetricCard } from '../components/TelemetryMetricCard';
import { TemperatureHistoryChart } from '../components/TemperatureHistoryChart';
import { StatusBadge } from '../components/StatusBadge';
import { useI18n } from '../i18n/I18nContext';
import { localizeActivityEvent } from '../i18n/eventLocalizer';
import { shouldShowTemperatureChart } from '../utils/sensorCapabilities';
import { resolveRangeMetricStats } from '../utils/historyRequestController';
import {
  formatDurationSeconds,
  formatFrequency,
  formatMetricNumber,
  formatMetricWithUnit,
  formatNumberLocale,
  formatTimestampDateTime,
  formatTimestampTime
} from '../utils/formatters';

interface DashboardPageProps {
  onNavigate: (section: NavigationSectionId, hardwareTab?: string) => void;
  snapshot: TelemetrySnapshotEnvelope | null;
  modeStatus: MonitoringModeStatus | null;
  hostAvailable: boolean;
  selectedRange: HistoryRange;
  onSelectRange: (range: HistoryRange) => void;
  historyPoints: HistorySamplePoint[];
  isRangeAvailable: boolean;
  rangeUnavailableReason?: string | null;
  rangeStats: Record<string, MetricSessionStats>;
  historyIntegratedGpuName?: string | null;
  historyDedicatedGpuName?: string | null;
  recentEvents: ActivityEventRecord[];
}

export function DashboardPage({
  onNavigate,
  snapshot,
  modeStatus,
  hostAvailable,
  selectedRange,
  onSelectRange,
  historyPoints,
  isRangeAvailable,
  rangeUnavailableReason,
  rangeStats,
  historyIntegratedGpuName,
  historyDedicatedGpuName,
  recentEvents
}: DashboardPageProps) {
  const { t, language, locale, unitSystem } = useI18n();
  const isAdvancedMode = modeStatus?.activeMode === 'Advanced';

  const integratedGpu = snapshot?.gpus.find((g) => g.adapterKind === 'Integrated') ?? null;
  const dedicatedGpu = snapshot?.gpus.find((g) => g.adapterKind === 'Dedicated') ?? null;
  // Always display the exact GPU whose live temperature/utilization metric is shown on the card.
  const featuredGpu =
    snapshot?.gpus.find((g) => g.temperature.availability === 'Available') ??
    dedicatedGpu ??
    integratedGpu ??
    snapshot?.gpus[0] ??
    null;

  const primaryVolume = snapshot?.storage.logicalVolumes[0] ?? null;
  const battery = snapshot?.battery ?? null;

  const cpuTempStats = resolveRangeMetricStats(rangeStats, 'cpu:temperature', isRangeAvailable);
  const igpuTempStats = resolveRangeMetricStats(rangeStats, 'gpu:integrated:temperature', isRangeAvailable);
  const dgpuTempStats = resolveRangeMetricStats(rangeStats, 'gpu:dedicated:temperature', isRangeAvailable);

  const hasCpuTemp = isRangeAvailable && historyPoints.some((p) => p.cpuTemperature !== null);
  const hasDgpuTemp = isRangeAvailable && historyPoints.some((p) => (p.dedicatedGpuTemperature ?? null) !== null);
  const hasIgpuTemp = isRangeAvailable && historyPoints.some((p) => (p.integratedGpuTemperature ?? null) !== null);

  const igpuName = integratedGpu?.name ?? historyIntegratedGpuName ?? igpuTempStats?.hardwareName ?? t('hw.gpu.kindIntegrated');
  const dgpuName = dedicatedGpu?.name ?? historyDedicatedGpuName ?? dgpuTempStats?.hardwareName ?? t('hw.gpu.kindDedicated');

  const primaryTempStats = hasCpuTemp
    ? cpuTempStats
    : hasDgpuTemp
      ? dgpuTempStats
      : hasIgpuTemp
        ? igpuTempStats
        : cpuTempStats ?? dgpuTempStats ?? igpuTempStats;

  const primaryTempStatsLabel = hasCpuTemp
    ? snapshot?.inventory.cpu.name ?? 'CPU'
    : hasDgpuTemp
      ? `dGPU (${dgpuName})`
      : hasIgpuTemp
        ? `iGPU (${igpuName})`
        : undefined;

  const cpuTempSupported = shouldShowTemperatureChart(snapshot?.cpu.temperature, hasCpuTemp);
  const igpuTempSupported = Boolean(integratedGpu || hasIgpuTemp) && shouldShowTemperatureChart(integratedGpu?.temperature, hasIgpuTemp);
  const dgpuTempSupported = Boolean(dedicatedGpu || hasDgpuTemp) && shouldShowTemperatureChart(dedicatedGpu?.temperature, hasDgpuTemp);

  const chartSeries = [
    ...(cpuTempSupported
      ? [
          {
            key: 'cpuTemp',
            label: snapshot?.cpu.primaryTemperatureSource
              ? `CPU (${snapshot.cpu.primaryTemperatureSource})`
              : 'CPU',
            color: '#58A6FF',
            accessor: (p: HistorySamplePoint) => p.cpuTemperature
          }
        ]
      : []),
    ...(igpuTempSupported
      ? [
          {
            key: 'igpuTemp',
            label: `iGPU (${igpuName})`,
            color: '#3FB950',
            accessor: (p: HistorySamplePoint) => p.integratedGpuTemperature ?? null
          }
        ]
      : []),
    ...(dgpuTempSupported
      ? [
          {
            key: 'dgpuTemp',
            label: `dGPU (${dgpuName})`,
            color: '#D29922',
            accessor: (p: HistorySamplePoint) => p.dedicatedGpuTemperature ?? null
          }
        ]
      : [])
  ];
  const showDashboardTempChart = !snapshot || chartSeries.length > 0;

  // Derive GPU acquisition mode strictly from actual per-adapter telemetry & active vendor polling state.
  const anyActiveVendorGpu = Boolean(snapshot?.gpus.some((g) => !g.passiveMonitoringOnly));
  const isHybridHardware = Boolean(snapshot?.inventory.isHybridGpuSystem);
  const showGpuStatusBanner = isHybridHardware || anyActiveVendorGpu;

  const tempEmptyReason = (() => {
    if (!snapshot) {
      return hostAvailable
        ? t('dashboard.tempEmptyWaiting')
        : t('dashboard.tempEmptyNoHost');
    }
    return isAdvancedMode ? t('dashboard.tempEmptyAdvanced') : t('dashboard.tempEmptyStandard');
  })();

  const powerBadgeLabel = (() => {
    if (!snapshot) return `${t('hardware.tab.battery')}: ${t('common.unavailable')}`;
    if (battery?.presenceUnknown) return t('hw.power.presenceUnknown');
    if (battery?.hasBattery) {
      const pct =
        battery.chargePercent.availability === 'Available' && battery.chargePercent.value !== null
          ? `${formatNumberLocale(Math.round(battery.chargePercent.value), 0, locale)}%`
          : '--';
      const source =
        battery.acAdapterStatus === 'Connected'
          ? t('dashboard.powerSourceAc')
          : t('dashboard.powerSourceBattery');
      return t('dashboard.powerBadgeBattery', { pct, source });
    }
    const acStatus =
      battery?.acAdapterStatus === 'Connected'
        ? t('hw.power.acConnected')
        : battery?.acAdapterStatus === 'Disconnected'
          ? t('hw.power.onBattery')
          : t('common.unknown');
    return t('dashboard.powerBadgeAc', { status: acStatus });
  })();

  const monitoringBadge = (() => {
    if (!hostAvailable) {
      return <StatusBadge label={t('shell.status.previewMode')} tone="neutral" />;
    }
    if (!snapshot) {
      return <StatusBadge label={t('shell.status.initializing')} tone="accent" />;
    }
    if (snapshot.serviceState === 'Running') {
      const secs = Math.max(1, Math.round(snapshot.samplingIntervalMs / 1000));
      return <StatusBadge label={t('shell.status.monitoringActive', { seconds: secs })} tone="normal" />;
    }
    if (snapshot.serviceState === 'Degraded') {
      return <StatusBadge label={t('shell.status.monitoringDegraded')} tone="warning" />;
    }
    return <StatusBadge label={t('shell.status.monitoringError')} tone="warning" />;
  })();

  return (
    <>
      <PageHeader
        title={t('dashboard.title')}
        subtitle={
          snapshot
            ? `${snapshot.inventory.os.osName} · ${snapshot.inventory.cpu.name}`
            : t('dashboard.subtitle')
        }
        rightSlot={
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
            {monitoringBadge}
            <StatusBadge
              label={`${t('dashboard.uptime')}: ${formatDurationSeconds(snapshot?.systemUptimeSeconds, language)}`}
              tone="neutral"
            />
            <StatusBadge
              label={powerBadgeLabel}
              tone={battery?.hasBattery ? 'accent' : 'neutral'}
            />
            {snapshot && (
              <span className="font-mono tabular-nums" style={{ fontSize: '11px', color: 'var(--text-secondary)' }}>
                {t('common.updated')} {formatTimestampTime(snapshot.capturedAtUtc, locale)}
              </span>
            )}
          </div>
        }
      />

      {/* GPU Acquisition Mode Banner — derived from actual per-adapter telemetry & hardware configuration */}
      {showGpuStatusBanner && (
        <div className="vergil-notice" role="status">
          <div style={{ display: 'flex', alignItems: 'center', gap: '10px', minWidth: 0, flexWrap: 'wrap' }}>
            <StatusBadge
              label={
                anyActiveVendorGpu
                  ? isHybridHardware
                    ? t('dashboard.hybridActiveBadge')
                    : t('dashboard.activeGpuBadge')
                  : t('dashboard.hybridPassiveBadge')
              }
              tone={anyActiveVendorGpu ? 'normal' : 'accent'}
            />
            <span style={{ color: 'var(--text-secondary)' }}>
              {anyActiveVendorGpu
                ? isHybridHardware
                  ? t('dashboard.hybridActiveNote')
                  : t('dashboard.activeGpuNote')
                : t('dashboard.hybridPassiveNote')}
            </span>
          </div>
          <button
            type="button"
            className="vergil-btn vergil-btn-secondary"
            onClick={() => onNavigate('hardware', 'gpu')}
          >
            {t('dashboard.gpuDetails')}
          </button>
        </div>
      )}

      {!hostAvailable && (
        <div className="vergil-notice warning" role="status">
          <div style={{ display: 'flex', alignItems: 'center', gap: '10px', minWidth: 0 }}>
            <StatusBadge label={t('shell.status.previewMode')} tone="warning" />
            <span style={{ color: 'var(--text-secondary)' }}>{t('dashboard.previewNotice')}</span>
          </div>
        </div>
      )}

      {/* Four Primary Overview Cards */}
      <section className="vergil-grid-4" aria-label={t('dashboard.title')}>
        <TelemetryMetricCard
          label={t('dashboard.cpu')}
          subtitle={snapshot ? snapshot.inventory.cpu.name : t('dashboard.discoveringCpu')}
          icon={<Cpu size={15} />}
          metric={
            snapshot?.cpu.temperature.availability === 'Available'
              ? snapshot.cpu.temperature
              : snapshot?.cpu.overallUtilization
          }
          decimals={1}
          progressPercent={snapshot?.cpu.overallUtilization.value}
          footerText={
            snapshot
              ? `${t('dashboard.loadLabel')}: ${formatMetricNumber(snapshot.cpu.overallUtilization, 1, unitSystem, locale)}% · ${formatFrequency(snapshot.cpu.averageFrequency.value, locale)}`
              : t('common.awaitingSample')
          }
          onClick={() => onNavigate('hardware', 'cpu')}
        />

        <TelemetryMetricCard
          label={
            featuredGpu
              ? `${featuredGpu.adapterKind === 'Dedicated' ? 'dGPU' : featuredGpu.adapterKind === 'Integrated' ? 'iGPU' : 'GPU'}${snapshot && snapshot.gpus.length > 1 ? ` (1/${snapshot.gpus.length})` : ''}`
              : t('dashboard.gpu')
          }
          subtitle={featuredGpu ? featuredGpu.name : t('dashboard.discoveringGpu')}
          icon={<Monitor size={15} />}
          metric={
            featuredGpu?.temperature.availability === 'Available'
              ? featuredGpu.temperature
              : featuredGpu?.utilization
          }
          decimals={1}
          progressPercent={featuredGpu?.utilization.value}
          footerText={
            featuredGpu
              ? featuredGpu.dedicatedVramTotal.availability === 'Available'
                ? `VRAM: ${formatMetricWithUnit(featuredGpu.dedicatedVramUsed, 2, unitSystem, locale)} / ${formatMetricWithUnit(featuredGpu.dedicatedVramTotal, 1, unitSystem, locale)}`
                : `${t('dashboard.loadLabel')}: ${formatMetricNumber(featuredGpu.utilization, 1, unitSystem, locale)}%`
              : t('common.awaitingSample')
          }
          onClick={() => onNavigate('hardware', 'gpu')}
        />

        <TelemetryMetricCard
          label={t('dashboard.memory')}
          subtitle={
            snapshot
              ? `${formatMetricWithUnit(snapshot.memory.totalMemory, 1, unitSystem, locale)} ${t('dashboard.osVisibleRam')}`
              : t('dashboard.discoveringMem')
          }
          icon={<MemoryStick size={15} />}
          metric={snapshot?.memory.usedMemory}
          decimals={1}
          progressPercent={snapshot?.memory.utilization.value}
          footerText={
            snapshot
              ? `${t('dashboard.usageLabel')}: ${formatMetricNumber(snapshot.memory.utilization, 1, unitSystem, locale)}% · ${t('dashboard.freeLabel')}: ${formatMetricWithUnit(snapshot.memory.availableMemory, 1, unitSystem, locale)}`
              : t('common.awaitingSample')
          }
          onClick={() => onNavigate('hardware', 'memory')}
        />

        <TelemetryMetricCard
          label={t('dashboard.storage')}
          subtitle={
            snapshot
              ? `${t('dashboard.drivesCount', { count: snapshot.storage.physicalDrives.length })}${primaryVolume ? ` · ${primaryVolume.driveLetter}` : ''}`
              : t('dashboard.discoveringStorage')
          }
          icon={<HardDrive size={15} />}
          metric={primaryVolume?.usedSpace}
          decimals={1}
          progressPercent={primaryVolume?.utilization.value}
          footerText={
            primaryVolume
              ? `${t('dashboard.freeLabel')}: ${formatMetricWithUnit(primaryVolume.availableSpace, 1, unitSystem, locale)} ${t('dashboard.ofLabel')} ${formatMetricWithUnit(primaryVolume.totalCapacity, 0, unitSystem, locale)}`
              : t('common.awaitingSample')
          }
          onClick={() => onNavigate('hardware', 'storage')}
        />
      </section>

      {/* Conditional Battery Summary Card */}
      {battery?.hasBattery && (
        <section className="vergil-panel" style={{ padding: '12px 16px' }}>
          <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
            <div style={{ display: 'flex', alignItems: 'center', gap: '10px' }}>
              <BatteryCharging size={16} color="#58A6FF" />
              <div>
                <div style={{ fontSize: '13px', fontWeight: 600 }}>
                  {t('dashboard.batterySummary', {
                    charge: formatMetricWithUnit(battery.chargePercent, 0, unitSystem, locale),
                    state: battery.chargeState
                  })}
                </div>
                <div style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
                  {t('dashboard.batteryAcAdapter', {
                    status:
                      battery.acAdapterStatus === 'Connected'
                        ? t('hw.power.acConnected')
                        : battery.acAdapterStatus === 'Disconnected'
                          ? t('hw.power.onBattery')
                          : t('common.unknown')
                  })}
                  {battery.estimatedRemainingTime.availability === 'Available'
                    ? ` · ${t('dashboard.batteryRemaining', { time: formatDurationSeconds(battery.estimatedRemainingTime.value, language) })}`
                    : ''}
                  {battery.batteryWear.availability === 'Available'
                    ? ` · ${t('dashboard.batteryWear', { wear: formatMetricWithUnit(battery.batteryWear, 1, unitSystem, locale) })}`
                    : ''}
                </div>
              </div>
            </div>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              onClick={() => onNavigate('hardware', 'power')}
            >
              {t('dashboard.powerDetails')}
            </button>
          </div>
        </section>
      )}

      {/* Temperature History Chart (explicitly separated CPU, iGPU, and dGPU series; hidden if all temperature sensors are confirmed unsupported) */}
      {showDashboardTempChart && (
        <TemperatureHistoryChart
          title={t('dashboard.trendsTitle')}
          selectedRange={selectedRange}
          onSelectRange={onSelectRange}
          points={historyPoints}
          isRangeAvailable={isRangeAvailable}
          unavailableReason={rangeUnavailableReason}
          series={chartSeries}
          primaryStats={primaryTempStats}
          primaryStatsLabel={primaryTempStatsLabel}
          unit="°C"
          emptyDataMessage={tempEmptyReason}
        />
      )}

      {/* Quick Actions & Recent Activity */}
      <section className="vergil-grid-2">
        <div className="vergil-panel">
          <div className="vergil-panel-header">
            <h2 className="vergil-panel-title">{t('dashboard.quickActions')}</h2>
            <span style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
              {t('dashboard.quickActionsHint')}
            </span>
          </div>

          <div className="vergil-grid-2" style={{ gap: '10px' }}>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ justifyContent: 'flex-start', height: '38px' }}
              onClick={() => onNavigate('diagnostics')}
            >
              <Activity size={14} color="#58A6FF" />
              <span>{t('nav.diagnostics')}</span>
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ justifyContent: 'flex-start', height: '38px' }}
              onClick={() => onNavigate('hardware', 'storage')}
            >
              <HardDrive size={14} color="#3FB950" />
              <span>{t('dashboard.storageAndDrives')}</span>
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ justifyContent: 'flex-start', height: '38px' }}
              onClick={() => onNavigate('hardware', 'processes')}
            >
              <List size={14} color="#58A6FF" />
              <span>
                {t('dashboard.processesCount', {
                  count:
                    snapshot?.totalProcessCount !== undefined
                      ? formatNumberLocale(snapshot.totalProcessCount, 0, locale)
                      : '--'
                })}
              </span>
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ justifyContent: 'flex-start', height: '38px' }}
              onClick={() => onNavigate('maintenance')}
            >
              <Wrench size={14} color="#D29922" />
              <span>{t('nav.maintenance')}</span>
            </button>
          </div>
        </div>

        <div className="vergil-panel">
          <div className="vergil-panel-header">
            <h2 className="vergil-panel-title">{t('dashboard.recentActivity')}</h2>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ height: '26px', fontSize: '11.5px', padding: '0 8px' }}
              onClick={() => onNavigate('activity')}
            >
              {t('dashboard.viewFullLog')}
            </button>
          </div>

          {recentEvents.length === 0 ? (
            <div className="vergil-empty-state">
              {hostAvailable ? t('dashboard.noRecentEvents') : t('dashboard.noHostActivity')}
            </div>
          ) : (
            <div style={{ display: 'flex', flexDirection: 'column' }}>
              {recentEvents.slice(0, 5).map((ev) => {
                const localizedEv = localizeActivityEvent(language, ev);
                const resultKey = `res.${ev.result}` as Parameters<typeof t>[0];
                return (
                  <div key={ev.id} className="vergil-row-item" style={{ padding: '8px 0' }}>
                    <div style={{ minWidth: 0, flex: 1, paddingRight: '10px' }}>
                      <div className="vergil-row-title" style={{ fontSize: '12.5px' }}>
                        {localizedEv.title}
                      </div>
                      <div
                        className="vergil-row-desc"
                        style={{ fontSize: '11.5px', whiteSpace: 'nowrap', overflow: 'hidden', textOverflow: 'ellipsis' }}
                        title={localizedEv.description}
                      >
                        {localizedEv.description}
                      </div>
                    </div>
                    <div style={{ display: 'flex', alignItems: 'center', gap: '6px', flexShrink: 0 }}>
                      <StatusBadge
                        label={t(resultKey)}
                        tone={
                          ev.severity === 'Critical' || ev.severity === 'Warning' || ev.result === 'Failed' || ev.result === 'Denied'
                            ? 'warning'
                            : ev.result === 'Success'
                              ? 'normal'
                              : 'neutral'
                        }
                      />
                      <span className="font-mono" style={{ fontSize: '11px', color: 'var(--text-muted)' }}>
                        {formatTimestampDateTime(ev.timestampUtc, locale)}
                      </span>
                    </div>
                  </div>
                );
              })}
            </div>
          )}
        </div>
      </section>
    </>
  );
}
