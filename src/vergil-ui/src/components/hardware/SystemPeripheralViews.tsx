import { useMemo, useState } from 'react';
import {
  ArrowDown,
  ArrowUp,
  BatteryCharging,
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
import {
  availabilityLabel,
  availabilityTone,
  formatBytesMiB,
  formatDurationSeconds,
  formatMetricWithUnit,
  formatNetworkRate,
  shortDataSource
} from '../../utils/formatters';

export function CoolingHardwareView({ snapshot }: { snapshot: TelemetrySnapshotEnvelope }) {
  const cooling = snapshot.cooling;

  return (
    <>
      <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
        <div>
          <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
            Cooling &amp; Thermal Zones
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            Read-only fan sensors and auxiliary Windows ACPI thermal zones
          </p>
        </div>
      </section>

      {cooling.limitationNote && (
        <div className="vergil-notice" role="status">
          <span style={{ color: 'var(--text-secondary)' }}>{cooling.limitationNote}</span>
        </div>
      )}

      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <Fan size={15} color="#8B949E" />
            <h3 className="vergil-panel-title">Fan Speeds (RPM)</h3>
          </div>
          <StatusBadge
            label={cooling.fans.length > 0 ? `${cooling.fans.length} active` : 'Unavailable'}
            tone={cooling.fans.length > 0 ? 'normal' : 'neutral'}
          />
        </div>

        {cooling.fans.length === 0 ? (
          <div className="vergil-empty-state">
            No standard-user fan RPM sensors available. Motherboard Super I/O and embedded controller probing remain disabled.
          </div>
        ) : (
          <div className="vergil-grid-4">
            {cooling.fans.map((fan) => (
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
        )}
      </section>

      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <Thermometer size={15} color="#8B949E" />
            <h3 className="vergil-panel-title">ACPI Thermal Zones</h3>
          </div>
          <StatusBadge
            label={cooling.thermalSensors.length > 0 ? `${cooling.thermalSensors.length} zone${cooling.thermalSensors.length === 1 ? '' : 's'}` : 'None exposed'}
            tone={cooling.thermalSensors.length > 0 ? 'normal' : 'neutral'}
          />
        </div>

        {cooling.thermalSensors.length === 0 ? (
          <div className="vergil-empty-state">
            No readable Windows ACPI thermal zones reported.
          </div>
        ) : (
          <div className="vergil-grid-4">
            {cooling.thermalSensors.map((sensor) => (
              <TelemetryMetricCard
                key={sensor.metric.sensorId}
                label={sensor.name}
                subtitle="Platform ACPI zone (not CPU package)"
                icon={<Thermometer size={15} />}
                metric={sensor.metric}
                decimals={1}
                footerText={shortDataSource(sensor.metric.dataSource)}
              />
            ))}
          </div>
        )}
      </section>
    </>
  );
}

export function PowerHardwareView({ snapshot }: { snapshot: TelemetrySnapshotEnvelope }) {
  const battery = snapshot.battery;
  const inv = snapshot.inventory.battery;

  if (!battery.hasBattery) {
    return (
      <>
        <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
          <div>
            <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
              Power Configuration
            </h2>
            <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
              AC-only desktop system detected
            </p>
          </div>
          <StatusBadge label={`AC ${battery.acAdapterStatus}`} tone="normal" />
        </section>

        <section className="vergil-panel">
          <div className="vergil-panel-header">
            <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
              <Plug size={15} color="#3FB950" />
              <h3 className="vergil-panel-title">AC Power</h3>
            </div>
            <StatusBadge label="No Battery" tone="neutral" />
          </div>
          <div className="vergil-empty-state" style={{ padding: '24px 16px' }}>
            No battery hardware detected on this system.
          </div>
        </section>
      </>
    );
  }

  const powerBadgeLabel =
    battery.acAdapterStatus === 'Connected'
      ? 'AC Connected'
      : battery.acAdapterStatus === 'Disconnected'
        ? 'On Battery'
        : 'AC Unknown';

  return (
    <>
      <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
        <div>
          <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
            {inv.name ?? 'System Battery'}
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
          label="Battery Charge"
          subtitle="Current charge level"
          icon={<BatteryCharging size={15} />}
          metric={battery.chargePercent}
          decimals={0}
          progressPercent={battery.chargePercent.value}
          footerText={shortDataSource(battery.chargePercent.dataSource)}
        />
        <TelemetryMetricCard
          label="Estimated Remaining"
          subtitle="OS runtime estimate"
          icon={<Clock size={15} />}
          metric={battery.estimatedRemainingTime}
          customValue={
            battery.estimatedRemainingTime.availability === 'Available'
              ? formatDurationSeconds(battery.estimatedRemainingTime.value)
              : '--'
          }
          customUnit=""
          footerText={
            battery.estimatedRemainingTime.availability === 'Available'
              ? 'While discharging'
              : 'Available while discharging'
          }
        />
        <TelemetryMetricCard
          label="Battery Wear"
          subtitle="Capacity loss vs. design"
          icon={<BatteryCharging size={15} />}
          metric={battery.batteryWear}
          decimals={1}
          footerText={
            battery.fullChargeCapacity.availability === 'Available' && battery.designCapacity.availability === 'Available'
              ? `${Math.round(battery.fullChargeCapacity.value ?? 0)} / ${Math.round(battery.designCapacity.value ?? 0)} mWh`
              : shortDataSource(battery.batteryWear.dataSource)
          }
        />
        <TelemetryMetricCard
          label="Charge / Discharge Rate"
          subtitle="Instantaneous battery power"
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

      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <h3 className="vergil-panel-title">Battery capacity &amp; lifecycle</h3>
          <span style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
            Charge level, full capacity, and wear are tracked separately
          </span>
        </div>
        <div className="vergil-kv-grid">
          <div className="vergil-kv-item">
            <span className="vergil-kv-label">Design Capacity</span>
            <span className="vergil-kv-value font-mono">{formatMetricWithUnit(battery.designCapacity, 0)}</span>
          </div>
          <div className="vergil-kv-item">
            <span className="vergil-kv-label">Full Charge Capacity</span>
            <span className="vergil-kv-value font-mono">{formatMetricWithUnit(battery.fullChargeCapacity, 0)}</span>
          </div>
          <div className="vergil-kv-item">
            <span className="vergil-kv-label">Estimated Wear</span>
            <span className="vergil-kv-value font-mono">{formatMetricWithUnit(battery.batteryWear, 1)}</span>
          </div>
          <div className="vergil-kv-item">
            <span className="vergil-kv-label">Charge Cycles</span>
            <span className="vergil-kv-value font-mono">
              {battery.chargeCycles.availability === 'Available'
                ? formatMetricWithUnit(battery.chargeCycles, 0)
                : availabilityLabel(battery.chargeCycles.availability)}
            </span>
          </div>
        </div>
      </section>
    </>
  );
}

export function NetworkHardwareView({ snapshot }: { snapshot: TelemetrySnapshotEnvelope }) {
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
            {activeInterface ? activeInterface.name : 'Network Interfaces'}
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            {physicalCount} physical · {virtualCount} virtual · Per-interface byte counters only
          </p>
        </div>

        <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
          {net.interfaces.length > 0 && (
            <select
              className="vergil-select"
              value={selectedAdapterId}
              onChange={(e) => setSelectedAdapterId(e.target.value)}
              aria-label="Select network interface"
            >
              <option value="auto">
                Auto (Primary{autoPrimary ? `: ${autoPrimary.name}` : ''})
              </option>
              {net.interfaces.map((nic) => (
                <option key={nic.deviceId} value={nic.deviceId}>
                  {nic.name} ({nic.isVirtual ? 'Virtual' : 'Physical'} · {nic.connectionStatus})
                </option>
              ))}
            </select>
          )}
          {activeInterface && (
            <StatusBadge
              label={activeInterface.isVirtual ? 'Virtual' : 'Physical'}
              tone={activeInterface.isVirtual ? 'neutral' : 'accent'}
            />
          )}
        </div>
      </section>

      {activeInterface && (
        <section className="vergil-grid-4">
          <TelemetryMetricCard
            label="Download Rate"
            subtitle={activeInterface.name}
            icon={<ArrowDown size={15} />}
            metric={activeInterface.downloadRate}
            customValue={
              activeInterface.downloadRate.availability === 'Available'
                ? formatNetworkRate(activeInterface.downloadRate.value)
                : '--'
            }
            customUnit=""
            footerText={
              activeInterface.hasDefaultRoute
                ? `${activeInterface.interfaceType} · Default route`
                : activeInterface.interfaceType
            }
          />
          <TelemetryMetricCard
            label="Upload Rate"
            subtitle={activeInterface.name}
            icon={<ArrowUp size={15} />}
            metric={activeInterface.uploadRate}
            customValue={
              activeInterface.uploadRate.availability === 'Available'
                ? formatNetworkRate(activeInterface.uploadRate.value)
                : '--'
            }
            customUnit=""
            footerText={
              activeInterface.linkSpeedMbps
                ? `Link: ${activeInterface.linkSpeedMbps} Mbps`
                : activeInterface.connectionStatus
            }
          />
          <TelemetryMetricCard
            label="Session Received"
            subtitle="Selected interface only"
            icon={<Network size={15} />}
            metric={activeInterface.sessionReceived}
            decimals={2}
            footerText="Since session start"
          />
          <TelemetryMetricCard
            label="Session Sent"
            subtitle="Selected interface only"
            icon={<Network size={15} />}
            metric={activeInterface.sessionSent}
            decimals={2}
            footerText="Since session start"
          />
        </section>
      )}

      <section className="vergil-panel">
        <div className="vergil-panel-header" style={{ flexWrap: 'wrap' }}>
          <h3 className="vergil-panel-title">Detected network interfaces</h3>
          <span style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
            Select a row to inspect · Virtual traffic is kept separate from physical adapters to avoid double-counting
          </span>
        </div>

        {net.interfaces.length === 0 ? (
          <div className="vergil-empty-state">No network interfaces were enumerated.</div>
        ) : (
          <div className="vergil-table-wrap">
            <table className="vergil-table">
              <thead>
                <tr>
                  <th>Interface</th>
                  <th>Kind</th>
                  <th>Status</th>
                  <th>Link Speed</th>
                  <th>Download</th>
                  <th>Upload</th>
                  <th>Session RX / TX</th>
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
                          {nic.hasDefaultRoute && <StatusBadge label="Default route" tone="accent" />}
                        </div>
                        <div style={{ fontSize: '11px', color: 'var(--text-secondary)' }}>{nic.description}</div>
                      </td>
                      <td>
                        <StatusBadge
                          label={nic.isVirtual ? 'Virtual' : 'Physical'}
                          tone={nic.isVirtual ? 'neutral' : 'normal'}
                        />
                      </td>
                      <td>
                        <StatusBadge label={nic.connectionStatus} tone={nic.isActive ? 'normal' : 'neutral'} />
                      </td>
                      <td className="font-mono tabular-nums">
                        {nic.linkSpeedMbps ? `${nic.linkSpeedMbps} Mbps` : '--'}
                      </td>
                      <td className="font-mono tabular-nums">
                        {nic.downloadRate.availability === 'Available'
                          ? formatNetworkRate(nic.downloadRate.value)
                          : '--'}
                      </td>
                      <td className="font-mono tabular-nums">
                        {nic.uploadRate.availability === 'Available'
                          ? formatNetworkRate(nic.uploadRate.value)
                          : '--'}
                      </td>
                      <td className="font-mono tabular-nums">
                        {formatMetricWithUnit(nic.sessionReceived, 2)} / {formatMetricWithUnit(nic.sessionSent, 2)}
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
            Running Processes
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            {totalCount} enumerated · {inaccessibleCount} with inaccessible CPU counters
          </p>
        </div>
        <span title="Strictly read-only process inspection; termination and suspension are permanently disabled.">
          <StatusBadge label="Read-only" tone="accent" />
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
              placeholder="Filter by process name or PID..."
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              aria-label="Filter processes"
            />
          </div>

          <span className="font-mono" style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
            Showing {filtered.length} of {processes?.processes.length ?? 0}
          </span>
        </div>

        {!processes ? (
          <div className="vergil-empty-state">Loading process snapshot...</div>
        ) : filtered.length === 0 ? (
          <div className="vergil-empty-state">No processes match "{search}".</div>
        ) : (
          <div className="vergil-table-wrap" style={{ maxHeight: '520px', overflowY: 'auto' }}>
            <table className="vergil-table">
              <thead>
                <tr>
                  <th>
                    <button type="button" className="vergil-sort-btn" onClick={() => toggleSort('name')}>
                      Process Name {sortKey === 'name' ? (sortAsc ? '↑' : '↓') : ''}
                    </button>
                  </th>
                  <th>
                    <button type="button" className="vergil-sort-btn" onClick={() => toggleSort('processId')}>
                      PID {sortKey === 'processId' ? (sortAsc ? '↑' : '↓') : ''}
                    </button>
                  </th>
                  <th>
                    <button type="button" className="vergil-sort-btn" onClick={() => toggleSort('cpuPercent')}>
                      CPU % {sortKey === 'cpuPercent' ? (sortAsc ? '↑' : '↓') : ''}
                    </button>
                  </th>
                  <th>
                    <button type="button" className="vergil-sort-btn" onClick={() => toggleSort('workingSetBytes')}>
                      Working Set {sortKey === 'workingSetBytes' ? (sortAsc ? '↑' : '↓') : ''}
                    </button>
                  </th>
                  <th>Counter Status</th>
                </tr>
              </thead>
              <tbody>
                {filtered.map((proc) => (
                  <tr key={`${proc.processId}-${proc.name}`} title={proc.note ?? undefined}>
                    <td style={{ fontWeight: 500 }}>{proc.name}</td>
                    <td className="font-mono tabular-nums">{proc.processId}</td>
                    <td className="font-mono tabular-nums">
                      {proc.cpuAvailability === 'Available' && proc.cpuPercent !== null
                        ? `${proc.cpuPercent.toFixed(1)}%`
                        : '--'}
                    </td>
                    <td className="font-mono tabular-nums">
                      {proc.memoryAvailability === 'Available' && proc.workingSetBytes !== null
                        ? formatBytesMiB(proc.workingSetBytes)
                        : '--'}
                    </td>
                    <td>
                      {proc.cpuAvailability === 'Available' ? (
                        <StatusBadge label="Available" tone="normal" />
                      ) : (
                        <StatusBadge
                          label={availabilityLabel(proc.cpuAvailability)}
                          tone={availabilityTone(proc.cpuAvailability)}
                        />
                      )}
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
