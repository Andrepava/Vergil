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
import { useI18n } from '../../i18n/I18nContext';
import { localizeRuntimeText } from '../../i18n/domainLocalizer';
import { adaptiveGridClass, getCpuCapabilitySummary } from '../../utils/sensorCapabilities';
import { resolveRangeMetricStats } from '../../utils/historyRequestController';
import {
  availabilityLabel,
  availabilityTone,
  formatBytesCompact,
  formatFrequency,
  formatMetricNumber,
  formatNumberLocale,
  shortDataSource
} from '../../utils/formatters';

interface CpuHardwareViewProps {
  snapshot: TelemetrySnapshotEnvelope;
  isAdvancedMode: boolean;
  selectedRange: HistoryRange;
  onSelectRange: (range: HistoryRange) => void;
  historyPoints: HistorySamplePoint[];
  isRangeAvailable: boolean;
  rangeUnavailableReason?: string | null;
  rangeStats: Record<string, MetricSessionStats>;
}

export function CpuHardwareView({
  snapshot,
  isAdvancedMode,
  selectedRange,
  onSelectRange,
  historyPoints,
  isRangeAvailable,
  rangeUnavailableReason,
  rangeStats
}: CpuHardwareViewProps) {
  const { t, language, locale, unitSystem } = useI18n();
  const [coreMode, setCoreMode] = useState<'physical' | 'logical'>('physical');
  const [advancedOpen, setAdvancedOpen] = useState(false);

  const inv = snapshot.inventory.cpu;
  const cpu = snapshot.cpu;
  const tempStats = resolveRangeMetricStats(rangeStats, 'cpu:temperature', isRangeAvailable);

  const hasPerCoreFreq = cpu.physicalCores.some(
    (c) => c.frequency.availability === 'Available' && c.frequency.value !== null
  );
  const hasPerLogicalFreq = cpu.logicalProcessors.some(
    (lp) => lp.frequency.availability === 'Available' && lp.frequency.value !== null
  );

  const throttleBadge = (() => {
    if (cpu.isThermalThrottling === true) {
      return <StatusBadge label={t('hw.cpu.throttlingActive')} tone="warning" />;
    }
    if (cpu.isThermalThrottling === false) {
      return <StatusBadge label={t('hw.cpu.throttlingNone')} tone="normal" />;
    }
    return (
      <StatusBadge
        label={t('hw.cpu.throttlingLabel', { status: availabilityLabel(cpu.thermalThrottling.availability, language) })}
        tone={availabilityTone(cpu.thermalThrottling.availability)}
      />
    );
  })();

  const hasTempData = isRangeAvailable && historyPoints.some((p) => p.cpuTemperature !== null);
  const cap = getCpuCapabilitySummary(cpu, hasTempData);

  return (
    <>
      <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
        <div>
          <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
            {inv.name}
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            {t('hw.cpu.coresSummary', {
              arch: inv.architecture,
              physical: inv.physicalCoreCount,
              logical: inv.logicalProcessorCount
            })}
          </p>
        </div>
        <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
          {cap.showThrottlingBadge && throttleBadge}
        </div>
      </section>

      {/* Capability-Aware Primary Metric Cards (reflowed with zero empty spaces) */}
      <section className={adaptiveGridClass(cap.visiblePrimaryCardCount)}>
        {cap.showTemperatureCard && (
          <TelemetryMetricCard
            label={t('hw.cpu.tempLabel')}
            subtitle={t('hw.cpu.tempSub')}
            icon={<Thermometer size={15} />}
            metric={cpu.temperature}
            decimals={1}
            footerText={
              cpu.temperature.availability === 'Available'
                ? shortDataSource(cpu.primaryTemperatureSource ?? cpu.temperature.dataSource)
                : isAdvancedMode
                  ? t('hw.cpu.unavailableAdvancedMsr')
                  : t('hw.cpu.kernelMsrRequired')
            }
          />
        )}
        <TelemetryMetricCard
          label={t('hw.cpu.utilLabel')}
          subtitle={t('hw.cpu.utilSub', {
            physical: inv.physicalCoreCount,
            logical: inv.logicalProcessorCount
          })}
          icon={<Activity size={15} />}
          metric={cpu.overallUtilization}
          decimals={1}
          progressPercent={cpu.overallUtilization.value}
          footerText={shortDataSource(cpu.overallUtilization.dataSource)}
        />
        <TelemetryMetricCard
          label={t('hw.cpu.freqLabel')}
          subtitle={
            inv.baseClockMHz
              ? t('hw.cpu.freqBase', { freq: formatFrequency(inv.baseClockMHz, locale) })
              : t('hw.cpu.freqGlobalSub')
          }
          icon={<Gauge size={15} />}
          metric={cpu.averageFrequency}
          decimals={0}
          customValue={
            cpu.averageFrequency.availability === 'Available' && cpu.averageFrequency.value !== null
              ? cpu.averageFrequency.value >= 1000
                ? formatNumberLocale(cpu.averageFrequency.value / 1000, 2, locale)
                : formatNumberLocale(Math.round(cpu.averageFrequency.value), 0, locale)
              : '--'
          }
          customUnit={
            cpu.averageFrequency.availability === 'Available' && cpu.averageFrequency.value !== null
              ? cpu.averageFrequency.value >= 1000
                ? 'GHz'
                : 'MHz'
              : undefined
          }
          footerText={shortDataSource(cpu.averageFrequency.dataSource)}
        />
        {cap.showPackagePowerCard && (
          <TelemetryMetricCard
            label={t('hw.cpu.powerLabel')}
            subtitle={t('hw.cpu.powerSub')}
            icon={<Zap size={15} />}
            metric={cpu.packagePower}
            decimals={1}
            footerText={
              cpu.packagePower.availability === 'Available'
                ? shortDataSource(cpu.packagePower.dataSource)
                : isAdvancedMode
                  ? t('hw.cpu.unavailableAdvancedMsr')
                  : t('hw.cpu.kernelMsrRequired')
            }
          />
        )}
      </section>

      {/* CPU Temperature History — shown only when sensor is supported or historical points exist */}
      {cap.showTemperatureChart && (
        <TemperatureHistoryChart
          title={t('hw.cpu.tempHistoryTitle')}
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
          primaryStatsLabel={inv.name}
          unit="°C"
          emptyDataMessage={
            !hasTempData
              ? isAdvancedMode
                ? t('hw.cpu.tempEmptyAdvanced')
                : t('hw.cpu.tempEmptyStandard')
              : undefined
          }
        />
      )}

      {/* Compact Core / Logical Processor Utilization Grid */}
      <section className="vergil-panel">
        <div className="vergil-panel-header" style={{ flexWrap: 'wrap' }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <Cpu size={15} color="#8B949E" />
            <h3 className="vergil-panel-title">
              {coreMode === 'physical'
                ? t('hw.cpu.coreGridPhysical', { count: cpu.physicalCores.length })
                : t('hw.cpu.coreGridLogical', { count: cpu.logicalProcessors.length })}
            </h3>
          </div>

          <div className="vergil-tabs" role="tablist" aria-label={t('hw.cpu.utilLabel')}>
            <button
              type="button"
              role="tab"
              aria-selected={coreMode === 'physical'}
              className={`vergil-tab ${coreMode === 'physical' ? 'active' : ''}`}
              style={{ padding: '3px 9px', fontSize: '12px' }}
              onClick={() => setCoreMode('physical')}
            >
              {t('hw.cpu.tabPhysical', { count: inv.physicalCoreCount })}
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={coreMode === 'logical'}
              className={`vergil-tab ${coreMode === 'logical' ? 'active' : ''}`}
              style={{ padding: '3px 9px', fontSize: '12px' }}
              onClick={() => setCoreMode('logical')}
            >
              {t('hw.cpu.tabLogical', { count: inv.logicalProcessorCount })}
            </button>
          </div>
        </div>

        {((coreMode === 'physical' && !hasPerCoreFreq) || (coreMode === 'logical' && !hasPerLogicalFreq)) && (
          <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)', marginBottom: '10px' }}>
            {t('hw.cpu.globalFreqOnlyNote')}
          </div>
        )}

        <div className="vergil-core-grid">
          {coreMode === 'physical'
            ? cpu.physicalCores.map((core) => {
                const val = core.utilization.value;
                return (
                  <div key={core.physicalCoreIndex} className="vergil-core-tile">
                    <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: '4px' }}>
                      <span className="font-mono" style={{ fontSize: '11px', color: 'var(--text-secondary)' }}>
                        {t('hw.cpu.coreLabel', { index: core.physicalCoreIndex })}
                      </span>
                      <span className="tabular-nums" style={{ fontSize: '12px', fontWeight: 600 }}>
                        {formatMetricNumber(core.utilization, 0, unitSystem, locale)}%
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
                      {core.frequency.availability === 'Available' && core.frequency.value !== null
                        ? ` · ${formatFrequency(core.frequency.value, locale)}`
                        : ''}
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
                        {formatMetricNumber(lp.utilization, 0, unitSystem, locale)}%
                      </span>
                    </div>
                    <div className="vergil-progress-track" style={{ marginTop: '4px', height: '4px' }}>
                      <div
                        className="vergil-progress-fill"
                        style={{ width: `${val !== null ? Math.max(0, Math.min(100, val)) : 0}%` }}
                      />
                    </div>
                    <div className="font-mono" style={{ fontSize: '10px', color: 'var(--text-muted)', marginTop: '3px' }}>
                      {t('hw.cpu.coreLabel', { index: lp.physicalCoreIndex })}
                      {lp.frequency.availability === 'Available' && lp.frequency.value !== null
                        ? ` · ${formatFrequency(lp.frequency.value, locale)}`
                        : ''}
                    </div>
                  </div>
                );
              })}
        </div>
      </section>

      {/* Progressive Disclosure: Advanced Processor Details & Sensor Provenance */}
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
              <div style={{ fontSize: '13.5px', fontWeight: 600 }}>{t('hw.cpu.advTitle')}</div>
              <div style={{ fontSize: '12px', color: 'var(--text-secondary)', marginTop: '2px' }}>
                {t('hw.cpu.advSub')}
              </div>
            </div>
          </div>
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            {cap.unsupportedSensors.length > 0 && (
              <StatusBadge
                label={t('hw.cap.unsupportedCount', { count: cap.unsupportedSensors.length })}
                tone="neutral"
              />
            )}
            <span style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
              {advancedOpen ? t('common.collapse') : t('common.expand')}
            </span>
          </div>
        </button>

        {advancedOpen && (
          <div style={{ padding: '14px 16px 16px', borderTop: '1px solid var(--border-muted)', display: 'flex', flexDirection: 'column', gap: '12px' }}>
            <div className="vergil-kv-grid">
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.cpu.model')}</span>
                <span className="vergil-kv-value">{inv.name}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.cpu.mfgArch')}</span>
                <span className="vergil-kv-value font-mono">{inv.manufacturer} · {inv.architecture}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.cpu.cache')}</span>
                <span className="vergil-kv-value font-mono">
                  {inv.l1CacheKB ? formatBytesCompact(inv.l1CacheKB * 1024, unitSystem, locale) : '--'} /{' '}
                  {inv.l2CacheKB ? formatBytesCompact(inv.l2CacheKB * 1024, unitSystem, locale) : '--'} /{' '}
                  {inv.l3CacheKB ? formatBytesCompact(inv.l3CacheKB * 1024, unitSystem, locale) : '--'}
                </span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.cpu.socketVirt')}</span>
                <span className="vergil-kv-value font-mono">
                  {inv.socketDesignation ?? t('common.unavailable')} ·{' '}
                  {inv.virtualizationSupported === null
                    ? t('hw.cpu.virtNa')
                    : inv.virtualizationSupported
                      ? t('hw.cpu.virtEnabled')
                      : t('hw.cpu.virtDisabled')}
                </span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.cpu.utilSource')}</span>
                <span className="vergil-kv-value">{cpu.overallUtilization.dataSource}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.cpu.freqSource')}</span>
                <span className="vergil-kv-value">{cpu.averageFrequency.dataSource}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.cpu.tempProvenance')}</span>
                <span className="vergil-kv-value">
                  {availabilityLabel(cpu.temperature.availability, language)} — {localizeRuntimeText(language, cpu.temperature.reason ?? cpu.temperature.dataSource)}
                </span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.cpu.powerProvenance')}</span>
                <span className="vergil-kv-value">
                  {availabilityLabel(cpu.packagePower.availability, language)} — {localizeRuntimeText(language, cpu.packagePower.reason ?? cpu.packagePower.dataSource)}
                </span>
              </div>
            </div>

            {cap.unsupportedSensors.length > 0 && (
              <div className="vergil-subpanel">
                <div style={{ fontSize: '12px', fontWeight: 600, marginBottom: '4px' }}>
                  {t('hw.cap.unsupportedTitle')}
                </div>
                <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)', marginBottom: '8px' }}>
                  {t('hw.cap.unsupportedSub')}
                </div>
                <div style={{ display: 'flex', flexDirection: 'column', gap: '4px', fontSize: '11.5px', color: 'var(--text-secondary)' }}>
                  {cap.unsupportedSensors.map((item) => (
                    <div key={item.key}>
                      <strong>{t(item.labelKey as Parameters<typeof t>[0])}:</strong>{' '}
                      {localizeRuntimeText(language, item.metric.reason ?? item.metric.dataSource)}
                    </div>
                  ))}
                </div>
              </div>
            )}
          </div>
        )}
      </section>
    </>
  );
}
