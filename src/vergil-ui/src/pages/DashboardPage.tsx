import { useState } from 'react';
import { Activity, Cpu, HardDrive, List, MemoryStick, Monitor, Wrench } from 'lucide-react';
import type { NavigationSectionId } from '../types/vergil';
import { PageHeader } from '../components/PageHeader';
import { MetricPlaceholderCard } from '../components/MetricPlaceholderCard';
import { StatusBadge } from '../components/StatusBadge';

type HistoryRange = '5m' | '15m' | '1h' | '24h' | '7d';

interface DashboardPageProps {
  onNavigate: (section: NavigationSectionId, hardwareTab?: string) => void;
}

const HISTORY_RANGES: HistoryRange[] = ['5m', '15m', '1h', '24h', '7d'];

export function DashboardPage({ onNavigate }: DashboardPageProps) {
  const [selectedRange, setSelectedRange] = useState<HistoryRange>('1h');

  return (
    <>
      <PageHeader
        title="Dashboard"
        subtitle="System overview — hardware monitoring and persistence are not yet implemented"
        rightSlot={
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <StatusBadge label="Uptime: Unavailable" tone="neutral" />
            <StatusBadge label="Power: Unavailable" tone="neutral" />
          </div>
        }
      />

      {/* Active Notice Banner */}
      <div className="vergil-notice" role="status">
        <div style={{ display: 'flex', alignItems: 'center', gap: '10px', minWidth: 0 }}>
          <StatusBadge label="Foundation" tone="accent" />
          <span style={{ color: 'var(--text-primary)', fontWeight: 500 }}>
            Hardware sensor collection is not implemented yet.
          </span>
          <span style={{ color: 'var(--text-secondary)' }}>
            Missing readings are shown as unavailable rather than substituted with zero.
          </span>
        </div>
        <button
          type="button"
          className="vergil-btn vergil-btn-secondary"
          onClick={() => onNavigate('settings')}
        >
          View status
        </button>
      </div>

      {/* Four Compact Overview Cards */}
      <section className="vergil-grid-4" aria-label="Primary hardware overview">
        <MetricPlaceholderCard
          label="CPU"
          subtitle="Processor detection pending"
          icon={<Cpu size={15} />}
          unit="°C"
          footerText="Load: --%"
        />
        <MetricPlaceholderCard
          label="GPU"
          subtitle="Graphics adapter detection pending"
          icon={<Monitor size={15} />}
          unit="°C"
          footerText="Load: --%"
        />
        <MetricPlaceholderCard
          label="Memory"
          subtitle="RAM capacity detection pending"
          icon={<MemoryStick size={15} />}
          unit="GB"
          footerText="Usage: --%"
        />
        <MetricPlaceholderCard
          label="Storage"
          subtitle="Physical drive detection pending"
          icon={<HardDrive size={15} />}
          unit="GB"
          footerText="Free: --"
        />
      </section>

      {/* Temperature History Chart Section */}
      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: '12px' }}>
            <h2 className="vergil-panel-title">Temperature history</h2>
            <StatusBadge label="No telemetry data" tone="neutral" />
          </div>

          <div className="vergil-tabs" role="tablist" aria-label="Temperature history range">
            {HISTORY_RANGES.map((range) => (
              <button
                key={range}
                type="button"
                role="tab"
                aria-selected={selectedRange === range}
                className={`vergil-tab ${selectedRange === range ? 'active' : ''}`}
                style={{ padding: '4px 10px', fontSize: '12px' }}
                onClick={() => setSelectedRange(range)}
              >
                {range}
              </button>
            ))}
          </div>
        </div>

        <div className="vergil-empty-state" style={{ padding: '42px 16px' }}>
          Temperature history ({selectedRange}) is unavailable because real-time sensor sampling and local historical storage are not implemented yet.
        </div>
      </section>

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
              <span>Run Diagnostics</span>
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ justifyContent: 'flex-start', height: '38px' }}
              onClick={() => onNavigate('hardware', 'storage')}
            >
              <HardDrive size={14} color="#3FB950" />
              <span>Disk Health</span>
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ justifyContent: 'flex-start', height: '38px' }}
              onClick={() => onNavigate('hardware', 'processes')}
            >
              <List size={14} color="#58A6FF" />
              <span>Processes</span>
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
            No recorded activity events yet. Local activity persistence is not implemented in this foundation build.
          </div>
        </div>
      </section>
    </>
  );
}
