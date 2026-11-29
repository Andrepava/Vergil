import { Download, RefreshCw, Shield } from 'lucide-react';
import { PageHeader } from '../components/PageHeader';
import { StatusBadge } from '../components/StatusBadge';

export function SecurityPage() {
  return (
    <>
      <PageHeader
        title="Security & Updates"
        subtitle="Monitor Microsoft Defender status and review WinGet software updates with manual confirmation"
        rightSlot={<StatusBadge label="Not implemented" tone="neutral" />}
      />

      {/* Microsoft Defender Panel */}
      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <Shield size={16} color="#58A6FF" />
            <h2 className="vergil-panel-title">Microsoft Defender</h2>
          </div>

          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <button type="button" className="vergil-btn vergil-btn-secondary" disabled>
              Update signatures
            </button>
            <button type="button" className="vergil-btn vergil-btn-primary" disabled>
              Quick scan
            </button>
          </div>
        </div>

        <div
          style={{
            display: 'grid',
            gridTemplateColumns: 'repeat(3, minmax(0, 1fr))',
            gap: '16px',
            padding: '12px',
            borderRadius: 'var(--radius-md)',
            backgroundColor: 'var(--bg-canvas)',
            border: '1px solid var(--border-muted)'
          }}
        >
          <div>
            <div className="vergil-metric-label">Protection Status</div>
            <div style={{ marginTop: '6px' }}>
              <StatusBadge label="Unavailable (Not implemented)" tone="neutral" />
            </div>
          </div>
          <div>
            <div className="vergil-metric-label">Last Signature Update</div>
            <div style={{ marginTop: '6px', fontSize: '13px', color: 'var(--text-secondary)' }}>—</div>
          </div>
          <div>
            <div className="vergil-metric-label">Last Quick Scan</div>
            <div style={{ marginTop: '6px', fontSize: '13px', color: 'var(--text-secondary)' }}>—</div>
          </div>
        </div>
      </section>

      {/* Software Updates Panel */}
      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: '12px' }}>
            <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
              <Download size={16} color="#58A6FF" />
              <h2 className="vergil-panel-title">Software Updates (WinGet)</h2>
            </div>
            <button type="button" className="vergil-btn vergil-btn-secondary" style={{ height: '28px', fontSize: '12px' }} disabled>
              <RefreshCw size={12} />
              <span>Check for updates</span>
            </button>
          </div>

          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <button type="button" className="vergil-btn vergil-btn-secondary" style={{ height: '28px', fontSize: '12px' }} disabled>
              Select all
            </button>
            <button type="button" className="vergil-btn vergil-btn-primary" style={{ height: '28px', fontSize: '12px' }} disabled>
              Review selected
            </button>
          </div>
        </div>

        <div className="vergil-table-wrap">
          <table className="vergil-table">
            <thead>
              <tr>
                <th>Application</th>
                <th>Current Version</th>
                <th>Available Version</th>
              </tr>
            </thead>
            <tbody>
              <tr>
                <td colSpan={3} style={{ textAlign: 'center', color: 'var(--text-secondary)', padding: '24px 14px' }}>
                  Software update discovery is not implemented in this foundation release. Updates will require individual selection and explicit confirmation.
                </td>
              </tr>
            </tbody>
          </table>
        </div>
      </section>

      {/* Recent Security & Update Activity */}
      <section className="vergil-table-wrap">
        <div style={{ padding: '12px 14px', borderBottom: '1px solid var(--border-subtle)' }}>
          <h3 className="vergil-panel-title">Recent activity</h3>
        </div>
        <table className="vergil-table">
          <thead>
            <tr>
              <th>Event</th>
              <th>Result</th>
              <th>Timestamp</th>
            </tr>
          </thead>
          <tbody>
            <tr>
              <td colSpan={3} style={{ textAlign: 'center', color: 'var(--text-secondary)', padding: '20px 14px' }}>
                No security or software update events recorded.
              </td>
            </tr>
          </tbody>
        </table>
      </section>
    </>
  );
}
