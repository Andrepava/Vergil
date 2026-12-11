import { storageEvidence } from '../../utils/sensorCapabilities';
import { useState } from 'react';
import {
  Activity,
  ChevronDown,
  ChevronRight,
  HardDrive,
  HeartPulse,
  MemoryStick,
  ShieldCheck,
  Thermometer
} from 'lucide-react';
import type { TelemetrySnapshotEnvelope } from '../../types/telemetry';
import { TelemetryMetricCard } from '../TelemetryMetricCard';
import { StatusBadge, type BadgeTone } from '../StatusBadge';
import { useI18n } from '../../i18n/I18nContext';
import {
  availabilityLabel,
  availabilityTone,
  convertMetricForDisplay,
  formatBytesBinaryExplicit,
  formatBytesDecimalExplicit,
  formatBytesGiB,
  formatMetricWithUnit,
  formatNumberLocale,
  shortDataSource
} from '../../utils/formatters';

export function MemoryHardwareView({ snapshot }: { snapshot: TelemetrySnapshotEnvelope }) {
  const { t, locale, unitSystem } = useI18n();
  const [advancedOpen, setAdvancedOpen] = useState(false);
  const inv = snapshot.inventory.memory;
  const mem = snapshot.memory;

  const primaryMod = inv.modules.find((m) => m.memoryType && m.memoryType !== 'Unknown') ?? inv.modules[0];
  const primaryType =
    primaryMod?.memoryType && primaryMod.memoryType !== 'Unknown'
      ? primaryMod.memoryType
      : t('hw.mem.physicalRam');
  const primarySpeedText =
    primaryMod?.configuredSpeed
      ? `${formatNumberLocale(primaryMod.configuredSpeed, 0, locale)} ${primaryMod.speedUnit}`
      : null;

  const installedBytes = inv.installedPhysicalBytes;
  const osVisibleBytes = inv.totalPhysicalBytes;
  const hardwareReservedBytes =
    installedBytes !== null && installedBytes > osVisibleBytes
      ? installedBytes - osVisibleBytes
      : null;

  return (
    <>
      <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
        <div>
          <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
            {t('hw.mem.title', {
              size: installedBytes !== null
                ? formatBytesGiB(installedBytes, 1, unitSystem, locale)
                : formatBytesGiB(osVisibleBytes, 1, unitSystem, locale)
            })}
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            {primaryType}
            {primarySpeedText ? ` · ${primarySpeedText}` : ''}
            {inv.modules.length > 0
              ? ` · ${t('hw.mem.slotsPopulated', {
                  used: inv.modules.length,
                  total: inv.totalSlotCount ? ` / ${inv.totalSlotCount}` : ''
                })}`
              : ''}
            {installedBytes !== null && hardwareReservedBytes !== null && hardwareReservedBytes > 64 * 1024 * 1024
              ? ` · ${t('hw.mem.osVisibleSuffix', { size: formatBytesGiB(osVisibleBytes, 2, unitSystem, locale) })}`
              : ''}
          </p>
        </div>
      </section>

      <section className="vergil-grid-4">
        <TelemetryMetricCard
          label={t('hw.mem.usedLabel')}
          subtitle={t('hw.mem.usedSub')}
          icon={<MemoryStick size={15} />}
          metric={mem.usedMemory}
          decimals={2}
          progressPercent={mem.utilization.value}
          footerText={shortDataSource(mem.usedMemory.dataSource)}
        />
        <TelemetryMetricCard
          label={t('hw.mem.availLabel')}
          subtitle={t('hw.mem.availSub')}
          icon={<MemoryStick size={15} />}
          metric={mem.availableMemory}
          decimals={2}
          footerText={shortDataSource(mem.availableMemory.dataSource)}
        />
        <TelemetryMetricCard
          label={t('hw.mem.utilLabel')}
          subtitle={t('hw.mem.utilSub')}
          icon={<Activity size={15} />}
          metric={mem.utilization}
          decimals={1}
          progressPercent={mem.utilization.value}
          footerText={shortDataSource(mem.utilization.dataSource)}
        />
        <TelemetryMetricCard
          label={t('hw.mem.osVisibleLabel')}
          subtitle={
            installedBytes !== null
              ? t('hw.mem.installedSub', { size: formatBytesGiB(installedBytes, 1, unitSystem, locale) })
              : t('hw.mem.usableSub')
          }
          icon={<MemoryStick size={15} />}
          metric={mem.totalMemory}
          decimals={2}
          footerText={primarySpeedText ? `${primaryType} · ${primarySpeedText}` : primaryType}
        />
      </section>

      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <h3 className="vergil-panel-title">{t('hw.mem.modulesTitle')}</h3>
          <StatusBadge
            label={
              inv.modules.length > 0
                ? t('hw.mem.modulesCount', { count: inv.modules.length })
                : t('common.unavailable')
            }
            tone={inv.modules.length > 0 ? 'normal' : 'neutral'}
          />
        </div>

        {inv.modules.length === 0 ? (
          <div className="vergil-empty-state">
            {inv.modulesLimitationNote ?? t('hw.mem.modulesEmpty')}
          </div>
        ) : (
          <div className="vergil-table-wrap">
            <table className="vergil-table">
              <thead>
                <tr>
                  <th>{t('hw.mem.colBank')}</th>
                  <th>{t('hw.mem.colLocator')}</th>
                  <th>{t('hw.mem.colCapacity')}</th>
                  <th>{t('hw.mem.colType')}</th>
                  <th>{t('hw.mem.colRate')}</th>
                  <th>{t('hw.mem.colFormFactor')}</th>
                  <th>{t('hw.mem.colMfg')}</th>
                </tr>
              </thead>
              <tbody>
                {inv.modules.map((mod, idx) => (
                  <tr key={`${mod.bankLabel ?? 'bank'}-${mod.deviceLocator}-${idx}`}>
                    <td className="font-mono">{mod.bankLabel ?? t('common.unavailable')}</td>
                    <td className="font-mono">{mod.deviceLocator}</td>
                    <td className="font-mono tabular-nums">{formatBytesGiB(mod.capacityBytes, 1, unitSystem, locale)}</td>
                    <td>{mod.memoryType}</td>
                    <td className="font-mono tabular-nums">
                      {mod.configuredSpeed
                        ? `${formatNumberLocale(mod.configuredSpeed, 0, locale)} ${mod.speedUnit}`
                        : t('common.unavailable')}
                    </td>
                    <td>{mod.formFactor ?? t('common.unavailable')}</td>
                    <td>{mod.manufacturer ?? t('common.unavailable')}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </section>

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
              <div style={{ fontSize: '13.5px', fontWeight: 600 }}>{t('hw.mem.advTitle')}</div>
              <div style={{ fontSize: '12px', color: 'var(--text-secondary)', marginTop: '2px' }}>
                {t('hw.mem.advSub')}
              </div>
            </div>
          </div>
          <span style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
            {advancedOpen ? t('common.collapse') : t('common.expand')}
          </span>
        </button>

        {advancedOpen && (
          <div style={{ padding: '14px 16px 16px', borderTop: '1px solid var(--border-muted)' }}>
            <div className="vergil-kv-grid">
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.mem.physInstalled')}</span>
                <span className="vergil-kv-value font-mono">
                  {installedBytes !== null ? formatBytesGiB(installedBytes, 2, unitSystem, locale) : t('common.unavailable')}
                </span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.mem.osVisiblePhys')}</span>
                <span className="vergil-kv-value font-mono">{formatBytesGiB(osVisibleBytes, 2, unitSystem, locale)}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.mem.hwReserved')}</span>
                <span className="vergil-kv-value font-mono">
                  {hardwareReservedBytes !== null
                    ? formatBytesGiB(hardwareReservedBytes, 2, unitSystem, locale)
                    : t('common.unavailable')}
                </span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.mem.totalSlots')}</span>
                <span className="vergil-kv-value font-mono">{inv.totalSlotCount ?? t('common.unavailable')}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.mem.sources')}</span>
                <span className="vergil-kv-value">GlobalMemoryStatusEx &amp; Win32_PhysicalMemory (SMBIOS)</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">{t('hw.mem.dimmThermal')}</span>
                <span className="vergil-kv-value">{t('hw.mem.dimmThermalNote')}</span>
              </div>
            </div>
          </div>
        )}
      </section>
    </>
  );
}

export function StorageHardwareView({ snapshot }: { snapshot: TelemetrySnapshotEnvelope }) {
  const { t, language, locale, unitSystem } = useI18n();
  const [selectedDriveIdx, setSelectedDriveIdx] = useState(0);
  const [advancedOpen, setAdvancedOpen] = useState(false);

  const drives = snapshot.storage.physicalDrives;
  const invDrives = snapshot.inventory.storage.physicalDrives;
  const volumes = snapshot.storage.logicalVolumes;

  const safeIdx = drives.length > 0 ? Math.min(selectedDriveIdx, drives.length - 1) : 0;
  const activeDrive = drives[safeIdx];
  const activeInvDrive = invDrives.find(drive => drive.deviceId === activeDrive?.deviceId);
  const evidence = activeDrive ? storageEvidence(activeDrive) : null;

  const osHealthTone = (summary: string): BadgeTone => {
    if (summary === 'Healthy') return 'normal';
    if (summary === 'Warning' || summary === 'Unhealthy') return 'warning';
    return 'neutral';
  };

  const ioAvailable =
    activeDrive &&
    activeDrive.readRate.availability === 'Available' &&
    activeDrive.writeRate.availability === 'Available' &&
    activeDrive.readRate.value !== null &&
    activeDrive.writeRate.value !== null;

  const readConv = ioAvailable
    ? convertMetricForDisplay(activeDrive.readRate.value!, activeDrive.readRate.unit || 'MiB/s', unitSystem)
    : null;
  const writeConv = ioAvailable
    ? convertMetricForDisplay(activeDrive.writeRate.value!, activeDrive.writeRate.unit || 'MiB/s', unitSystem)
    : null;

  return (
    <>
      <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
        <div>
          <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
            {activeDrive ? activeDrive.model : t('hw.storage.titleDefault')}
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            {t('hw.storage.summary', { drives: drives.length, volumes: volumes.length })}
            {activeInvDrive?.sizeBytes
              ? ` · ${formatBytesGiB(activeInvDrive.sizeBytes, 1, unitSystem, locale)}`
              : ''}
          </p>
        </div>

        <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
          {drives.length > 1 && (
            <div className="vergil-tabs" role="tablist" aria-label={t('hw.storage.titleDefault')}>
              {drives.map((d, idx) => (
                <button
                  key={d.deviceId}
                  type="button"
                  role="tab"
                  aria-selected={idx === safeIdx}
                  className={`vergil-tab ${idx === safeIdx ? 'active' : ''}`}
                  style={{ padding: '4px 10px', fontSize: '12px' }}
                  onClick={() => setSelectedDriveIdx(idx)}
                >
                  {t('hw.storage.diskLabel', { index: d.driveIndex })}: {d.mediaType}
                </button>
              ))}
            </div>
          )}
        </div>
      </section>

      {activeDrive && (
        <section className="vergil-grid-4">
          <TelemetryMetricCard
            label={t('hw.storage.winHealthLabel')}
            subtitle={t('hw.storage.winHealthSub')}
            icon={<ShieldCheck size={15} />}
            customValue={evidence?.windowsStatus ?? t('common.unavailable')}
            customBadgeLabel={t('hw.storage.winHealthBadge')}
            customBadgeTone={osHealthTone(evidence?.windowsStatus ?? t('common.unavailable'))}
            footerText={activeDrive.nvmeHealth
              ? t('hw.storage.combinedHealth', { status: activeDrive.healthSummary })
              : t('hw.storage.winHealthFooter')}
            tooltipText={t('hw.storage.winHealthTooltip')}
          />
          <TelemetryMetricCard
            label={t('hw.storage.lifeLabel')}
            subtitle={t('hw.storage.lifeSub')}
            icon={<HeartPulse size={15} />}
            metric={activeDrive.health}
            decimals={0}
            footerText={
              activeDrive.health.availability === 'Available'
                ? shortDataSource(activeDrive.health.dataSource)
                : t('hw.storage.lifeUnavailable')
            }
          />
          <TelemetryMetricCard
            label={t('hw.storage.tempLabel')}
            subtitle={`${activeDrive.mediaType} · ${t('hw.storage.diskLabel', { index: activeDrive.driveIndex })}`}
            icon={<Thermometer size={15} />}
            metric={activeDrive.temperature}
            decimals={1}
            footerText={
              activeDrive.temperature.availability === 'Available'
                ? shortDataSource(activeDrive.temperature.dataSource)
                : t('hw.storage.tempUnavailable')
            }
          />
          <TelemetryMetricCard
            label={t('hw.storage.ioLabel')}
            subtitle={t('hw.storage.ioSub')}
            icon={<Activity size={15} />}
            metric={activeDrive.readRate}
            decimals={1}
            customValue={
              readConv && writeConv
                ? `${formatNumberLocale(readConv.value, 1, locale)} / ${formatNumberLocale(writeConv.value, 1, locale)}`
                : '--'
            }
            customUnit={readConv ? readConv.unit : undefined}
            footerText={shortDataSource(activeDrive.readRate.dataSource)}
          />
        </section>
      )}

      {/* Logical Volumes */}
      <section className="vergil-panel">
        <div className="vergil-panel-header" style={{ flexWrap: 'wrap' }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <HardDrive size={15} color="#8B949E" />
            <h3 className="vergil-panel-title">{t('hw.storage.volumesTitle')}</h3>
          </div>
          <span style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
            {unitSystem === 'decimal'
              ? t('hw.storage.volumesUnitDecimal')
              : t('hw.storage.volumesUnitBinary')}
          </span>
        </div>

        {volumes.length === 0 ? (
          <div className="vergil-empty-state">{t('hw.storage.volumesEmpty')}</div>
        ) : (
          <div className="vergil-table-wrap">
            <table className="vergil-table">
              <thead>
                <tr>
                  <th>{t('hw.storage.colVolume')}</th>
                  <th>{t('hw.storage.colFs')}</th>
                  <th>{t('hw.storage.colDisk')}</th>
                  <th>{t('hw.storage.colUsed')}</th>
                  <th>{t('hw.storage.colAvail')}</th>
                  <th>{t('hw.storage.colTotal')}</th>
                  <th>{t('hw.storage.colUsage')}</th>
                </tr>
              </thead>
              <tbody>
                {volumes.map((vol) => (
                  <tr key={vol.volumeId}>
                    <td>
                      <strong className="font-mono">{vol.driveLetter}</strong>{' '}
                      <span style={{ color: 'var(--text-secondary)' }}>{vol.label}</span>
                    </td>
                    <td className="font-mono">{vol.fileSystem}</td>
                    <td className="font-mono">
                      {vol.physicalDriveIndex !== null
                        ? t('hw.storage.diskLabel', { index: vol.physicalDriveIndex })
                        : t('hw.storage.unmapped')}
                    </td>
                    <td className="font-mono tabular-nums">{formatMetricWithUnit(vol.usedSpace, 1, unitSystem, locale)}</td>
                    <td className="font-mono tabular-nums">{formatMetricWithUnit(vol.availableSpace, 1, unitSystem, locale)}</td>
                    <td className="font-mono tabular-nums">{formatMetricWithUnit(vol.totalCapacity, 1, unitSystem, locale)}</td>
                    <td style={{ minWidth: '130px' }}>
                      <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                        <div className="vergil-progress-track" style={{ flex: 1, marginTop: 0 }}>
                          <div
                            className="vergil-progress-fill"
                            style={{ width: `${vol.utilization.value ?? 0}%` }}
                          />
                        </div>
                        <span className="font-mono tabular-nums" style={{ fontSize: '11.5px', width: '42px', textAlign: 'right' }}>
                          {vol.utilization.value !== null
                            ? `${formatNumberLocale(vol.utilization.value, 0, locale)}%`
                            : '--'}
                        </span>
                      </div>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </section>

      {/* Progressive Disclosure: Physical Drive & SMART Details */}
      {activeDrive && (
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
                <div style={{ fontSize: '13.5px', fontWeight: 600 }}>
                  {t('hw.storage.advTitle', { index: activeDrive.driveIndex })}
                </div>
                <div style={{ fontSize: '12px', color: 'var(--text-secondary)', marginTop: '2px' }}>
                  {t('hw.storage.advSub')}
                </div>
              </div>
            </div>
            <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
              <StatusBadge
                label={evidence?.controllerStatus
                  ? `NVMe SMART · ${t(`hw.storage.controller.${evidence.controllerStatus}`)}`
                  : `Windows Storage · ${availabilityLabel(activeDrive.smartAvailability, language)}`}
                tone={evidence?.controllerStatus && evidence.controllerStatus !== 'available' ? 'neutral' : availabilityTone(activeDrive.smartAvailability)}
              />
              <span style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
                {advancedOpen ? t('common.collapse') : t('common.expand')}
              </span>
            </div>
          </button>

          {advancedOpen && (
            <div style={{ padding: '14px 16px 16px', borderTop: '1px solid var(--border-muted)', display: 'flex', flexDirection: 'column', gap: '14px' }}>
              {activeInvDrive && (
                <div className="vergil-kv-grid">
                  <div className="vergil-kv-item">
                    <span className="vergil-kv-label">{t('hw.storage.colModel')}</span>
                    <span className="vergil-kv-value">{activeInvDrive.model}</span>
                  </div>
                  <div className="vergil-kv-item">
                    <span className="vergil-kv-label">{t('hw.storage.colMediaBus')}</span>
                    <span className="vergil-kv-value font-mono">
                      {activeInvDrive.mediaType} ({activeInvDrive.busType ?? activeInvDrive.interfaceType})
                    </span>
                  </div>
                  <div className="vergil-kv-item">
                    <span className="vergil-kv-label">{t('hw.storage.colRawCap')}</span>
                    <span className="vergil-kv-value font-mono">
                      {formatBytesDecimalExplicit(activeInvDrive.sizeBytes, 2, locale)} /{' '}
                      {formatBytesBinaryExplicit(activeInvDrive.sizeBytes, 1, locale)}
                    </span>
                  </div>
                  <div className="vergil-kv-item">
                    <span className="vergil-kv-label">{t('hw.storage.colHours')}</span>
                    <span className="vergil-kv-value font-mono">
                      {activeDrive.operatingHours.availability === 'Available'
                        ? formatMetricWithUnit(activeDrive.operatingHours, 0, unitSystem, locale)
                        : availabilityLabel(activeDrive.operatingHours.availability, language)}
                    </span>
                  </div>
                  <div className="vergil-kv-item">
                    <span className="vergil-kv-label">{t('hw.storage.colWinStatus')}</span>
                    <span className="vergil-kv-value">{evidence?.windowsStatus ?? t('common.unavailable')} (MSFT_PhysicalDisk)</span>
                  </div>
                  <div className="vergil-kv-item">
                    <span className="vergil-kv-label">{t('hw.storage.colSmartStatus')}</span>
                    <span className="vergil-kv-value">
                      {availabilityLabel(activeDrive.smartAvailability, language)}
                      {evidence?.controllerStatus && <> · NVMe SMART: {t(`hw.storage.controller.${evidence.controllerStatus}`)}</>}
                      {activeDrive.smartAvailabilityReason ? ` — ${activeDrive.smartAvailabilityReason}` : ''}
                    </span>
                  </div>
                </div>
              )}

              <div className="vergil-table-wrap">
                <table className="vergil-table">
                  <thead>
                    <tr>
                      <th>{t('hw.storage.colAttrId')}</th>
                      <th>{t('hw.storage.colAttrName')}</th>
                      <th>{t('hw.storage.colAttrVal')}</th>
                      <th>{t('common.status')}</th>
                      <th>{t('hw.storage.colAttrNotes')}</th>
                    </tr>
                  </thead>
                  <tbody>
                    {activeDrive.smartAttributes.map((attr) => (
                      <tr key={attr.id}>
                        <td className="font-mono">{attr.id}</td>
                        <td>{attr.name}</td>
                        <td className="font-mono tabular-nums">
                          {attr.availability === 'Available' && attr.value !== null
                            ? attr.id === 'NVME_MEDIA_ERR' &&
                              (activeDrive.nvmeHealth?.mediaErrorsIsApproximate || attr.value > 9007199254740992)
                              ? `~${attr.value.toExponential(4)}`
                              : `${formatNumberLocale(attr.value, Number.isInteger(attr.value) ? 0 : 1, locale)}${attr.unit ? ` ${attr.unit}` : ''}`
                            : '--'}
                        </td>
                        <td>
                          <StatusBadge
                            label={availabilityLabel(attr.availability, language)}
                            tone={availabilityTone(attr.availability)}
                          />
                        </td>
                        <td style={{ color: 'var(--text-secondary)', fontSize: '12px' }}>
                          {[attr.dataSource, attr.reason].filter(Boolean).join(' · ')}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            </div>
          )}
        </section>
      )}
    </>
  );
}
