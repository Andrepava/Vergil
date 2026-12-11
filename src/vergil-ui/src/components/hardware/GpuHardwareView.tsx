import { useEffect, useState } from 'react';
import { Activity, ChevronDown, ChevronRight, Fan, Gauge, HardDrive, Thermometer, Zap } from 'lucide-react';
import type {
  GpuAdapterKind,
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
import { adaptiveGridClass, getGpuCapabilitySummary } from '../../utils/sensorCapabilities';
import { resolveGpuVerifiedPersistentId, resolveSelectedGpuBinding } from '../../utils/historyRequestController';
import {
  availabilityLabel,
  availabilityTone,
  formatBytesGiB,
  formatMetricWithUnit,
  shortDataSource
} from '../../utils/formatters';

interface GpuHardwareViewProps {
  snapshot: TelemetrySnapshotEnvelope;
  isAdvancedMode: boolean;
  selectedRange: HistoryRange;
  onSelectRange: (range: HistoryRange) => void;
  historyPoints: HistorySamplePoint[];
  isRangeAvailable: boolean;
  rangeUnavailableReason?: string | null;
  rangeStats: Record<string, MetricSessionStats>;
}

export function GpuHardwareView({
  snapshot,
  isAdvancedMode,
  selectedRange,
  onSelectRange,
  historyPoints,
  isRangeAvailable,
  rangeUnavailableReason,
  rangeStats
}: GpuHardwareViewProps) {
  const { t, language, locale, unitSystem } = useI18n();
  const selectionKey = (gpu: typeof snapshot.gpus[number]) =>
    resolveGpuVerifiedPersistentId(gpu, snapshot.inventory.gpus.find(inv => inv.deviceId === gpu.deviceId)) ?? gpu.deviceId;
  const [selectedDeviceId, setSelectedDeviceId] = useState<string | null>(() =>
    snapshot.gpus.length === 1 ? selectionKey(snapshot.gpus[0]) : null);
  const [advancedOpen, setAdvancedOpen] = useState(false);

  const gpus = snapshot.gpus;
  const invList = snapshot.inventory.gpus;

  const kindLabel = (kind: GpuAdapterKind): string => {
    if (kind === 'Integrated') return t('hw.gpu.kindIntegrated');
    if (kind === 'Dedicated') return t('hw.gpu.kindDedicated');
    return t('hw.gpu.kindUnknown');
  };

  const binding = resolveSelectedGpuBinding(gpus, invList, selectedDeviceId, historyPoints,
    rangeStats, selectedRange, isRangeAvailable, snapshot.sessionStats);
  const verifiedSelection = binding?.verifiedPersistentId;
  useEffect(() => {
    if (verifiedSelection) setSelectedDeviceId(verifiedSelection);
  }, [verifiedSelection]);

  if (gpus.length === 0 || invList.length === 0) {
    return (
      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <h2 className="vergil-panel-title">{t('hw.gpu.noAdaptersTitle')}</h2>
          <StatusBadge label={t('common.unavailable')} tone="neutral" />
        </div>
        <div className="vergil-empty-state">{t(selectedDeviceId ? 'hw.gpu.selectionUnavailable' : 'hw.gpu.noAdaptersBody')}</div>
      </section>
    );
  }

  if (!binding) {
    return <section className="vergil-panel">
      <p>{t(selectedDeviceId ? 'hw.gpu.selectionUnavailable' : 'hw.gpu.selectAdapter')}</p>
      {gpus.map(item => <button key={item.deviceId} className="vergil-tab"
        onClick={() => setSelectedDeviceId(selectionKey(item))}>{item.name} {item.pciBusId}</button>)}
    </section>;
  }

  const {
    gpu,
    inv,
    adapterTempStatKey,
    adapterTempAccessor,
    hasAdapterTempData,
    adapterTempStats,
    hasVerifiedPersistentIdentity
  } = binding;

  const vramPercent =
    gpu.dedicatedVramUsed.availability === 'Available' &&
    gpu.dedicatedVramTotal.availability === 'Available' &&
    gpu.dedicatedVramUsed.value !== null &&
    gpu.dedicatedVramTotal.value !== null &&
    gpu.dedicatedVramTotal.value > 0
      ? (gpu.dedicatedVramUsed.value / gpu.dedicatedVramTotal.value) * 100
      : null;

  const isHybridDedicated = inv.adapterKind === 'Dedicated' && snapshot.inventory.isHybridGpuSystem;
  const unavailableVendorFooter = !gpu.passiveMonitoringOnly
    ? t('hw.gpu.footerUnsupportedSensor')
    : isHybridDedicated && !isAdvancedMode
      ? t('hw.gpu.footerDisabledHybrid')
      : t('hw.gpu.footerDisabledVendor');

  const sameRoleCount = gpus.filter((item) => item.adapterKind === gpu.adapterKind).length;
  const legacyRoleStat =
    isRangeAvailable && sameRoleCount === 1
      ? (gpu.adapterKind === 'Dedicated'
          ? rangeStats['gpu:dedicated:temperature']
          : gpu.adapterKind === 'Integrated'
            ? rangeStats['gpu:integrated:temperature']
            : null)
      : null;
  const hasSeparateLegacyRoleHistory =
    Boolean(legacyRoleStat?.isLegacyRoleAggregate && (legacyRoleStat.validSampleCount ?? 0) > 0);
  const isPersistedRange = selectedRange === '24h' || selectedRange === '7d';
  const cap = getGpuCapabilitySummary(gpu, hasAdapterTempData);

  return (
    <>
      <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
        <div>
          <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
            {inv.name}
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            {inv.vendor} · GPU {kindLabel(inv.adapterKind)}
            {inv.driverVersion ? ` · ${t('hw.gpu.driver', { version: inv.driverVersion })}` : ''}
          </p>
        </div>

        <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
          {gpus.length > 1 && (
            <div className="vergil-tabs" role="tablist" aria-label={t('hw.gpu.noAdaptersTitle')}>
              {gpus.map((item, idx) => (
                <button
                  key={item.deviceId}
                  type="button"
                  role="tab"
                  aria-selected={item.deviceId === gpu.deviceId}
                  className={`vergil-tab ${item.deviceId === gpu.deviceId ? 'active' : ''}`}
                  style={{ padding: '4px 10px', fontSize: '12px' }}
                  onClick={() => setSelectedDeviceId(selectionKey(item))}
                >
                  GPU {idx}: {kindLabel(item.adapterKind)}
                  {item.pciBusId ? ` (${item.pciBusId})` : ''}
                </button>
              ))}
            </div>
          )}
          <StatusBadge
            label={gpu.passiveMonitoringOnly ? t('hw.gpu.passiveBadge') : t('hw.gpu.activeBadge')}
            tone={gpu.passiveMonitoringOnly ? (isHybridDedicated ? 'warning' : 'neutral') : 'normal'}
          />
        </div>
      </section>

      {gpu.monitoringLimitationNote && (
        <div className={`vergil-notice ${isHybridDedicated && gpu.passiveMonitoringOnly ? 'warning' : ''}`} role="status">
          <span style={{ color: 'var(--text-secondary)' }}>
            {localizeRuntimeText(language, gpu.monitoringLimitationNote)}
          </span>
        </div>
      )}

      {/* Capability-Aware Primary GPU Metric Cards (reflowed with zero empty spaces) */}
      <section className={adaptiveGridClass(cap.visiblePrimaryCardCount)}>
        {cap.showTemperatureCard && (
          <TelemetryMetricCard
            label={t('hw.gpu.tempLabel')}
            subtitle={t('hw.gpu.tempSub')}
            icon={<Thermometer size={15} />}
            metric={gpu.temperature}
            decimals={1}
            footerText={
              gpu.temperature.availability === 'Available'
                ? shortDataSource(gpu.temperature.dataSource)
                : unavailableVendorFooter
            }
          />
        )}
        <TelemetryMetricCard
          label={t('hw.gpu.utilLabel')}
          subtitle={t('hw.gpu.utilSub')}
          icon={<Activity size={15} />}
          metric={gpu.utilization}
          decimals={1}
          progressPercent={gpu.utilization.value}
          footerText={shortDataSource(gpu.utilization.dataSource)}
        />
        <TelemetryMetricCard
          label={t('hw.gpu.vramLabel')}
          subtitle={
            gpu.dedicatedVramTotal.availability === 'Available'
              ? t('hw.gpu.vramCapacity', { cap: formatMetricWithUnit(gpu.dedicatedVramTotal, 2, unitSystem, locale) })
              : t('hw.gpu.vramSub')
          }
          icon={<HardDrive size={15} />}
          metric={gpu.dedicatedVramUsed}
          decimals={2}
          progressPercent={vramPercent}
          footerText={
            gpu.sharedMemoryUsed.availability === 'Available'
              ? t('hw.gpu.vramShared', { val: formatMetricWithUnit(gpu.sharedMemoryUsed, 2, unitSystem, locale) })
              : shortDataSource(gpu.dedicatedVramUsed.dataSource)
          }
        />
        {cap.showCoreClockCard && (
          <TelemetryMetricCard
            label={t('hw.gpu.coreClockLabel')}
            subtitle={t('hw.gpu.coreClockSub')}
            icon={<Gauge size={15} />}
            metric={gpu.coreFrequency}
            decimals={0}
            footerText={
              gpu.coreFrequency.availability === 'Available'
                ? shortDataSource(gpu.coreFrequency.dataSource)
                : unavailableVendorFooter
            }
          />
        )}
      </section>

      {/* Per-Adapter Temperature History — strictly keyed by physical adapter DeviceId (V-19) */}
      {cap.showTemperatureChart && (
        <TemperatureHistoryChart
          title={t('hw.gpu.tempHistoryTitle', { kind: kindLabel(inv.adapterKind) })}
          selectedRange={selectedRange}
          onSelectRange={onSelectRange}
          points={historyPoints}
          isRangeAvailable={isRangeAvailable}
          unavailableReason={rangeUnavailableReason}
          series={[
            {
              key: adapterTempStatKey,
              label: inv.pciBusId ? `${inv.name} (${inv.pciBusId})` : inv.name,
              color: inv.adapterKind === 'Dedicated' ? '#D29922' : '#3FB950',
              accessor: adapterTempAccessor
            }
          ]}
          primaryStats={adapterTempStats}
          primaryStatsLabel={inv.pciBusId ? `${inv.name} (${inv.pciBusId})` : inv.name}
          unit="°C"
          emptyDataMessage={
            isPersistedRange && !hasVerifiedPersistentIdentity
              ? t('hw.gpu.sessionOnlyHistoryNote', { name: inv.name, range: selectedRange })
              : hasSeparateLegacyRoleHistory
                ? t('hw.gpu.legacyHistoryNote', { name: inv.name, range: selectedRange })
                : t('hw.gpu.tempHistoryEmpty', { name: inv.name, range: selectedRange })
          }
        />
      )}

      {/* Secondary GPU Sensors Panel — hidden when all extended sensors are confirmed unsupported */}
      {cap.showExtendedPanel && (
        <section className="vergil-panel">
          <div className="vergil-panel-header">
            <h3 className="vergil-panel-title">{t('hw.gpu.extendedTitle')}</h3>
            <span style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
              {t('hw.gpu.extendedSub')}
            </span>
          </div>

          <div className={adaptiveGridClass(cap.visibleExtendedCount)}>
            {cap.showHotspotCard && (
              <div className="vergil-kv-card" title={localizeRuntimeText(language, gpu.hotspotTemperature.reason) || undefined}>
                <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                  <span className="vergil-kv-label">{t('hw.gpu.hotspot')}</span>
                  <Thermometer size={13} color="#8B949E" />
                </div>
                <div className="tabular-nums" style={{ fontSize: '18px', fontWeight: 600, marginTop: '6px' }}>
                  {formatMetricWithUnit(gpu.hotspotTemperature, 1, unitSystem, locale)}
                </div>
                <div style={{ marginTop: '6px' }}>
                  <StatusBadge
                    label={availabilityLabel(gpu.hotspotTemperature.availability, language)}
                    tone={availabilityTone(gpu.hotspotTemperature.availability)}
                  />
                </div>
              </div>
            )}

            {cap.showMemoryClockCard && (
              <div className="vergil-kv-card" title={localizeRuntimeText(language, gpu.memoryFrequency.reason) || undefined}>
                <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                  <span className="vergil-kv-label">{t('hw.gpu.memClock')}</span>
                  <Gauge size={13} color="#8B949E" />
                </div>
                <div className="tabular-nums" style={{ fontSize: '18px', fontWeight: 600, marginTop: '6px' }}>
                  {formatMetricWithUnit(gpu.memoryFrequency, 0, unitSystem, locale)}
                </div>
                <div style={{ marginTop: '6px' }}>
                  <StatusBadge
                    label={availabilityLabel(gpu.memoryFrequency.availability, language)}
                    tone={availabilityTone(gpu.memoryFrequency.availability)}
                  />
                </div>
              </div>
            )}

            {cap.showPowerCard && (
              <div className="vergil-kv-card" title={localizeRuntimeText(language, gpu.power.reason) || undefined}>
                <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                  <span className="vergil-kv-label">{t('hw.gpu.power')}</span>
                  <Zap size={13} color="#8B949E" />
                </div>
                <div className="tabular-nums" style={{ fontSize: '18px', fontWeight: 600, marginTop: '6px' }}>
                  {formatMetricWithUnit(gpu.power, 1, unitSystem, locale)}
                </div>
                <div style={{ marginTop: '6px' }}>
                  <StatusBadge
                    label={availabilityLabel(gpu.power.availability, language)}
                    tone={availabilityTone(gpu.power.availability)}
                  />
                </div>
              </div>
            )}

            {cap.showFanSpeedCard && (
              <div className="vergil-kv-card" title={localizeRuntimeText(language, gpu.fanSpeed.reason) || undefined}>
                <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                  <span className="vergil-kv-label">{t('hw.gpu.fanSpeed')}</span>
                  <Fan size={13} color="#8B949E" />
                </div>
                <div className="tabular-nums" style={{ fontSize: '18px', fontWeight: 600, marginTop: '6px' }}>
                  {formatMetricWithUnit(gpu.fanSpeed, 0, unitSystem, locale)}
                </div>
                <div style={{ marginTop: '6px' }}>
                  <StatusBadge
                    label={availabilityLabel(gpu.fanSpeed.availability, language)}
                    tone={availabilityTone(gpu.fanSpeed.availability)}
                  />
                </div>
              </div>
            )}
          </div>
        </section>
      )}

      {/* Progressive Disclosure: Advanced GPU Details & Unsupported Sensor Provenance */}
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
              <div style={{ fontSize: '13.5px', fontWeight: 600 }}>{t('hw.gpu.advTitle')}</div>
              <div style={{ fontSize: '12px', color: 'var(--text-secondary)', marginTop: '2px' }}>
                {t('hw.gpu.advSub')}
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
                <span className="vergil-kv-label">{t('hw.gpu.adapterModel')}</span>
                <span className="vergil-kv-value">{inv.name}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.gpu.adapterRole')}</span>
                <span className="vergil-kv-value">{inv.vendor} ({kindLabel(inv.adapterKind)})</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.gpu.driverDate')}</span>
                <span className="vergil-kv-value font-mono">
                  {inv.driverVersion ?? t('common.unavailable')}
                  {inv.driverDate ? ` (${inv.driverDate})` : ''}
                </span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.gpu.vramCapDetail')}</span>
                <span className="vergil-kv-value font-mono">{formatBytesGiB(inv.dedicatedVramBytes, 2, unitSystem, locale)}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.gpu.sharedPool')}</span>
                <span className="vergil-kv-value font-mono">{formatBytesGiB(inv.sharedSystemMemoryBytes, 2, unitSystem, locale)}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.gpu.sharedInUse')}</span>
                <span className="vergil-kv-value font-mono">{formatMetricWithUnit(gpu.sharedMemoryUsed, 2, unitSystem, locale)}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.gpu.luid')}</span>
                <span className="vergil-kv-value font-mono">{inv.luid ?? t('common.unavailable')}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.gpu.pciBusId')}</span>
                <span className="vergil-kv-value font-mono">{gpu.pciBusId ?? inv.pciBusId ?? t('common.unavailable')}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.gpu.deviceId')}</span>
                <span className="vergil-kv-value font-mono" style={{ wordBreak: 'break-all' }}>{gpu.deviceId}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.gpu.activeSources')}</span>
                <span className="vergil-kv-value">
                  {gpu.utilization.dataSource}; {gpu.dedicatedVramUsed.dataSource}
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
