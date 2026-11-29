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
import {
  availabilityLabel,
  availabilityTone,
  formatBytesDecimalGB,
  formatBytesGiB,
  formatMetricWithUnit,
  shortDataSource
} from '../../utils/formatters';

export function MemoryHardwareView({ snapshot }: { snapshot: TelemetrySnapshotEnvelope }) {
  const [advancedOpen, setAdvancedOpen] = useState(false);
  const inv = snapshot.inventory.memory;
  const mem = snapshot.memory;

  const primaryMod = inv.modules.find((m) => m.memoryType && m.memoryType !== 'Unknown') ?? inv.modules[0];
  const primaryType = primaryMod?.memoryType && primaryMod.memoryType !== 'Unknown' ? primaryMod.memoryType : 'Physical RAM';
  const primarySpeedText =
    primaryMod?.configuredSpeed ? `${primaryMod.configuredSpeed} ${primaryMod.speedUnit}` : null;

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
            System Memory (
            {installedBytes !== null ? formatBytesGiB(installedBytes, 1) : formatBytesGiB(osVisibleBytes, 1)})
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            {primaryType}
            {primarySpeedText ? ` · ${primarySpeedText}` : ''}
            {inv.modules.length > 0
              ? ` · ${inv.modules.length}${inv.totalSlotCount ? ` of ${inv.totalSlotCount}` : ''} slots populated`
              : ''}
            {installedBytes !== null && hardwareReservedBytes !== null && hardwareReservedBytes > 64 * 1024 * 1024
              ? ` · ${formatBytesGiB(osVisibleBytes, 2)} OS-visible`
              : ''}
          </p>
        </div>
      </section>

      <section className="vergil-grid-4">
        <TelemetryMetricCard
          label="Used Memory"
          subtitle="Active physical RAM"
          icon={<MemoryStick size={15} />}
          metric={mem.usedMemory}
          decimals={2}
          progressPercent={mem.utilization.value}
          footerText={shortDataSource(mem.usedMemory.dataSource)}
        />
        <TelemetryMetricCard
          label="Available Memory"
          subtitle="Free and standby RAM"
          icon={<MemoryStick size={15} />}
          metric={mem.availableMemory}
          decimals={2}
          footerText={shortDataSource(mem.availableMemory.dataSource)}
        />
        <TelemetryMetricCard
          label="Memory Utilization"
          subtitle="Share of OS-visible RAM"
          icon={<Activity size={15} />}
          metric={mem.utilization}
          decimals={1}
          progressPercent={mem.utilization.value}
          footerText={shortDataSource(mem.utilization.dataSource)}
        />
        <TelemetryMetricCard
          label="OS-Visible RAM"
          subtitle={
            installedBytes !== null
              ? `Installed: ${formatBytesGiB(installedBytes, 1)}`
              : 'Usable physical capacity'
          }
          icon={<MemoryStick size={15} />}
          metric={mem.totalMemory}
          decimals={2}
          footerText={primarySpeedText ? `${primaryType} · ${primarySpeedText}` : primaryType}
        />
      </section>

      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <h3 className="vergil-panel-title">Installed memory modules (SMBIOS)</h3>
          <StatusBadge
            label={inv.modules.length > 0 ? `${inv.modules.length} module${inv.modules.length === 1 ? '' : 's'}` : 'Unavailable'}
            tone={inv.modules.length > 0 ? 'normal' : 'neutral'}
          />
        </div>

        {inv.modules.length === 0 ? (
          <div className="vergil-empty-state">
            {inv.modulesLimitationNote ?? 'SMBIOS did not expose individual physical memory modules.'}
          </div>
        ) : (
          <div className="vergil-table-wrap">
            <table className="vergil-table">
              <thead>
                <tr>
                  <th>Bank / Channel</th>
                  <th>Device Locator</th>
                  <th>Capacity</th>
                  <th>Type</th>
                  <th>Transfer Rate</th>
                  <th>Form Factor</th>
                  <th>Manufacturer</th>
                </tr>
              </thead>
              <tbody>
                {inv.modules.map((mod, idx) => (
                  <tr key={`${mod.bankLabel ?? 'bank'}-${mod.deviceLocator}-${idx}`}>
                    <td className="font-mono">{mod.bankLabel ?? 'Unavailable'}</td>
                    <td className="font-mono">{mod.deviceLocator}</td>
                    <td className="font-mono tabular-nums">{formatBytesGiB(mod.capacityBytes, 1)}</td>
                    <td>{mod.memoryType}</td>
                    <td className="font-mono tabular-nums">
                      {mod.configuredSpeed ? `${mod.configuredSpeed} ${mod.speedUnit}` : 'Unavailable'}
                    </td>
                    <td>{mod.formFactor ?? 'Unavailable'}</td>
                    <td>{mod.manufacturer ?? 'Unavailable'}</td>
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
              <div style={{ fontSize: '13.5px', fontWeight: 600 }}>Advanced memory details</div>
              <div style={{ fontSize: '12px', color: 'var(--text-secondary)', marginTop: '2px' }}>
                Installed vs. OS-visible capacity, slot counts, and sensor provenance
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
                <span className="vergil-kv-label">Physically Installed</span>
                <span className="vergil-kv-value font-mono">
                  {installedBytes !== null ? formatBytesGiB(installedBytes, 2) : 'Unavailable'}
                </span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">OS-Visible Physical</span>
                <span className="vergil-kv-value font-mono">{formatBytesGiB(osVisibleBytes, 2)}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">Hardware Reserved</span>
                <span className="vergil-kv-value font-mono">
                  {hardwareReservedBytes !== null ? formatBytesGiB(hardwareReservedBytes, 2) : 'Unavailable'}
                </span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">SMBIOS Total Slots</span>
                <span className="vergil-kv-value font-mono">{inv.totalSlotCount ?? 'Unavailable'}</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">Telemetry Sources</span>
                <span className="vergil-kv-value">GlobalMemoryStatusEx &amp; Win32_PhysicalMemory (SMBIOS)</span>
              </div>
              <div className="vergil-kv-item">
                <span className="vergil-kv-label">DIMM Thermal Probing</span>
                <span className="vergil-kv-value">Disabled (avoids SMBus kernel driver access)</span>
              </div>
            </div>
          </div>
        )}
      </section>
    </>
  );
}

export function StorageHardwareView({ snapshot }: { snapshot: TelemetrySnapshotEnvelope }) {
  const [selectedDriveIdx, setSelectedDriveIdx] = useState(0);
  const [advancedOpen, setAdvancedOpen] = useState(false);

  const drives = snapshot.storage.physicalDrives;
  const invDrives = snapshot.inventory.storage.physicalDrives;
  const volumes = snapshot.storage.logicalVolumes;

  const safeIdx = drives.length > 0 ? Math.min(selectedDriveIdx, drives.length - 1) : 0;
  const activeDrive = drives[safeIdx];
  const activeInvDrive = invDrives[safeIdx];

  const osHealthTone = (summary: string): BadgeTone => {
    if (summary === 'Healthy') return 'normal';
    if (summary === 'Warning' || summary === 'Unhealthy') return 'warning';
    return 'neutral';
  };

  return (
    <>
      <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
        <div>
          <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
            {activeDrive ? activeDrive.model : 'Storage Subsystem'}
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            {drives.length} Physical Drive{drives.length === 1 ? '' : 's'} · {volumes.length} Logical Volume
            {volumes.length === 1 ? '' : 's'}
            {activeInvDrive?.sizeBytes
              ? ` · ${formatBytesDecimalGB(activeInvDrive.sizeBytes, 1)} (${formatBytesGiB(activeInvDrive.sizeBytes, 1)})`
              : ''}
          </p>
        </div>

        <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
          {drives.length > 1 && (
            <div className="vergil-tabs" role="tablist" aria-label="Select physical drive">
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
                  Disk {d.driveIndex}: {d.mediaType}
                </button>
              ))}
            </div>
          )}
        </div>
      </section>

      {activeDrive && (
        <section className="vergil-grid-4">
          <TelemetryMetricCard
            label="Windows Health"
            subtitle="OS storage status only"
            icon={<ShieldCheck size={15} />}
            customValue={activeDrive.healthSummary}
            customBadgeLabel="OS reported"
            customBadgeTone={osHealthTone(activeDrive.healthSummary)}
            footerText="Not a full SMART check"
            tooltipText="Windows MSFT_PhysicalDisk.HealthStatus reports high-level OS health only and does not prove all SMART attributes are normal."
          />
          <TelemetryMetricCard
            label="Remaining Life"
            subtitle="SMART wear estimate"
            icon={<HeartPulse size={15} />}
            metric={activeDrive.health}
            decimals={0}
            footerText={
              activeDrive.health.availability === 'Available'
                ? shortDataSource(activeDrive.health.dataSource)
                : 'SMART wear unavailable'
            }
          />
          <TelemetryMetricCard
            label="Drive Temperature"
            subtitle={`${activeDrive.mediaType} · Disk ${activeDrive.driveIndex}`}
            icon={<Thermometer size={15} />}
            metric={activeDrive.temperature}
            decimals={1}
            footerText={
              activeDrive.temperature.availability === 'Available'
                ? shortDataSource(activeDrive.temperature.dataSource)
                : 'SMART temp unavailable'
            }
          />
          <TelemetryMetricCard
            label="Read / Write I/O"
            subtitle="Live physical disk activity"
            icon={<Activity size={15} />}
            metric={activeDrive.readRate}
            decimals={1}
            customValue={
              activeDrive.readRate.availability === 'Available' && activeDrive.writeRate.availability === 'Available'
                ? `${(activeDrive.readRate.value ?? 0).toFixed(1)} / ${(activeDrive.writeRate.value ?? 0).toFixed(1)}`
                : '--'
            }
            customUnit={activeDrive.readRate.availability === 'Available' ? 'MiB/s' : undefined}
            footerText={shortDataSource(activeDrive.readRate.dataSource)}
          />
        </section>
      )}

      {/* Logical Volumes (Distinct from Physical Drives, reported consistently in binary GiB) */}
      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <HardDrive size={15} color="#8B949E" />
            <h3 className="vergil-panel-title">Logical Volumes</h3>
          </div>
          <span style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
            Binary GiB (1 GiB = 1024 MiB) · Separate from physical drive capacity
          </span>
        </div>

        {volumes.length === 0 ? (
          <div className="vergil-empty-state">No ready logical volumes detected.</div>
        ) : (
          <div className="vergil-table-wrap">
            <table className="vergil-table">
              <thead>
                <tr>
                  <th>Volume</th>
                  <th>File System</th>
                  <th>Physical Disk</th>
                  <th>Used</th>
                  <th>Available</th>
                  <th>Total</th>
                  <th>Usage</th>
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
                      {vol.physicalDriveIndex !== null ? `Disk ${vol.physicalDriveIndex}` : 'Unmapped'}
                    </td>
                    <td className="font-mono tabular-nums">{formatMetricWithUnit(vol.usedSpace, 1)}</td>
                    <td className="font-mono tabular-nums">{formatMetricWithUnit(vol.availableSpace, 1)}</td>
                    <td className="font-mono tabular-nums">{formatMetricWithUnit(vol.totalCapacity, 1)}</td>
                    <td style={{ minWidth: '130px' }}>
                      <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                        <div className="vergil-progress-track" style={{ flex: 1, marginTop: 0 }}>
                          <div
                            className="vergil-progress-fill"
                            style={{ width: `${vol.utilization.value ?? 0}%` }}
                          />
                        </div>
                        <span className="font-mono tabular-nums" style={{ fontSize: '11.5px', width: '42px', textAlign: 'right' }}>
                          {vol.utilization.value !== null ? `${vol.utilization.value.toFixed(0)}%` : '--'}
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

      {/* Progressive Disclosure: Physical Drive & S.M.A.R.T. Details */}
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
                  Physical drive &amp; S.M.A.R.T. details (Disk {activeDrive.driveIndex})
                </div>
                <div style={{ fontSize: '12px', color: 'var(--text-secondary)', marginTop: '2px' }}>
                  Decimal vs. binary capacity, operating hours, and SMART telemetry status
                </div>
              </div>
            </div>
            <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
              <StatusBadge
                label={`SMART: ${availabilityLabel(activeDrive.smartAvailability)}`}
                tone={availabilityTone(activeDrive.smartAvailability)}
              />
              <span style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
                {advancedOpen ? 'Collapse' : 'Expand'}
              </span>
            </div>
          </button>

          {advancedOpen && (
            <div style={{ padding: '14px 16px 16px', borderTop: '1px solid var(--border-muted)', display: 'flex', flexDirection: 'column', gap: '14px' }}>
              {activeInvDrive && (
                <div className="vergil-kv-grid">
                  <div className="vergil-kv-item">
                    <span className="vergil-kv-label">Model</span>
                    <span className="vergil-kv-value">{activeInvDrive.model}</span>
                  </div>
                  <div className="vergil-kv-item">
                    <span className="vergil-kv-label">Media / Bus Type</span>
                    <span className="vergil-kv-value font-mono">
                      {activeInvDrive.mediaType} ({activeInvDrive.busType ?? activeInvDrive.interfaceType})
                    </span>
                  </div>
                  <div className="vergil-kv-item">
                    <span className="vergil-kv-label">Raw Capacity (Decimal / Binary)</span>
                    <span className="vergil-kv-value font-mono">
                      {formatBytesDecimalGB(activeInvDrive.sizeBytes, 1)} / {formatBytesGiB(activeInvDrive.sizeBytes, 1)}
                    </span>
                  </div>
                  <div className="vergil-kv-item">
                    <span className="vergil-kv-label">Operating Hours</span>
                    <span className="vergil-kv-value font-mono">
                      {activeDrive.operatingHours.availability === 'Available'
                        ? formatMetricWithUnit(activeDrive.operatingHours, 0)
                        : availabilityLabel(activeDrive.operatingHours.availability)}
                    </span>
                  </div>
                  <div className="vergil-kv-item">
                    <span className="vergil-kv-label">Windows Health Status</span>
                    <span className="vergil-kv-value">{activeDrive.healthSummary} (MSFT_PhysicalDisk)</span>
                  </div>
                  <div className="vergil-kv-item">
                    <span className="vergil-kv-label">SMART Telemetry</span>
                    <span className="vergil-kv-value">
                      {availabilityLabel(activeDrive.smartAvailability)}
                      {activeDrive.smartAvailabilityReason ? ` — ${activeDrive.smartAvailabilityReason}` : ''}
                    </span>
                  </div>
                </div>
              )}

              <div className="vergil-table-wrap">
                <table className="vergil-table">
                  <thead>
                    <tr>
                      <th>ID</th>
                      <th>Attribute</th>
                      <th>Value</th>
                      <th>Status</th>
                      <th>Source / Notes</th>
                    </tr>
                  </thead>
                  <tbody>
                    {activeDrive.smartAttributes.map((attr) => (
                      <tr key={attr.id}>
                        <td className="font-mono">{attr.id}</td>
                        <td>{attr.name}</td>
                        <td className="font-mono tabular-nums">
                          {attr.availability === 'Available' && attr.value !== null
                            ? `${attr.value}${attr.unit ? ` ${attr.unit}` : ''}`
                            : '--'}
                        </td>
                        <td>
                          <StatusBadge label={availabilityLabel(attr.availability)} tone={availabilityTone(attr.availability)} />
                        </td>
                        <td style={{ color: 'var(--text-secondary)', fontSize: '12px' }}>
                          {attr.reason ?? attr.dataSource}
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
