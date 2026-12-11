import { useMemo, useState } from 'react';
import {
  ArrowDown,
  ArrowUp,
  BatteryCharging,
  ChevronDown,
  ChevronRight,
  Clock,
  Fan,
  Network,
  Plug,
  Search,
  Thermometer,
  Zap
} from 'lucide-react';
import type { ProcessTelemetry, TelemetrySnapshotEnvelope } from '../../types/telemetry';
import { TelemetryMetricCard } from '../TelemetryMetricCard';
import { StatusBadge } from '../StatusBadge';
import { useI18n } from '../../i18n/I18nContext';
import { localizeRuntimeText } from '../../i18n/domainLocalizer';
import { adaptiveGridClass, batteryPackStatusLabel, getCoolingCapabilitySummary } from '../../utils/sensorCapabilities';
import {
  availabilityLabel,
  availabilityTone,
  formatBytesMiB,
  formatDurationSeconds,
  formatLinkSpeedBits,
  formatMetricWithUnit,
  formatNetworkRate,
  formatNumberLocale,
  shortDataSource
} from '../../utils/formatters';

export function CoolingHardwareView({
  snapshot,
  isAdvancedMode
}: {
  snapshot: TelemetrySnapshotEnvelope;
  isAdvancedMode: boolean;
}) {
  const { t, language, locale } = useI18n();
  const [detailsOpen, setDetailsOpen] = useState(false);
  const cooling = snapshot.cooling;
  const cap = getCoolingCapabilitySummary(cooling);

  return (
    <>
      <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
        <div>
          <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
            {t('hw.cooling.title')}
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            {t('hw.cooling.sub')}
          </p>
        </div>
      </section>

      {cap.showFanPanel && (
        <section className="vergil-panel">
          <div className="vergil-panel-header">
            <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
              <Fan size={15} color="#8B949E" />
              <h3 className="vergil-panel-title">{t('hw.cooling.fansTitle')}</h3>
            </div>
            <StatusBadge
              label={t('hw.cooling.fansActive', { count: cap.supportedFans.length })}
              tone="normal"
            />
          </div>

          <div className={adaptiveGridClass(cap.supportedFans.length)}>
            {cap.supportedFans.map((fan) => (
              <TelemetryMetricCard
                key={fan.metric.sensorId}
                label={fan.name}
                subtitle={fan.deviceName}
                icon={<Fan size={15} />}
                metric={fan.metric}
                decimals={0}
                footerText={shortDataSource(fan.metric.dataSource)}
              />
            ))}
          </div>
        </section>
      )}

      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <Thermometer size={15} color="#8B949E" />
            <h3 className="vergil-panel-title">{t('hw.cooling.acpiTitle')}</h3>
          </div>
          <StatusBadge
            label={
              cooling.thermalSensors.length > 0
                ? t('hw.cooling.acpiZones', { count: cooling.thermalSensors.length })
                : t('hw.cooling.acpiNone')
            }
            tone={cooling.thermalSensors.length > 0 ? 'normal' : 'neutral'}
          />
        </div>

        {cooling.thermalSensors.length === 0 ? (
          <div className="vergil-empty-state">{t('hw.cooling.acpiEmpty')}</div>
        ) : (
          <div className={adaptiveGridClass(cooling.thermalSensors.length)}>
            {cooling.thermalSensors.map((sensor) => (
              <TelemetryMetricCard
                key={sensor.metric.sensorId}
                label={sensor.name}
                subtitle={t('hw.cooling.acpiSub')}
                icon={<Thermometer size={15} />}
                metric={sensor.metric}
                decimals={1}
                footerText={shortDataSource(sensor.metric.dataSource)}
              />
            ))}
          </div>
        )}
      </section>

      {/* Compact Expandable Technical Details for Unsupported Fan RPM Sensors */}
      <section className="vergil-panel" style={{ padding: 0, overflow: 'hidden' }}>
        <button
          type="button"
          onClick={() => setDetailsOpen((prev) => !prev)}
          aria-expanded={detailsOpen}
          className="vergil-accordion-trigger"
        >
          <div style={{ display: 'flex', alignItems: 'center', gap: '10px' }}>
            {detailsOpen ? <ChevronDown size={16} color="#8B949E" /> : <ChevronRight size={16} color="#8B949E" />}
            <div>
              <div style={{ fontSize: '13.5px', fontWeight: 600 }}>{t('hw.cap.coolingTechTitle')}</div>
              <div style={{ fontSize: '12px', color: 'var(--text-secondary)', marginTop: '2px' }}>
                {t('hw.cap.coolingTechSub')}
              </div>
            </div>
          </div>
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            {!cap.showFanPanel && <StatusBadge label={t('hw.cap.noFansDetected')} tone="neutral" />}
            <span style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
              {detailsOpen ? t('common.collapse') : t('common.expand')}
            </span>
          </div>
        </button>

        {detailsOpen && (
          <div style={{ padding: '14px 16px 16px', borderTop: '1px solid var(--border-muted)', display: 'flex', flexDirection: 'column', gap: '10px', fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.5 }}>
            <div>
              <strong>{t('hw.cooling.fansTitle')}:</strong>{' '}
              {!cap.showFanPanel
                ? isAdvancedMode
                  ? t('hw.cooling.fansEmptyAdvanced')
                  : t('hw.cooling.fansEmptyStandard')
                : t('hw.cooling.fansActive', { count: cap.supportedFans.length })}
            </div>
            {cooling.limitationNote && (
              <div>{localizeRuntimeText(language, cooling.limitationNote)}</div>
            )}
            {cap.unsupportedFans.length > 0 && (
              <div className="vergil-subpanel">
                {cap.unsupportedFans.map((fan) => (
                  <div key={fan.metric.sensorId}>
                    <strong>{fan.name}:</strong> {localizeRuntimeText(language, fan.metric.reason ?? fan.metric.dataSource)}
                    {fan.targetSpeed && fan.targetSpeed.availability === 'Available' && fan.targetSpeed.value !== null && (
                      <span>
                        {' '}
                        ({t('hw.cooling.targetSpeedLabel')}: {formatNumberLocale(Math.round(fan.targetSpeed.value), 0, locale)} {fan.targetSpeed.unit})
                      </span>
                    )}
                  </div>
                ))}
              </div>
            )}
          </div>
        )}
      </section>
    </>
  );
}

export function PowerHardwareView({ snapshot }: { snapshot: TelemetrySnapshotEnvelope }) {
  const { t, language, locale, unitSystem } = useI18n();
  const battery = snapshot.battery;
  const inv = snapshot.inventory.battery;

  if (battery.presenceUnknown) {
    return <section className="vergil-panel"><h2>{t('hardware.tab.battery')}</h2>
      <p>{t('hw.power.presenceUnknown')}</p>
      <p>{t('hw.power.acPower')} · {battery.acAdapterStatus}</p>
      {battery.chargePercent.availability === 'Available' && <p>{formatMetricWithUnit(battery.chargePercent, 0, unitSystem, locale)}</p>}
    </section>;
  }

  if (!battery.hasBattery) {
    return (
      <>
        <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
          <div>
            <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
              {t('hw.power.desktopTitle')}
            </h2>
            <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
              {t('hw.power.desktopSub')}
            </p>
          </div>
          <StatusBadge
            label={battery.acAdapterStatus === 'Connected' ? t('hw.power.acConnected') : t('hw.power.acUnknown')}
            tone="normal"
          />
        </section>

        <section className="vergil-panel">
          <div className="vergil-panel-header">
            <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
              <Plug size={15} color="#3FB950" />
              <h3 className="vergil-panel-title">{t('hw.power.acPower')}</h3>
            </div>
            <StatusBadge label={t('hw.power.noBattery')} tone="neutral" />
          </div>
          <div className="vergil-empty-state" style={{ padding: '24px 16px' }}>
            {t('hw.power.noBatteryDesc')}
          </div>
        </section>
      </>
    );
  }

  const powerBadgeLabel =
    battery.acAdapterStatus === 'Connected'
      ? t('hw.power.acConnected')
      : battery.acAdapterStatus === 'Disconnected'
        ? t('hw.power.onBattery')
        : t('hw.power.acUnknown');

  return (
    <>
      <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
        <div>
          <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
            {inv.name ?? t('hw.power.batteryDefault')}
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            {battery.chargeState}
            {inv.chemistry ? ` · ${inv.chemistry}` : ''}
          </p>
        </div>
        <StatusBadge
          label={powerBadgeLabel}
          tone={battery.acAdapterStatus === 'Connected' ? 'normal' : 'accent'}
        />
      </section>

      <section className="vergil-grid-4">
        <TelemetryMetricCard
          label={t('hw.power.chargeLabel')}
          subtitle={t('hw.power.chargeSub')}
          icon={<BatteryCharging size={15} />}
          metric={battery.chargePercent}
          decimals={0}
          progressPercent={battery.chargePercent.value}
          footerText={shortDataSource(battery.chargePercent.dataSource)}
        />
        <TelemetryMetricCard
          label={t('hw.power.remLabel')}
          subtitle={t('hw.power.remSub')}
          icon={<Clock size={15} />}
          metric={battery.estimatedRemainingTime}
          customValue={
            battery.estimatedRemainingTime.availability === 'Available'
              ? formatDurationSeconds(battery.estimatedRemainingTime.value, language)
              : '--'
          }
          customUnit=""
          footerText={
            battery.estimatedRemainingTime.availability === 'Available'
              ? t('hw.power.whileDischarging')
              : t('hw.power.availWhileDischarging')
          }
        />
        <TelemetryMetricCard
          label={t('hw.power.wearLabel')}
          subtitle={t('hw.power.wearSub')}
          icon={<BatteryCharging size={15} />}
          metric={battery.batteryWear}
          decimals={1}
          footerText={
            battery.fullChargeCapacity.availability === 'Available' &&
            battery.designCapacity.availability === 'Available' &&
            battery.fullChargeCapacity.unit === battery.designCapacity.unit
              ? `${formatNumberLocale(Math.round(battery.fullChargeCapacity.value ?? 0), 0, locale)} / ${formatNumberLocale(Math.round(battery.designCapacity.value ?? 0), 0, locale)} ${battery.designCapacity.unit}`
              : shortDataSource(battery.batteryWear.dataSource)
          }
        />
        <TelemetryMetricCard
          label={t('hw.power.rateLabel')}
          subtitle={t('hw.power.rateSub')}
          icon={<Zap size={15} />}
          metric={battery.powerRate}
          decimals={1}
          footerText={
            battery.powerRate.availability === 'Available'
              ? shortDataSource(battery.powerRate.dataSource)
              : undefined
          }
        />
      </section>

      {battery.measurementLimitationNote && (
        <div className="vergil-notice" role="status">
          <span style={{ color: 'var(--text-secondary)' }}>
            {localizeRuntimeText(language, battery.measurementLimitationNote)}
          </span>
        </div>
      )}

      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <h3 className="vergil-panel-title">{t('hw.power.lifecycleTitle')}</h3>
          <span style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
            {t('hw.power.lifecycleSub')}
          </span>
        </div>
        <div className="vergil-kv-grid">
          <div className="vergil-kv-item">
            <span className="vergil-kv-label">{t('hw.power.designCap')}</span>
            <span className="vergil-kv-value font-mono">{formatMetricWithUnit(battery.designCapacity, 0, unitSystem, locale)}</span>
          </div>
          <div className="vergil-kv-item">
            <span className="vergil-kv-label">{t('hw.power.fullCap')}</span>
            <span className="vergil-kv-value font-mono">{formatMetricWithUnit(battery.fullChargeCapacity, 0, unitSystem, locale)}</span>
          </div>
          <div className="vergil-kv-item">
            <span className="vergil-kv-label">{t('hw.power.estWear')}</span>
            <span className="vergil-kv-value font-mono">{formatMetricWithUnit(battery.batteryWear, 1, unitSystem, locale)}</span>
          </div>
          <div className="vergil-kv-item">
            <span className="vergil-kv-label">{t('hw.power.cycles')}</span>
            <span className="vergil-kv-value font-mono">
              {battery.chargeCycles.availability === 'Available'
                ? formatMetricWithUnit(battery.chargeCycles, 0, unitSystem, locale)
                : availabilityLabel(battery.chargeCycles.availability, language)}
            </span>
          </div>
        </div>
      </section>

      {battery.devices && (battery.devices.length > 1 || battery.hasIncompleteBatteryCoverage) && (
        <section className="vergil-panel">
          <div className="vergil-panel-header">
            <h3 className="vergil-panel-title">{t('hw.power.devicesTitle')}</h3>
            <span style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
              {t('hw.power.devicesSub', { count: battery.detectedBatteryCount ?? battery.devices.length })}
            </span>
          </div>
          <div className="vergil-table-wrap">
            <table className="vergil-table">
              <thead>
                <tr>
                  <th>{t('hw.power.colBattery')}</th>
                  <th>{t('common.status')}</th>
                  <th>{t('hw.power.designCap')}</th>
                  <th>{t('hw.power.fullCap')}</th>
                  <th>{t('hw.power.estWear')}</th>
                  <th>{t('hw.power.rateLabel')}</th>
                </tr>
              </thead>
              <tbody>
                {battery.devices.map((dev) => (
                  <tr key={dev.deviceId} title={dev.observationFailureReason ?? undefined}>
                    <td>
                      <div style={{ fontWeight: 500 }}>{dev.name}</div>
                      <div style={{ fontSize: '11px', color: 'var(--text-secondary)' }}>
                        {dev.deviceId}
                        {dev.chemistry ? ` · ${dev.chemistry}` : ''}
                        {dev.observationFailed && dev.observationFailureReason ? ` · ${dev.observationFailureReason}` : ''}
                      </div>
                    </td>
                    <td>{t(batteryPackStatusLabel(dev))}</td>
                    <td className="font-mono tabular-nums">{formatMetricWithUnit(dev.designCapacity, 0, unitSystem, locale)}</td>
                    <td className="font-mono tabular-nums">{formatMetricWithUnit(dev.fullChargeCapacity, 0, unitSystem, locale)}</td>
                    <td className="font-mono tabular-nums">{formatMetricWithUnit(dev.batteryWear, 1, unitSystem, locale)}</td>
                    <td className="font-mono tabular-nums">{formatMetricWithUnit(dev.powerRate, 1, unitSystem, locale)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </section>
      )}
    </>
  );
}

export function NetworkHardwareView({ snapshot }: { snapshot: TelemetrySnapshotEnvelope }) {
  const { t, locale, unitSystem } = useI18n();
  const [selectedAdapterId, setSelectedAdapterId] = useState<string>('auto');
  const net = snapshot.network;

  const autoPrimary =
    net.interfaces.find((i) => i.deviceId === net.primaryAdapterId) ??
    net.interfaces.find((i) => i.isActive && !i.isVirtual) ??
    net.interfaces.find((i) => i.isActive) ??
    net.interfaces[0];

  const activeInterface =
    selectedAdapterId === 'auto'
      ? autoPrimary
      : net.interfaces.find((i) => i.deviceId === selectedAdapterId) ?? autoPrimary;

  const physicalCount = net.interfaces.filter((i) => !i.isVirtual).length;
  const virtualCount = net.interfaces.filter((i) => i.isVirtual).length;

  return (
    <>
      <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
        <div>
          <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
            {activeInterface ? activeInterface.name : t('hw.net.titleDefault')}
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            {t('hw.net.summary', { physical: physicalCount, virtual: virtualCount })}
          </p>
        </div>

        <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
          {net.interfaces.length > 0 && (
            <select
              className="vergil-select"
              value={selectedAdapterId}
              onChange={(e) => setSelectedAdapterId(e.target.value)}
              aria-label={t('hw.net.selectLabel')}
            >
              <option value="auto">
                {t('hw.net.autoPrimary', { name: autoPrimary ? `: ${autoPrimary.name}` : '' })}
              </option>
              {net.interfaces.map((nic) => (
                <option key={nic.deviceId} value={nic.deviceId}>
                  {nic.name} ({nic.isVirtual ? t('hw.net.virtual') : t('hw.net.physical')} · {nic.connectionStatus})
                </option>
              ))}
            </select>
          )}
          {activeInterface && (
            <StatusBadge
              label={activeInterface.isVirtual ? t('hw.net.virtual') : t('hw.net.physical')}
              tone={activeInterface.isVirtual ? 'neutral' : 'accent'}
            />
          )}
        </div>
      </section>

      {activeInterface && (
        <section className="vergil-grid-4">
          <TelemetryMetricCard
            label={t('hw.net.download')}
            subtitle={activeInterface.name}
            icon={<ArrowDown size={15} />}
            metric={activeInterface.downloadRate}
            customValue={
              activeInterface.downloadRate.availability === 'Available'
                ? formatNetworkRate(activeInterface.downloadRate.value, unitSystem, locale)
                : '--'
            }
            customUnit=""
            footerText={
              activeInterface.hasDefaultRoute
                ? `${activeInterface.interfaceType} · ${t('hw.net.defaultRoute')}`
                : activeInterface.interfaceType
            }
          />
          <TelemetryMetricCard
            label={t('hw.net.upload')}
            subtitle={activeInterface.name}
            icon={<ArrowUp size={15} />}
            metric={activeInterface.uploadRate}
            customValue={
              activeInterface.uploadRate.availability === 'Available'
                ? formatNetworkRate(activeInterface.uploadRate.value, unitSystem, locale)
                : '--'
            }
            customUnit=""
            footerText={
              activeInterface.linkSpeedMbps
                ? t('hw.net.linkSpeed', { speed: formatLinkSpeedBits(activeInterface.linkSpeedMbps, locale) })
                : activeInterface.connectionStatus
            }
          />
          <TelemetryMetricCard
            label={t('hw.net.sessionRx')}
            subtitle={t('hw.net.selectedOnly')}
            icon={<Network size={15} />}
            metric={activeInterface.sessionReceived}
            decimals={2}
            footerText={t('hw.net.sinceStart')}
          />
          <TelemetryMetricCard
            label={t('hw.net.sessionTx')}
            subtitle={t('hw.net.selectedOnly')}
            icon={<Network size={15} />}
            metric={activeInterface.sessionSent}
            decimals={2}
            footerText={t('hw.net.sinceStart')}
          />
        </section>
      )}

      <section className="vergil-panel">
        <div className="vergil-panel-header" style={{ flexWrap: 'wrap' }}>
          <h3 className="vergil-panel-title">{t('hw.net.tableTitle')}</h3>
          <span style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
            {t('hw.net.tableHint')}
          </span>
        </div>

        {net.interfaces.length === 0 ? (
          <div className="vergil-empty-state">{t('hw.net.empty')}</div>
        ) : (
          <div className="vergil-table-wrap">
            <table className="vergil-table">
              <thead>
                <tr>
                  <th>{t('hw.net.colInterface')}</th>
                  <th>{t('hw.net.colKind')}</th>
                  <th>{t('common.status')}</th>
                  <th>{t('hw.net.colLink')}</th>
                  <th>{t('hw.net.colDown')}</th>
                  <th>{t('hw.net.colUp')}</th>
                  <th>{t('hw.net.colSession')}</th>
                </tr>
              </thead>
              <tbody>
                {net.interfaces.map((nic) => {
                  const isSelected = activeInterface?.deviceId === nic.deviceId;
                  return (
                    <tr
                      key={nic.deviceId}
                      className={`vergil-row-selectable ${isSelected ? 'vergil-row-selected' : ''}`}
                      onClick={() => setSelectedAdapterId(nic.deviceId)}
                      title={nic.description}
                    >
                      <td>
                        <div style={{ fontWeight: 500, display: 'flex', alignItems: 'center', gap: '6px', flexWrap: 'wrap' }}>
                          <span>{nic.name}</span>
                          {nic.hasDefaultRoute && <StatusBadge label={t('hw.net.defaultRoute')} tone="accent" />}
                        </div>
                        <div style={{ fontSize: '11px', color: 'var(--text-secondary)' }}>{nic.description}</div>
                      </td>
                      <td>
                        <StatusBadge
                          label={nic.isVirtual ? t('hw.net.virtual') : t('hw.net.physical')}
                          tone={nic.isVirtual ? 'neutral' : 'normal'}
                        />
                      </td>
                      <td>
                        <StatusBadge label={nic.connectionStatus} tone={nic.isActive ? 'normal' : 'neutral'} />
                      </td>
                      <td className="font-mono tabular-nums">
                        {formatLinkSpeedBits(nic.linkSpeedMbps, locale)}
                      </td>
                      <td className="font-mono tabular-nums">
                        {nic.downloadRate.availability === 'Available'
                          ? formatNetworkRate(nic.downloadRate.value, unitSystem, locale)
                          : '--'}
                      </td>
                      <td className="font-mono tabular-nums">
                        {nic.uploadRate.availability === 'Available'
                          ? formatNetworkRate(nic.uploadRate.value, unitSystem, locale)
                          : '--'}
                      </td>
                      <td className="font-mono tabular-nums">
                        {formatMetricWithUnit(nic.sessionReceived, 2, unitSystem, locale)} /{' '}
                        {formatMetricWithUnit(nic.sessionSent, 2, unitSystem, locale)}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        )}
      </section>
    </>
  );
}

type ProcessSortKey = 'name' | 'processId' | 'cpuPercent' | 'workingSetBytes';

export function ProcessesHardwareView({
  processes,
  totalCount,
  inaccessibleCount
}: {
  processes: ProcessTelemetry | null;
  totalCount: number;
  inaccessibleCount: number;
}) {
  const { t, language, locale, unitSystem } = useI18n();
  const [search, setSearch] = useState('');
  const [sortKey, setSortKey] = useState<ProcessSortKey>('workingSetBytes');
  const [sortAsc, setSortAsc] = useState(false);

  const toggleSort = (key: ProcessSortKey) => {
    if (sortKey === key) {
      setSortAsc((prev) => !prev);
    } else {
      setSortKey(key);
      setSortAsc(key === 'name' || key === 'processId');
    }
  };

  const filtered = useMemo(() => {
    const list = processes?.processes ?? [];
    const q = search.trim().toLowerCase();
    const matches = q
      ? list.filter((p) => p.name.toLowerCase().includes(q) || String(p.processId).includes(q))
      : list;

    return [...matches].sort((a, b) => {
      let cmp = 0;
      switch (sortKey) {
        case 'name':
          cmp = a.name.localeCompare(b.name);
          break;
        case 'processId':
          cmp = a.processId - b.processId;
          break;
        case 'cpuPercent':
          cmp = (a.cpuPercent ?? -1) - (b.cpuPercent ?? -1);
          break;
        case 'workingSetBytes':
          cmp = (a.workingSetBytes ?? -1) - (b.workingSetBytes ?? -1);
          break;
      }
      return sortAsc ? cmp : -cmp;
    });
  }, [processes, search, sortKey, sortAsc]);

  return (
    <>
      <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
        <div>
          <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
            {t('hw.proc.title')}
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            {t('hw.proc.summary', {
              total: formatNumberLocale(totalCount, 0, locale),
              inaccessible: formatNumberLocale(inaccessibleCount, 0, locale)
            })}
          </p>
        </div>
        <span title={t('hw.proc.readOnlyTip')}>
          <StatusBadge label={t('hw.proc.readOnly')} tone="accent" />
        </span>
      </section>

      <section className="vergil-panel">
        <div className="vergil-panel-header" style={{ flexWrap: 'wrap' }}>
          <div style={{ position: 'relative', flex: '1 1 260px', maxWidth: '380px' }}>
            <Search
              size={14}
              color="#8B949E"
              style={{ position: 'absolute', left: '10px', top: '50%', transform: 'translateY(-50%)', pointerEvents: 'none' }}
            />
            <input
              type="text"
              className="vergil-input"
              style={{ width: '100%', paddingLeft: '32px' }}
              placeholder={t('hw.proc.searchPlaceholder')}
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              aria-label={t('hw.proc.searchPlaceholder')}
            />
          </div>

          <span className="font-mono" style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
            {t('hw.proc.showing', {
              shown: formatNumberLocale(filtered.length, 0, locale),
              total: formatNumberLocale(processes?.processes.length ?? 0, 0, locale)
            })}
          </span>
        </div>

        {!processes ? (
          <div className="vergil-empty-state">{t('hw.proc.loading')}</div>
        ) : filtered.length === 0 ? (
          <div className="vergil-empty-state">{t('hw.proc.emptyMatch', { query: search })}</div>
        ) : (
          <div className="vergil-table-wrap" style={{ maxHeight: '520px', overflowY: 'auto' }}>
            <table className="vergil-table">
              <thead>
                <tr>
                  <th>
                    <button type="button" className="vergil-sort-btn" onClick={() => toggleSort('name')}>
                      {t('hw.proc.colName')} {sortKey === 'name' ? (sortAsc ? '↑' : '↓') : ''}
                    </button>
                  </th>
                  <th>
                    <button type="button" className="vergil-sort-btn" onClick={() => toggleSort('processId')}>
                      {t('hw.proc.colPid')} {sortKey === 'processId' ? (sortAsc ? '↑' : '↓') : ''}
                    </button>
                  </th>
                  <th>
                    <button type="button" className="vergil-sort-btn" onClick={() => toggleSort('cpuPercent')}>
                      {t('hw.proc.colCpu')} {sortKey === 'cpuPercent' ? (sortAsc ? '↑' : '↓') : ''}
                    </button>
                  </th>
                  <th>
                    <button type="button" className="vergil-sort-btn" onClick={() => toggleSort('workingSetBytes')}>
                      {t('hw.proc.colMemory')} {sortKey === 'workingSetBytes' ? (sortAsc ? '↑' : '↓') : ''}
                    </button>
                  </th>
                  <th>{t('hw.proc.colStatus')}</th>
                </tr>
              </thead>
              <tbody>
                {filtered.map((proc) => (
                  <tr key={`${proc.processId}-${proc.name}`} title={proc.note ?? undefined}>
                    <td style={{ fontWeight: 500 }}>{proc.name}</td>
                    <td className="font-mono tabular-nums">{proc.processId}</td>
                    <td className="font-mono tabular-nums">
                      {proc.cpuAvailability === 'Available' && proc.cpuPercent !== null
                        ? `${formatNumberLocale(proc.cpuPercent, 1, locale)}%`
                        : '--'}
                    </td>
                    <td className="font-mono tabular-nums">
                      {proc.memoryAvailability === 'Available' && proc.workingSetBytes !== null
                        ? formatBytesMiB(proc.workingSetBytes, unitSystem, locale)
                        : '--'}
                    </td>
                    <td>
                      <StatusBadge
                        label={availabilityLabel(proc.cpuAvailability, language)}
                        tone={proc.cpuAvailability === 'Available' ? 'normal' : availabilityTone(proc.cpuAvailability)}
                      />
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </section>
    </>
  );
}
