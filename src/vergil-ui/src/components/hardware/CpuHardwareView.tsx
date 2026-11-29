import { useState } from 'react';
import { Activity, ChevronDown, ChevronRight, Cpu, Gauge, Thermometer, Zap } from 'lucide-react';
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
  formatFrequency,
  formatMetricNumber,
  shortDataSource
} from '../../utils/formatters';

interface CpuHardwareViewProps {
  snapshot: TelemetrySnapshotEnvelope;
  selectedRange: HistoryRange;
  onSelectRange: (range: HistoryRange) => void;
  historyPoints: HistorySamplePoint[];
  isRangeAvailable: boolean;
  rangeUnavailableReason?: string | null;
  rangeStats: Record<string, MetricSessionStats>;
}

export function CpuHardwareView({
  snapshot,
  selectedRange,
  onSelectRange,
  historyPoints,
  isRangeAvailable,
  rangeUnavailableReason,
  rangeStats
}: CpuHardwareViewProps) {
  const [coreMode, setCoreMode] = useState<'physical' | 'logical'>('physical');
  const [advancedOpen, setAdvancedOpen] = useState(false);

  const inv = snapshot.inventory.cpu;
  const cpu = snapshot.cpu;
  const tempStats = rangeStats['cpu:temperature'] ?? snapshot.sessionStats['cpu:temperature'];

  const throttleBadge = (() => {
    if (cpu.isThermalThrottling === true) {
      return <StatusBadge label="Thermal throttling active" tone="warning" />;
    }
    if (cpu.isThermalThrottling === false) {
      return <StatusBadge label="No thermal throttling" tone="normal" />;
    }
    return (
      <StatusBadge
        label={`Throttling: ${availabilityLabel(cpu.thermalThrottling.availability)}`}
        tone={availabilityTone(cpu.thermalThrottling.availability)}
      />
    );
  })();

  const hasTempData = historyPoints.some((p) => p.cpuTemperature !== null);

  return (
    <>
      <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
        <div>
          <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
            {inv.name}
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            {inv.architecture} · {inv.physicalCoreCount} Physical Cores · {inv.logicalProcessorCount} Logical Processors
          </p>
        </div>
        <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
          {throttleBadge}
        </div>
      </section>

      {/* Four Component-Specific Primary Metric Cards */}
      <section className="vergil-grid-4">
        <TelemetryMetricCard
          label="CPU Temperature"
          subtitle="Package thermal sensor"
          icon={<Thermometer size={15} />}
          metric={cpu.temperature}
          decimals={1}
          footerText={
            cpu.temperature.availability === 'Available'
              ? shortDataSource(cpu.primaryTemperatureSource ?? cpu.temperature.dataSource)
              : 'Requires kernel MSR access'
          }
        />
        <TelemetryMetricCard
          label="CPU Utilization"
          subtitle={`${inv.physicalCoreCount}C / ${inv.logicalProcessorCount}T load`}
          icon={<Activity size={15} />}
          metric={cpu.overallUtilization}
          decimals={1}
          progressPercent={cpu.overallUtilization.value}
          footerText={shortDataSource(cpu.overallUtilization.dataSource)}
        />
        <TelemetryMetricCard
          label="Operating Frequency"
          subtitle={inv.baseClockMHz ? `Base ${formatFrequency(inv.baseClockMHz)}` : 'Average clock'}
          icon={<Gauge size={15} />}
          metric={cpu.averageFrequency}
          decimals={0}
          customValue={
            cpu.averageFrequency.availability === 'Available' && cpu.averageFrequency.value !== null
              ? (cpu.averageFrequency.value >= 1000
                  ? (cpu.averageFrequency.value / 1000).toFixed(2)
                  : Math.round(cpu.averageFrequency.value).toString())
              : '--'
          }
          customUnit={
            cpu.averageFrequency.availability === 'Available' && cpu.averageFrequency.value !== null
              ? (cpu.averageFrequency.value >= 1000 ? 'GHz' : 'MHz')
              : undefined
          }
          footerText={shortDataSource(cpu.averageFrequency.dataSource)}
        />
        <TelemetryMetricCard
          label="Package Power"
          subtitle="RAPL power sensor"
          icon={<Zap size={15} />}
          metric={cpu.packagePower}
          decimals={1}
          footerText={
            cpu.packagePower.availability === 'Available'
              ? shortDataSource(cpu.packagePower.dataSource)
              : 'Requires kernel MSR access'
          }
        />
      </section>

      {/* CPU Temperature History */}
      <TemperatureHistoryChart
        title="CPU Temperature History"
        selectedRange={selectedRange}
        onSelectRange={onSelectRange}
        points={historyPoints}
        isRangeAvailable={isRangeAvailable}
        unavailableReason={rangeUnavailableReason}
        series={[
          {
            key: 'cpuTemp',
            label: cpu.primaryTemperatureSource ? `CPU (${cpu.primaryTemperatureSource})` : 'CPU Package',
            color: '#58A6FF',
            accessor: (p) => p.cpuTemperature
          }
        ]}
        primaryStats={tempStats}
        unit="°C"
        emptyDataMessage={
          !hasTempData
            ? 'CPU package temperature is unavailable under standard user privileges. ACPI thermal zones are shown separately under Cooling.'
            : undefined
        }
      />

      {/* Compact Core / Logical Processor Utilization Grid */}
      <section className="vergil-panel">
        <div className="vergil-panel-header" style={{ flexWrap: 'wrap' }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <Cpu size={15} color="#8B949E" />
            <h3 className="vergil-panel-title">
              {coreMode === 'physical'
                ? `Core utilization (${cpu.physicalCores.length} physical)`
                : `Logical processor utilization (${cpu.logicalProcessors.length} threads)`}
            </h3>
          </div>

          <div className="vergil-tabs" role="tablist" aria-label="Processor topology view">
            <button
              type="button"
              role="tab"
              aria-selected={coreMode === 'physical'}
              className={`vergil-tab ${coreMode === 'physical' ? 'active' : ''}`}
              style={{ padding: '3px 9px', fontSize: '12px' }}
              onClick={() => setCoreMode('physical')}
            >
              Physical ({inv.physicalCoreCount})
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={coreMode === 'logical'}
              className={`vergil-tab ${coreMode === 'logical' ? 'active' : ''}`}
              style={{ padding: '3px 9px', fontSize: '12px' }}
              onClick={() => setCoreMode('logical')}
            >
              Logical ({inv.logicalProcessorCount})
            </button>
          </div>
        </div>

        <div className="vergil-core-grid">
          {coreMode === 'physical'
            ? cpu.physicalCores.map((core) => {
                const val = core.utilization.value;
                return (
                  <div key={core.physicalCoreIndex} className="vergil-core-tile">
                    <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: '4px' }}>
                      <span className="font-mono" style={{ fontSize: '11px', color: 'var(--text-secondary)' }}>
                        Core {core.physicalCoreIndex}
                      </span>
                      <span className="tabular-nums" style={{ fontSize: '12px', fontWeight: 600 }}>
                        {formatMetricNumber(core.utilization, 0)}%
                      </span>
                    </div>
                    <div className="vergil-progress-track" style={{ marginTop: '4px', height: '4px' }}>
                      <div
                        className="vergil-progress-fill"
                        style={{ width: `${val !== null ? Math.max(0, Math.min(100, val)) : 0}%` }}
                      />
                    </div>
                    <div className="font-mono" style={{ fontSize: '10px', color: 'var(--text-muted)', marginTop: '3px' }}>
                      LP {core.logicalProcessorIndices.join(',')}
                      {core.frequency.value !== null ? ` · ${(core.frequency.value / 1000).toFixed(2)} GHz` : ''}
                    </div>
                  </div>
                );
              })
            : cpu.logicalProcessors.map((lp) => {
                const val = lp.utilization.value;
                return (
                  <div key={lp.logicalProcessorIndex} className="vergil-core-tile">
                    <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: '4px' }}>
                      <span className="font-mono" style={{ fontSize: '11px', color: 'var(--text-secondary)' }}>
                        CPU #{lp.logicalProcessorIndex}
                      </span>
                      <span className="tabular-nums" style={{ fontSize: '12px', fontWeight: 600 }}>
                        {formatMetricNumber(lp.utilization, 0)}%
                      </span>
                    </div>
                    <div className="vergil-progress-track" style={{ marginTop: '4px', height: '4px' }}>
                      <div
                        className="vergil-progress-fill"
                        style={{ width: `${val !== null ? Math.max(0, Math.min(100, val)) : 0}%` }}
                      />
                    </div>
                    <div className="font-mono" style={{ fontSize: '10px', color: 'var(--text-muted)', marginTop: '3px' }}>
                      Core {lp.physicalCoreIndex}
                      {lp.frequency.value !== null ? ` · ${(lp.frequency.value / 1000).toFixed(2)} GHz` : ''}
                    </div>
                  </div>
                );
              })}
        </div>
      </section>

      {/* Progressive Disclosure: Advanced Processor Details & Sensor Provenance (Collapsed by Default) */}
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
              <div style={{ fontSize: '13.5px', fontWeight: 600 }}>Advanced processor details &amp; sensor provenance</div>
              <div style={{ fontSize: '12px', color: 'var(--text-secondary)', marginTop: '2px' }}>
                Cache hierarchy, socket, virtualization, and full data-source details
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
                <span className="vergil-kv-label">Processor Model</span>
                <span className="vergil-kv-value">{inv.name}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">Manufacturer / Arch</span>
                <span className="vergil-kv-value font-mono">{inv.manufacturer} · {inv.architecture}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">L1 / L2 / L3 Cache</span>
                <span className="vergil-kv-value font-mono">
                  {inv.l1CacheKB ? `${inv.l1CacheKB} KB` : '--'} / {inv.l2CacheKB ? `${inv.l2CacheKB} KB` : '--'} /{' '}
                  {inv.l3CacheKB ? `${(inv.l3CacheKB / 1024).toFixed(1)} MB` : '--'}
                </span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">Socket / Virtualization</span>
                <span className="vergil-kv-value font-mono">
                  {inv.socketDesignation ?? 'Unavailable'} ·{' '}
                  {inv.virtualizationSupported === null
                    ? 'Virt N/A'
                    : inv.virtualizationSupported
                      ? 'Virt Enabled'
                      : 'Virt Disabled'}
                </span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">Utilization Source</span>
                <span className="vergil-kv-value">{cpu.overallUtilization.dataSource}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">Frequency Source</span>
                <span className="vergil-kv-value">{cpu.averageFrequency.dataSource}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">Temperature Provenance</span>
                <span className="vergil-kv-value">
                  {availabilityLabel(cpu.temperature.availability)} — {cpu.temperature.reason ?? cpu.temperature.dataSource}
                </span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">Package Power Provenance</span>
                <span className="vergil-kv-value">
                  {availabilityLabel(cpu.packagePower.availability)} — {cpu.packagePower.reason ?? cpu.packagePower.dataSource}
                </span>
              </div>
            </div>
          </div>
        )}
      </section>
    </>
  );
}
