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
  TelemetrySnapshotEnvelope
} from '../types/telemetry';
import { PageHeader } from '../components/PageHeader';
import { TelemetryMetricCard } from '../components/TelemetryMetricCard';
import { TemperatureHistoryChart } from '../components/TemperatureHistoryChart';
import { StatusBadge } from '../components/StatusBadge';
import { useI18n } from '../i18n/I18nContext';
import {
  formatDurationSeconds,
  formatFrequency,
  formatMetricNumber,
  formatMetricWithUnit,
  formatTimestampDateTime,
  formatTimestampTime
} from '../utils/formatters';

interface DashboardPageProps {
  onNavigate: (section: NavigationSectionId, hardwareTab?: string) => void;
  snapshot: TelemetrySnapshotEnvelope | null;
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
  const { t } = useI18n();
  const integratedGpu = snapshot?.gpus.find((g) => g.adapterKind === 'Integrated') ?? null;
  const dedicatedGpu = snapshot?.gpus.find((g) => g.adapterKind === 'Dedicated') ?? null;
  // Always display the exact GPU whose live temperature/utilization metric is shown on the card (never mislabel NVIDIA as AMD).
  const featuredGpu =
    snapshot?.gpus.find((g) => g.temperature.availability === 'Available') ??
    dedicatedGpu ??
    integratedGpu ??
    snapshot?.gpus[0] ??
    null;

  const primaryVolume = snapshot?.storage.logicalVolumes[0] ?? null;
  const battery = snapshot?.battery ?? null;

  const cpuTempStats = rangeStats['cpu:temperature'] ?? snapshot?.sessionStats['cpu:temperature'];
  const igpuTempStats = rangeStats['gpu:integrated:temperature'] ?? snapshot?.sessionStats['gpu:integrated:temperature'];
  const dgpuTempStats = rangeStats['gpu:dedicated:temperature'] ?? snapshot?.sessionStats['gpu:dedicated:temperature'];

  const hasCpuTemp = historyPoints.some((p) => p.cpuTemperature !== null);
  const hasDgpuTemp = historyPoints.some((p) => (p.dedicatedGpuTemperature ?? null) !== null);
  const hasIgpuTemp = historyPoints.some((p) => (p.integratedGpuTemperature ?? null) !== null);

  const igpuName = integratedGpu?.name ?? historyIntegratedGpuName ?? igpuTempStats?.hardwareName ?? 'Integrated GPU';
  const dgpuName = dedicatedGpu?.name ?? historyDedicatedGpuName ?? dgpuTempStats?.hardwareName ?? 'Dedicated GPU';

  const primaryTempStats = hasCpuTemp
    ? cpuTempStats
    : hasDgpuTemp
      ? dgpuTempStats
      : hasIgpuTemp
        ? igpuTempStats
        : cpuTempStats;

  const primaryTempStatsLabel = hasCpuTemp
    ? 'CPU Package'
    : hasDgpuTemp
      ? `Dedicated GPU (${dgpuName})`
      : hasIgpuTemp
        ? `Integrated GPU (${igpuName})`
        : null;

  const chartSeries = [
    {
      key: 'cpuTemp',
      label: snapshot?.cpu.primaryTemperatureSource
        ? `CPU (${snapshot.cpu.primaryTemperatureSource})`
        : 'CPU Temperature',
      color: '#58A6FF',
      accessor: (p: HistorySamplePoint) => p.cpuTemperature
    },
    ...(integratedGpu || hasIgpuTemp
      ? [
          {
            key: 'igpuTemp',
            label: `iGPU (${igpuName})`,
            color: '#3FB950',
            accessor: (p: HistorySamplePoint) => p.integratedGpuTemperature ?? null
          }
        ]
      : []),
    ...(dedicatedGpu || hasDgpuTemp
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

  const tempEmptyReason = (() => {
    if (!snapshot) {
      return hostAvailable
        ? 'Waiting for first hardware monitoring sample...'
        : 'Temperature history requires running inside VERGIL Desktop.';
    }
    return 'No valid CPU or GPU temperature readings recorded in this range. Enable Advanced Monitoring with active GPU polling for vendor GPU temperatures.';
  })();

  const powerBadgeLabel = (() => {
    if (!snapshot) return 'Power: Unavailable';
    if (battery?.hasBattery) {
      const pct = battery.chargePercent.value !== null ? `${Math.round(battery.chargePercent.value)}%` : '--';
      const source = battery.acAdapterStatus === 'Connected' ? 'AC' : 'Battery';
      return `Battery: ${pct} · ${source}`;
    }
    return `Power: AC ${battery?.acAdapterStatus ?? 'Connected'}`;
  })();

  const monitoringBadge = (() => {
    if (!hostAvailable) {
      return <StatusBadge label="Host unavailable" tone="neutral" />;
    }
    if (!snapshot) {
      return <StatusBadge label="Initializing..." tone="accent" />;
    }
    if (snapshot.serviceState === 'Running') {
      return <StatusBadge label="Monitoring active" tone="normal" />;
    }
    if (snapshot.serviceState === 'Degraded') {
      return <StatusBadge label="Monitoring degraded" tone="warning" />;
    }
    return <StatusBadge label={`Status: ${snapshot.serviceState}`} tone="neutral" />;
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
              label={`${t('dashboard.uptime')}: ${formatDurationSeconds(snapshot?.systemUptimeSeconds)}`}
              tone={snapshot?.systemUptimeSeconds ? 'neutral' : 'neutral'}
            />
            <StatusBadge
              label={powerBadgeLabel}
              tone={battery?.hasBattery ? 'accent' : 'neutral'}
            />
            {snapshot && (
              <span className="font-mono tabular-nums" style={{ fontSize: '11px', color: 'var(--text-secondary)' }}>
                Updated {formatTimestampTime(snapshot.capturedAtUtc)}
              </span>
            )}
          </div>
        }
      />

      {/* Hybrid GPU / Monitoring Status Notice */}
      {snapshot?.inventory.isHybridGpuSystem && (
        <div className="vergil-notice" role="status">
          <div style={{ display: 'flex', alignItems: 'center', gap: '10px', minWidth: 0, flexWrap: 'wrap' }}>
            <StatusBadge label="Passive GPU Mode" tone="accent" />
            <span style={{ color: 'var(--text-secondary)' }}>
              Hybrid multi-GPU configuration detected: passive DXGI/PDH monitoring is active to keep inactive dedicated GPUs asleep.
            </span>
          </div>
          <button
            type="button"
            className="vergil-btn vergil-btn-secondary"
            onClick={() => onNavigate('hardware', 'gpu')}
          >
            GPU details
          </button>
        </div>
      )}

      {!hostAvailable && (
        <div className="vergil-notice warning" role="status">
          <div style={{ display: 'flex', alignItems: 'center', gap: '10px', minWidth: 0 }}>
            <StatusBadge label="Preview Mode" tone="warning" />
            <span style={{ color: 'var(--text-secondary)' }}>
              Running outside Vergil.Desktop WebView2 host. Live hardware telemetry is unavailable and never simulated.
            </span>
          </div>
        </div>
      )}

      {/* Four Primary Overview Cards */}
      <section className="vergil-grid-4" aria-label="Primary hardware overview">
        <TelemetryMetricCard
          label="CPU"
          subtitle={snapshot ? snapshot.inventory.cpu.name : 'Discovering processor...'}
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
              ? `Load: ${formatMetricNumber(snapshot.cpu.overallUtilization, 1)}% · ${formatFrequency(snapshot.cpu.averageFrequency.value)}`
              : 'Awaiting sample'
          }
          onClick={() => onNavigate('hardware', 'cpu')}
        />

        <TelemetryMetricCard
          label={
            featuredGpu
              ? `${featuredGpu.adapterKind === 'Dedicated' ? 'dGPU' : featuredGpu.adapterKind === 'Integrated' ? 'iGPU' : 'GPU'}${snapshot && snapshot.gpus.length > 1 ? ` (1/${snapshot.gpus.length})` : ''}`
              : 'GPU'
          }
          subtitle={featuredGpu ? featuredGpu.name : 'Discovering graphics...'}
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
                ? `VRAM: ${formatMetricNumber(featuredGpu.dedicatedVramUsed, 2)} / ${formatMetricNumber(featuredGpu.dedicatedVramTotal, 1)} GiB`
                : `Load: ${formatMetricNumber(featuredGpu.utilization, 1)}%`
              : 'Awaiting sample'
          }
          onClick={() => onNavigate('hardware', 'gpu')}
        />

        <TelemetryMetricCard
          label="Memory"
          subtitle={
            snapshot
              ? `${formatMetricNumber(snapshot.memory.totalMemory, 1)} GiB OS-visible RAM`
              : 'Discovering memory...'
          }
          icon={<MemoryStick size={15} />}
          metric={snapshot?.memory.usedMemory}
          decimals={1}
          progressPercent={snapshot?.memory.utilization.value}
          footerText={
            snapshot
              ? `Usage: ${formatMetricNumber(snapshot.memory.utilization, 1)}% · Free: ${formatMetricNumber(snapshot.memory.availableMemory, 1)} GiB`
              : 'Awaiting sample'
          }
          onClick={() => onNavigate('hardware', 'memory')}
        />

        <TelemetryMetricCard
          label="Storage"
          subtitle={
            snapshot
              ? `${snapshot.storage.physicalDrives.length} drive${snapshot.storage.physicalDrives.length === 1 ? '' : 's'} · ${primaryVolume ? primaryVolume.driveLetter : ''}`
              : 'Discovering storage...'
          }
          icon={<HardDrive size={15} />}
          metric={primaryVolume?.usedSpace}
          decimals={1}
          progressPercent={primaryVolume?.utilization.value}
          footerText={
            primaryVolume
              ? `Free: ${formatMetricWithUnit(primaryVolume.availableSpace, 1)} of ${formatMetricWithUnit(primaryVolume.totalCapacity, 0)}`
              : 'Awaiting sample'
          }
          onClick={() => onNavigate('hardware', 'storage')}
        />
      </section>

      {/* Conditional Battery Summary Card (Displayed ONLY when compatible battery hardware is detected) */}
      {battery?.hasBattery && (
        <section className="vergil-panel" style={{ padding: '12px 16px' }}>
          <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
            <div style={{ display: 'flex', alignItems: 'center', gap: '10px' }}>
              <BatteryCharging size={16} color="#58A6FF" />
              <div>
                <div style={{ fontSize: '13px', fontWeight: 600 }}>
                  Battery: {formatMetricWithUnit(battery.chargePercent, 0)} · {battery.chargeState}
                </div>
                <div style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
                  AC Adapter: {battery.acAdapterStatus}
                  {battery.estimatedRemainingTime.availability === 'Available'
                    ? ` · Remaining: ${formatDurationSeconds(battery.estimatedRemainingTime.value)}`
                    : ''}
                  {battery.batteryWear.availability === 'Available'
                    ? ` · Wear: ${formatMetricWithUnit(battery.batteryWear, 1)}`
                    : ''}
                </div>
              </div>
            </div>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              onClick={() => onNavigate('hardware', 'power')}
            >
              Power details
            </button>
          </div>
        </section>
      )}

      {/* Actual Temperature History Chart (explicitly separated CPU, iGPU, and dGPU series) */}
      <TemperatureHistoryChart
        title="Temperature history"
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

      {/* Quick Actions & Recent Activity */}
      <section className="vergil-grid-2">
        <div className="vergil-panel">
          <div className="vergil-panel-header">
            <h2 className="vergil-panel-title">Quick actions</h2>
            <span style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>Navigation shortcuts</span>
          </div>

          <div className="vergil-grid-2" style={{ gap: '10px' }}>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ justifyContent: 'flex-start', height: '38px' }}
              onClick={() => onNavigate('diagnostics')}
            >
              <Activity size={14} color="#58A6FF" />
              <span>Diagnostics</span>
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ justifyContent: 'flex-start', height: '38px' }}
              onClick={() => onNavigate('hardware', 'storage')}
            >
              <HardDrive size={14} color="#3FB950" />
              <span>Storage &amp; Drives</span>
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ justifyContent: 'flex-start', height: '38px' }}
              onClick={() => onNavigate('hardware', 'processes')}
            >
              <List size={14} color="#58A6FF" />
              <span>Processes ({snapshot?.totalProcessCount ?? '--'})</span>
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ justifyContent: 'flex-start', height: '38px' }}
              onClick={() => onNavigate('maintenance')}
            >
              <Wrench size={14} color="#D29922" />
              <span>Maintenance</span>
            </button>
          </div>
        </div>

        <div className="vergil-panel">
          <div className="vergil-panel-header">
            <h2 className="vergil-panel-title">Recent activity</h2>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ height: '26px', fontSize: '11.5px', padding: '0 8px' }}
              onClick={() => onNavigate('activity')}
            >
              View full log
            </button>
          </div>

          {recentEvents.length === 0 ? (
            <div className="vergil-empty-state">
              {hostAvailable
                ? 'No activity events recorded yet.'
                : 'Local SQLite activity log requires running inside VERGIL Desktop.'}
            </div>
          ) : (
            <div style={{ display: 'flex', flexDirection: 'column' }}>
              {recentEvents.slice(0, 5).map((ev) => (
                <div key={ev.id} className="vergil-row-item" style={{ padding: '8px 0' }}>
                  <div style={{ minWidth: 0, flex: 1, paddingRight: '10px' }}>
                    <div className="vergil-row-title" style={{ fontSize: '12.5px' }}>{ev.title}</div>
                    <div className="vergil-row-desc" style={{ fontSize: '11.5px', whiteSpace: 'nowrap', overflow: 'hidden', textOverflow: 'ellipsis' }}>
                      {ev.description}
                    </div>
                  </div>
                  <div style={{ display: 'flex', alignItems: 'center', gap: '6px', flexShrink: 0 }}>
                    <StatusBadge
                      label={ev.result}
                      tone={ev.severity === 'Critical' || ev.severity === 'Warning' || ev.result === 'Failed' || ev.result === 'Denied' ? 'warning' : ev.result === 'Success' ? 'normal' : 'neutral'}
                    />
                    <span className="font-mono" style={{ fontSize: '11px', color: 'var(--text-muted)' }}>
                      {formatTimestampDateTime(ev.timestampUtc)}
                    </span>
                  </div>
                </div>
              ))}
            </div>
          )}
        </div>
      </section>
    </>
  );
}
