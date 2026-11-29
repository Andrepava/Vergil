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
  HistoryRange,
  HistorySamplePoint,
  MetricSessionStats,
  TelemetrySnapshotEnvelope
} from '../types/telemetry';
import { PageHeader } from '../components/PageHeader';
import { TelemetryMetricCard } from '../components/TelemetryMetricCard';
import { TemperatureHistoryChart } from '../components/TemperatureHistoryChart';
import { StatusBadge } from '../components/StatusBadge';
import {
  formatDurationSeconds,
  formatFrequency,
  formatMetricNumber,
  formatMetricWithUnit,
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
  rangeStats
}: DashboardPageProps) {
  const primaryGpu = snapshot?.gpus[0] ?? null;
  const primaryVolume = snapshot?.storage.logicalVolumes[0] ?? null;
  const battery = snapshot?.battery ?? null;

  const cpuTempStats = rangeStats['cpu:temperature'] ?? snapshot?.sessionStats['cpu:temperature'];
  const gpuTempStats = rangeStats['gpu:primary:temperature'] ?? snapshot?.sessionStats['gpu:primary:temperature'];

  const hasCpuTemp = historyPoints.some((p) => p.cpuTemperature !== null);
  const hasGpuTemp = historyPoints.some((p) => p.primaryGpuTemperature !== null);

  const primaryTempStats = hasCpuTemp ? cpuTempStats : hasGpuTemp ? gpuTempStats : cpuTempStats;

  const tempEmptyReason = (() => {
    if (!snapshot) {
      return hostAvailable
        ? 'Waiting for first hardware monitoring sample...'
        : 'Temperature history requires running inside VERGIL Desktop.';
    }
    return 'No valid CPU or GPU temperature readings are available under standard-user read-only constraints.';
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
        title="Dashboard"
        subtitle={
          snapshot
            ? `${snapshot.inventory.os.osName} · ${snapshot.inventory.cpu.name}`
            : 'Real-time local system overview'
        }
        rightSlot={
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
            {monitoringBadge}
            <StatusBadge
              label={`Uptime: ${formatDurationSeconds(snapshot?.systemUptimeSeconds)}`}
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
          label={snapshot && snapshot.gpus.length > 1 ? `GPU (${snapshot.gpus.length})` : 'GPU'}
          subtitle={primaryGpu ? primaryGpu.name : 'Discovering graphics...'}
          icon={<Monitor size={15} />}
          metric={
            primaryGpu?.temperature.availability === 'Available'
              ? primaryGpu.temperature
              : primaryGpu?.utilization
          }
          decimals={1}
          progressPercent={primaryGpu?.utilization.value}
          footerText={
            primaryGpu
              ? primaryGpu.dedicatedVramTotal.availability === 'Available'
                ? `VRAM: ${formatMetricNumber(primaryGpu.dedicatedVramUsed, 2)} / ${formatMetricNumber(primaryGpu.dedicatedVramTotal, 1)} GiB`
                : `Load: ${formatMetricNumber(primaryGpu.utilization, 1)}%`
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

      {/* Actual Temperature History Chart */}
      <TemperatureHistoryChart
        title="Temperature history"
        selectedRange={selectedRange}
        onSelectRange={onSelectRange}
        points={historyPoints}
        isRangeAvailable={isRangeAvailable}
        unavailableReason={rangeUnavailableReason}
        series={[
          {
            key: 'cpuTemp',
            label: snapshot?.cpu.primaryTemperatureSource
              ? `CPU (${snapshot.cpu.primaryTemperatureSource})`
              : 'CPU Temperature',
            color: '#58A6FF',
            accessor: (p) => p.cpuTemperature
          },
          {
            key: 'gpuTemp',
            label: primaryGpu ? `GPU (${primaryGpu.name})` : 'Primary GPU',
            color: '#3FB950',
            accessor: (p) => p.primaryGpuTemperature
          }
        ]}
        primaryStats={primaryTempStats}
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

          <div className="vergil-empty-state">
            No persisted activity events yet. Local SQLite activity logging is scheduled for a later milestone.
          </div>
        </div>
      </section>
    </>
  );
}
