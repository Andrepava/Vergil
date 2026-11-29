import { useState } from 'react';
import {
  BatteryCharging,
  ChevronDown,
  ChevronRight,
  Cpu,
  Fan,
  HardDrive,
  List,
  MemoryStick,
  Monitor,
  Network
} from 'lucide-react';
import { PageHeader } from '../components/PageHeader';
import { MetricPlaceholderCard } from '../components/MetricPlaceholderCard';
import { StatusBadge } from '../components/StatusBadge';

export type HardwareTabId =
  | 'cpu'
  | 'gpu'
  | 'memory'
  | 'storage'
  | 'cooling'
  | 'power'
  | 'network'
  | 'processes';

interface HardwarePageProps {
  activeTab: HardwareTabId;
  onChangeTab: (tab: HardwareTabId) => void;
}

const HARDWARE_TABS: { id: HardwareTabId; label: string; icon: typeof Cpu }[] = [
  { id: 'cpu', label: 'CPU', icon: Cpu },
  { id: 'gpu', label: 'GPU', icon: Monitor },
  { id: 'memory', label: 'Memory', icon: MemoryStick },
  { id: 'storage', label: 'Storage', icon: HardDrive },
  { id: 'cooling', label: 'Cooling', icon: Fan },
  { id: 'power', label: 'Power', icon: BatteryCharging },
  { id: 'network', label: 'Network', icon: Network },
  { id: 'processes', label: 'Processes', icon: List }
];

const TAB_DESCRIPTIONS: Record<HardwareTabId, { heading: string; subheading: string; detailNote: string }> = {
  cpu: {
    heading: 'Processor telemetry',
    subheading: 'Hardware identification, temperatures, utilization, frequencies, and power (when supported)',
    detailNote: 'Architecture, cache topology, instruction sets, and thermal limits will appear here once hardware discovery is implemented.'
  },
  gpu: {
    heading: 'Graphics adapters',
    subheading: 'Integrated and dedicated GPUs, temperatures, VRAM, clocks, fan speed, and driver metadata',
    detailNote: 'Supports multiple GPUs when present; unavailable sensor channels remain explicitly marked.'
  },
  memory: {
    heading: 'System memory',
    subheading: 'Installed modules, capacity breakdown, memory type, frequency, and per-process usage',
    detailNote: 'Module inventory and real-time memory allocation require local hardware/OS integration.'
  },
  storage: {
    heading: 'Physical storage drives',
    subheading: 'Drive health, S.M.A.R.T. metrics, capacity, operating hours, and real-time I/O throughput',
    detailNote: 'Multi-drive telemetry and S.M.A.R.T. queries are strictly read-only and remain unimplemented.'
  },
  cooling: {
    heading: 'Cooling & thermal sensors',
    subheading: 'Read-only fan speeds (RPM), auxiliary thermal sensors, and validated anomaly indicators',
    detailNote: 'Fan curve modification and hardware tuning are permanently prohibited by VERGIL safety guardrails.'
  },
  power: {
    heading: 'Battery & power',
    subheading: 'Conditional section — displayed only when compatible battery hardware is detected',
    detailNote: 'Design capacity, full-charge capacity, battery wear, charge cycles, and AC events remain unimplemented.'
  },
  network: {
    heading: 'Network interfaces',
    subheading: 'Active adapter status, real-time upload/download throughput, and session traffic totals',
    detailNote: 'Network adapter statistics remain unimplemented in this foundation shell.'
  },
  processes: {
    heading: 'Running processes (Read-only)',
    subheading: 'Searchable, sortable process inventory with CPU and memory consumption — no termination controls',
    detailNote: 'Both manual and automatic process termination are outside the approved VERGIL product scope.'
  }
};

export function HardwarePage({ activeTab, onChangeTab }: HardwarePageProps) {
  const [advancedOpen, setAdvancedOpen] = useState(false);
  const current = TAB_DESCRIPTIONS[activeTab];

  return (
    <>
      <PageHeader
        title="Hardware"
        subtitle="Read-only component telemetry — hardware discovery is not yet implemented"
        rightSlot={
          <div className="vergil-tabs" role="tablist" aria-label="Hardware categories">
            {HARDWARE_TABS.map((tab) => {
              const Icon = tab.icon;
              const isActive = tab.id === activeTab;
              return (
                <button
                  key={tab.id}
                  type="button"
                  role="tab"
                  aria-selected={isActive}
                  className={`vergil-tab ${isActive ? 'active' : ''}`}
                  onClick={() => onChangeTab(tab.id)}
                >
                  <Icon size={14} aria-hidden="true" />
                  <span>{tab.label}</span>
                </button>
              );
            })}
          </div>
        }
      />

      {/* Component Identification Header (Hardware CPU Reference Proportion) */}
      <section style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px' }}>
        <div>
          <h2 style={{ margin: 0, fontSize: '20px', fontWeight: 600, color: 'var(--text-primary)' }}>
            {current.heading}
          </h2>
          <p style={{ margin: '4px 0 0', fontSize: '13px', color: 'var(--text-secondary)' }}>
            {current.subheading}
          </p>
        </div>
        <StatusBadge label="Read-only" tone="accent" />
      </section>

      {/* Four Equally Sized Primary Metric Cards */}
      <section className="vergil-grid-4">
        <MetricPlaceholderCard label="Primary Metric 1" subtitle="Awaiting sensor binding" unit="°C" />
        <MetricPlaceholderCard label="Primary Metric 2" subtitle="Awaiting sensor binding" unit="%" />
        <MetricPlaceholderCard label="Primary Metric 3" subtitle="Awaiting sensor binding" />
        <MetricPlaceholderCard label="Primary Metric 4" subtitle="Awaiting sensor binding" />
      </section>

      {/* Detail / History Area */}
      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <h3 className="vergil-panel-title">Telemetry &amp; history</h3>
          <StatusBadge label="Not implemented" tone="neutral" />
        </div>
        <div className="vergil-empty-state" style={{ padding: '36px 16px' }}>
          {current.detailNote}
        </div>
      </section>

      {/* Progressive Disclosure Expandable Section (Reference from Hardware CPU) */}
      <section className="vergil-panel" style={{ padding: 0, overflow: 'hidden' }}>
        <button
          type="button"
          onClick={() => setAdvancedOpen((prev) => !prev)}
          aria-expanded={advancedOpen}
          style={{
            width: '100%',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'space-between',
            padding: '14px 16px',
            background: 'transparent',
            border: 'none',
            color: 'var(--text-primary)',
            fontFamily: 'inherit',
            cursor: 'pointer',
            textAlign: 'left'
          }}
        >
          <div style={{ display: 'flex', alignItems: 'center', gap: '10px' }}>
            {advancedOpen ? <ChevronDown size={16} color="#8B949E" /> : <ChevronRight size={16} color="#8B949E" />}
            <div>
              <div style={{ fontSize: '13.5px', fontWeight: 600 }}>Advanced component details</div>
              <div style={{ fontSize: '12px', color: 'var(--text-secondary)', marginTop: '2px' }}>
                Progressive disclosure container for hardware topology, driver metadata, and extended capabilities
              </div>
            </div>
          </div>
          <span style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
            {advancedOpen ? 'Collapse' : 'Expand'}
          </span>
        </button>

        {advancedOpen && (
          <div style={{ padding: '0 16px 16px', borderTop: '1px solid var(--border-muted)' }}>
            <div className="vergil-empty-state" style={{ marginTop: '12px' }}>
              Extended hardware details will be populated after LibreHardwareMonitor and Windows OS capability discovery are implemented.
            </div>
          </div>
        )}
      </section>
    </>
  );
}
