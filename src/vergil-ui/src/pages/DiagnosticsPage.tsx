import { Activity, BatteryCharging, HardDrive, Monitor, Play, ShieldCheck } from 'lucide-react';
import { PageHeader } from '../components/PageHeader';
import { StatusBadge } from '../components/StatusBadge';

const DIAGNOSTIC_DOMAINS = [
  {
    id: 'system',
    title: 'System',
    description: 'Windows system information, pending restart detection, startup programs, and recent system errors.',
    icon: Monitor
  },
  {
    id: 'storage',
    title: 'Storage',
    description: 'Physical disk health, S.M.A.R.T. telemetry, capacity analysis, and restricted NTFS online CHKDSK checks.',
    icon: HardDrive
  },
  {
    id: 'integrity',
    title: 'Windows Integrity',
    description: 'Read-only system file verification, Windows image health, and DISM component store analysis.',
    icon: ShieldCheck
  },
  {
    id: 'power',
    title: 'Battery & Power',
    description: 'Conditional Windows battery report, capacity and wear analysis, and power diagnostic events (when supported).',
    icon: BatteryCharging
  }
];

export function DiagnosticsPage() {
  return (
    <>
      <PageHeader
        title="Diagnostics"
        subtitle="Inspect system health, storage integrity, and Windows components without making automatic changes"
        rightSlot={<StatusBadge label="Read-only workflow (Not implemented)" tone="neutral" />}
      />

      {/* System Diagnostics Action Banner */}
      <section className="vergil-panel" style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '16px' }}>
        <div style={{ display: 'flex', alignItems: 'center', gap: '14px' }}>
          <div
            style={{
              width: '40px',
              height: '40px',
              borderRadius: 'var(--radius-md)',
              backgroundColor: 'var(--bg-canvas)',
              border: '1px solid var(--border-subtle)',
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'center',
              color: 'var(--accent-primary)',
              flexShrink: 0
            }}
          >
            <Activity size={18} />
          </div>
          <div>
            <h2 className="vergil-panel-title">System diagnostics</h2>
            <p style={{ margin: '2px 0 0', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
              Validated read-only diagnostic checks are disabled until system integration and safety checks are implemented.
            </p>
          </div>
        </div>

        <button
          type="button"
          className="vergil-btn vergil-btn-primary"
          disabled
          title="Diagnostic workflows are not implemented in this foundation release"
        >
          <Play size={14} />
          <span>Configure scan</span>
        </button>
      </section>

      {/* 2x2 Diagnostic Domain Cards */}
      <section className="vergil-grid-2">
        {DIAGNOSTIC_DOMAINS.map((domain) => {
          const Icon = domain.icon;
          return (
            <div key={domain.id} className="vergil-panel" style={{ display: 'flex', flexDirection: 'column', justifyContent: 'space-between', gap: '18px' }}>
              <div>
                <div className="vergil-panel-header" style={{ marginBottom: '10px' }}>
                  <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                    <Icon size={16} color="#58A6FF" />
                    <h3 className="vergil-panel-title">{domain.title}</h3>
                  </div>
                  <StatusBadge label="Not implemented" tone="neutral" />
                </div>
                <p style={{ margin: 0, fontSize: '12.5px', color: 'var(--text-secondary)', lineHeight: 1.55 }}>
                  {domain.description}
                </p>
              </div>

              <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', paddingTop: '10px', borderTop: '1px solid var(--border-muted)' }}>
                <span style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>Last run: —</span>
                <button type="button" className="vergil-btn vergil-btn-secondary" style={{ height: '28px', fontSize: '12px' }} disabled>
                  View details
                </button>
              </div>
            </div>
          );
        })}
      </section>

      {/* Recent Diagnostic Results */}
      <section className="vergil-table-wrap">
        <div style={{ padding: '12px 14px', borderBottom: '1px solid var(--border-subtle)', display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
          <h3 className="vergil-panel-title">Recent diagnostic results</h3>
          <StatusBadge label="No findings stored" tone="neutral" />
        </div>
        <table className="vergil-table">
          <thead>
            <tr>
              <th>Check Name</th>
              <th>Result</th>
              <th>Executed</th>
              <th>Actions</th>
            </tr>
          </thead>
          <tbody>
            <tr>
              <td colSpan={4} style={{ textAlign: 'center', color: 'var(--text-secondary)', padding: '24px 14px' }}>
                No diagnostic checks have been executed. Diagnostic scanning is not implemented in this foundation release.
              </td>
            </tr>
          </tbody>
        </table>
      </section>
    </>
  );
}
