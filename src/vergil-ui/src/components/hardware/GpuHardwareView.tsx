import { useState } from 'react';
import { Activity, ChevronDown, ChevronRight, Fan, Gauge, HardDrive, Thermometer, Zap } from 'lucide-react';
import type {
  HistoryRange,
  HistorySamplePoint,
  MetricSessionStats,
  TelemetrySnapshotEnvelope
} from '../../types/telemetry';
import { TelemetryMetricCard } from '../TelemetryMetricCard';
import { TemperatureHistoryChart } from '../TemperatureHistoryChart';
import { StatusBadge } from '../StatusBadge';
import {
  availabilityLabel,
  availabilityTone,
  formatBytesGiB,
  formatMetricWithUnit,
  shortDataSource
} from '../../utils/formatters';

interface GpuHardwareViewProps {
  snapshot: TelemetrySnapshotEnvelope;
  selectedRange: HistoryRange;
  onSelectRange: (range: HistoryRange) => void;
  historyPoints: HistorySamplePoint[];
  isRangeAvailable: boolean;
  rangeUnavailableReason?: string | null;
  rangeStats: Record<string, MetricSessionStats>;
}

export function GpuHardwareView({
  snapshot,
  selectedRange,
  onSelectRange,
  historyPoints,
  isRangeAvailable,
  rangeUnavailableReason,
  rangeStats
}: GpuHardwareViewProps) {
  const [selectedIndex, setSelectedIndex] = useState(0);
  const [advancedOpen, setAdvancedOpen] = useState(false);

  const gpus = snapshot.gpus;
  const invList = snapshot.inventory.gpus;

  if (gpus.length === 0 || invList.length === 0) {
    return (
      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <h2 className="vergil-panel-title">Graphics adapters</h2>
          <StatusBadge label="Unavailable" tone="neutral" />
        </div>
        <div className="vergil-empty-state">
          No hardware graphics adapters were detected via DXGI or WMI.
        </div>
      </section>
    );
  }

  const safeIndex = Math.min(selectedIndex, gpus.length - 1);
  const gpu = gpus[safeIndex];
  const inv = invList[safeIndex];

  const vramPercent =
    gpu.dedicatedVramUsed.availability === 'Available' &&
    gpu.dedicatedVramTotal.availability === 'Available' &&
    gpu.dedicatedVramUsed.value !== null &&
    gpu.dedicatedVramTotal.value !== null &&
    gpu.dedicatedVramTotal.value > 0
      ? (gpu.dedicatedVramUsed.value / gpu.dedicatedVramTotal.value) * 100
      : null;

  const isHybridDedicated = inv.adapterKind === 'Dedicated' && snapshot.inventory.isHybridGpuSystem;

  return (
    <>
      <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
        <div>
          <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
            {inv.name}
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            {inv.vendor} · {inv.adapterKind} GPU
            {inv.driverVersion ? ` · Driver ${inv.driverVersion}` : ''}
          </p>
        </div>

        <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
          {gpus.length > 1 && (
            <div className="vergil-tabs" role="tablist" aria-label="Select graphics adapter">
              {invList.map((item, idx) => (
                <button
                  key={item.deviceId}
                  type="button"
                  role="tab"
                  aria-selected={idx === safeIndex}
                  className={`vergil-tab ${idx === safeIndex ? 'active' : ''}`}
                  style={{ padding: '4px 10px', fontSize: '12px' }}
                  onClick={() => setSelectedIndex(idx)}
                >
                  GPU {idx}: {item.adapterKind}
                </button>
              ))}
            </div>
          )}
          <StatusBadge
            label={gpu.passiveMonitoringOnly ? 'Passive DXGI/PDH' : 'Active Vendor API'}
            tone={gpu.passiveMonitoringOnly ? (isHybridDedicated ? 'warning' : 'neutral') : 'normal'}
          />
        </div>
      </section>

      {gpu.monitoringLimitationNote && (
        <div className={`vergil-notice ${isHybridDedicated ? 'warning' : ''}`} role="status">
          <span style={{ color: 'var(--text-secondary)' }}>{gpu.monitoringLimitationNote}</span>
        </div>
      )}

      {/* Four Primary GPU Metric Cards */}
      <section className="vergil-grid-4">
        <TelemetryMetricCard
          label="GPU Temperature"
          subtitle="Core thermal sensor"
          icon={<Thermometer size={15} />}
          metric={gpu.temperature}
          decimals={1}
          footerText={
            gpu.temperature.availability === 'Available'
              ? shortDataSource(gpu.temperature.dataSource)
              : isHybridDedicated
                ? 'Disabled to keep dGPU idle'
                : 'Vendor polling disabled'
          }
        />
        <TelemetryMetricCard
          label="GPU Utilization"
          subtitle="Graphics engine load"
          icon={<Activity size={15} />}
          metric={gpu.utilization}
          decimals={1}
          progressPercent={gpu.utilization.value}
          footerText={shortDataSource(gpu.utilization.dataSource)}
        />
        <TelemetryMetricCard
          label="Dedicated VRAM"
          subtitle={
            gpu.dedicatedVramTotal.availability === 'Available'
              ? `Capacity: ${formatMetricWithUnit(gpu.dedicatedVramTotal, 2)}`
              : 'Dedicated video memory'
          }
          icon={<HardDrive size={15} />}
          metric={gpu.dedicatedVramUsed}
          decimals={2}
          progressPercent={vramPercent}
          footerText={
            gpu.sharedMemoryUsed.availability === 'Available'
              ? `Shared: ${formatMetricWithUnit(gpu.sharedMemoryUsed, 2)}`
              : shortDataSource(gpu.dedicatedVramUsed.dataSource)
          }
        />
        <TelemetryMetricCard
          label="Core Frequency"
          subtitle="Graphics clock"
          icon={<Gauge size={15} />}
          metric={gpu.coreFrequency}
          decimals={0}
          footerText={
            gpu.coreFrequency.availability === 'Available'
              ? shortDataSource(gpu.coreFrequency.dataSource)
              : 'Vendor polling disabled'
          }
        />
      </section>

      {/* Per-Adapter Temperature History (explicitly attributed to Integrated vs Dedicated GPU) */}
      <TemperatureHistoryChart
        title={`${inv.adapterKind} GPU Temperature History`}
        selectedRange={selectedRange}
        onSelectRange={onSelectRange}
        points={historyPoints}
        isRangeAvailable={isRangeAvailable}
        unavailableReason={rangeUnavailableReason}
        series={[
          {
            key: inv.adapterKind === 'Dedicated' ? 'dgpuTemp' : 'igpuTemp',
            label: inv.name,
            color: inv.adapterKind === 'Dedicated' ? '#D29922' : '#3FB950',
            accessor: (p) =>
              inv.adapterKind === 'Dedicated'
                ? (p.dedicatedGpuTemperature ?? null)
                : (p.integratedGpuTemperature ?? null)
          }
        ]}
        primaryStats={
          inv.adapterKind === 'Dedicated'
            ? (rangeStats['gpu:dedicated:temperature'] ?? snapshot.sessionStats['gpu:dedicated:temperature'])
            : (rangeStats['gpu:integrated:temperature'] ?? snapshot.sessionStats['gpu:integrated:temperature'])
        }
        primaryStatsLabel={inv.name}
        unit="°C"
        emptyDataMessage={`No temperature readings recorded for ${inv.name} in the ${selectedRange} window.`}
      />

      {/* Secondary GPU Sensors Panel */}
      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <h3 className="vergil-panel-title">Extended GPU sensors</h3>
          <span style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
            Dedicated VRAM tracked separately from shared memory
          </span>
        </div>

        <div className="vergil-grid-4">
          <div className="vergil-kv-card" title={gpu.hotspotTemperature.reason ?? undefined}>
            <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
              <span className="vergil-kv-label">Hotspot Temp</span>
              <Thermometer size={13} color="#8B949E" />
            </div>
            <div className="tabular-nums" style={{ fontSize: '18px', fontWeight: 600, marginTop: '6px' }}>
              {formatMetricWithUnit(gpu.hotspotTemperature, 1)}
            </div>
            <div style={{ marginTop: '6px' }}>
              <StatusBadge
                label={availabilityLabel(gpu.hotspotTemperature.availability)}
                tone={availabilityTone(gpu.hotspotTemperature.availability)}
              />
            </div>
          </div>

          <div className="vergil-kv-card" title={gpu.memoryFrequency.reason ?? undefined}>
            <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
              <span className="vergil-kv-label">Memory Clock</span>
              <Gauge size={13} color="#8B949E" />
            </div>
            <div className="tabular-nums" style={{ fontSize: '18px', fontWeight: 600, marginTop: '6px' }}>
              {formatMetricWithUnit(gpu.memoryFrequency, 0)}
            </div>
            <div style={{ marginTop: '6px' }}>
              <StatusBadge
                label={availabilityLabel(gpu.memoryFrequency.availability)}
                tone={availabilityTone(gpu.memoryFrequency.availability)}
              />
            </div>
          </div>

          <div className="vergil-kv-card" title={gpu.power.reason ?? undefined}>
            <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
              <span className="vergil-kv-label">GPU Power</span>
              <Zap size={13} color="#8B949E" />
            </div>
            <div className="tabular-nums" style={{ fontSize: '18px', fontWeight: 600, marginTop: '6px' }}>
              {formatMetricWithUnit(gpu.power, 1)}
            </div>
            <div style={{ marginTop: '6px' }}>
              <StatusBadge label={availabilityLabel(gpu.power.availability)} tone={availabilityTone(gpu.power.availability)} />
            </div>
          </div>

          <div className="vergil-kv-card" title={gpu.fanSpeed.reason ?? undefined}>
            <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
              <span className="vergil-kv-label">GPU Fan Speed</span>
              <Fan size={13} color="#8B949E" />
            </div>
            <div className="tabular-nums" style={{ fontSize: '18px', fontWeight: 600, marginTop: '6px' }}>
              {formatMetricWithUnit(gpu.fanSpeed, 0)}
            </div>
            <div style={{ marginTop: '6px' }}>
              <StatusBadge
                label={availabilityLabel(gpu.fanSpeed.availability)}
                tone={availabilityTone(gpu.fanSpeed.availability)}
              />
            </div>
          </div>
        </div>
      </section>

      {/* Progressive Disclosure: Advanced GPU Details */}
      <section className="vergil-panel" style={{ padding: 0, overflow: 'hidden' }}>
        <button
          type="button"
          onClick={() => setAdvancedOpen((prev) => !prev)}
          aria-expanded={advancedOpen}
          className="vergil-accordion-trigger"
        >
          <div style={{ display: 'flex', alignItems: 'center', gap: '10px' }}>
            {advancedOpen ? <ChevronDown size={16} color="#8B949E" /> : <ChevronRight size={16} color="#8B949E" />}
            <div>
              <div style={{ fontSize: '13.5px', fontWeight: 600 }}>Advanced graphics adapter details</div>
              <div style={{ fontSize: '12px', color: 'var(--text-secondary)', marginTop: '2px' }}>
                Driver metadata, adapter LUID, memory pools, and sensor provenance
              </div>
            </div>
          </div>
          <span style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
            {advancedOpen ? 'Collapse' : 'Expand'}
          </span>
        </button>

        {advancedOpen && (
          <div style={{ padding: '14px 16px 16px', borderTop: '1px solid var(--border-muted)' }}>
            <div className="vergil-kv-grid">
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">Adapter Model</span>
                <span className="vergil-kv-value">{inv.name}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">Adapter Role</span>
                <span className="vergil-kv-value">{inv.vendor} ({inv.adapterKind})</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">Driver Version / Date</span>
                <span className="vergil-kv-value font-mono">
                  {inv.driverVersion ?? 'Unavailable'}
                  {inv.driverDate ? ` (${inv.driverDate})` : ''}
                </span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">Dedicated VRAM Capacity</span>
                <span className="vergil-kv-value font-mono">{formatBytesGiB(inv.dedicatedVramBytes, 2)}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">Shared Memory Pool</span>
                <span className="vergil-kv-value font-mono">{formatBytesGiB(inv.sharedSystemMemoryBytes, 2)}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">Shared Memory In Use</span>
                <span className="vergil-kv-value font-mono">{formatMetricWithUnit(gpu.sharedMemoryUsed, 2)}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">DXGI Adapter LUID</span>
                <span className="vergil-kv-value font-mono">{inv.luid ?? 'Unavailable'}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">Active Telemetry Sources</span>
                <span className="vergil-kv-value">
                  {gpu.utilization.dataSource}; {gpu.dedicatedVramUsed.dataSource}
                </span>
              </div>
            </div>
          </div>
        )}
      </section>
    </>
  );
}
