import { Download, RefreshCw, Shield } from 'lucide-react';
import type { DefenderProtectionState, DefenderStatus } from '../types/telemetry';
import { PageHeader } from '../components/PageHeader';
import { StatusBadge, type BadgeTone } from '../components/StatusBadge';

interface SecurityPageProps {
  defenderStatus: DefenderStatus | null;
  defenderLoading: boolean;
  hostAvailable: boolean;
  onRefreshDefender: () => void;
}

function protectionBadge(state: DefenderProtectionState): { label: string; tone: BadgeTone } {
  switch (state) {
    case 'Active':
      return { label: 'Active', tone: 'normal' };
    case 'Passive':
      return { label: 'Passive mode', tone: 'accent' };
    case 'ReplacedByThirdParty':
      return { label: 'Managed by third-party AV', tone: 'accent' };
    case 'Disabled':
      return { label: 'Disabled', tone: 'warning' };
    case 'Unavailable':
    default:
      return { label: 'Unavailable', tone: 'neutral' };
  }
}

function formatDateTime(iso: string | null | undefined): string {
  if (!iso) return 'Unavailable';
  const dt = new Date(iso);
  if (Number.isNaN(dt.getTime())) return 'Unavailable';
  return dt.toLocaleString([], {
    year: 'numeric',
    month: 'short',
    day: '2-digit',
    hour: '2-digit',
    minute: '2-digit'
  });
}

export function SecurityPage({
  defenderStatus,
  defenderLoading,
  hostAvailable,
  onRefreshDefender
}: SecurityPageProps) {
  const badge = defenderStatus
    ? protectionBadge(defenderStatus.protectionState)
    : { label: hostAvailable ? 'Checking...' : 'Host unavailable', tone: 'neutral' as BadgeTone };

  return (
    <>
      <PageHeader
        title="Security & Updates"
        subtitle="Read-only Microsoft Defender status; scans, signature updates, and WinGet remain disabled"
        rightSlot={<StatusBadge label="Read-only status" tone="accent" />}
      />

      {/* Microsoft Defender Panel (Live Read-Only Status) */}
      <section className="vergil-panel">
        <div className="vergil-panel-header" style={{ flexWrap: 'wrap' }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <Shield size={16} color="#58A6FF" />
            <h2 className="vergil-panel-title">Microsoft Defender</h2>
            <StatusBadge label={badge.label} tone={badge.tone} />
          </div>

          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              disabled={!hostAvailable || defenderLoading}
              onClick={onRefreshDefender}
            >
              <RefreshCw size={13} />
              <span>{defenderLoading ? 'Refreshing...' : 'Refresh status'}</span>
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              disabled
              title="Signature updates are not enabled in this read-only milestone."
            >
              Update signatures
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-primary"
              disabled
              title="Scans are not enabled in this read-only milestone."
            >
              Quick scan
            </button>
          </div>
        </div>

        {defenderStatus && (
          <p style={{ margin: '0 0 12px', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
            {defenderStatus.summary}
          </p>
        )}

        <div
          style={{
            display: 'grid',
            gridTemplateColumns: 'repeat(4, minmax(0, 1fr))',
            gap: '12px',
            padding: '12px',
            borderRadius: 'var(--radius-md)',
            backgroundColor: 'var(--bg-canvas)',
            border: '1px solid var(--border-muted)'
          }}
        >
          <div>
            <div className="vergil-metric-label">Running Mode</div>
            <div style={{ marginTop: '6px', fontSize: '13px', fontWeight: 500 }}>
              {defenderStatus?.runningMode ?? 'Unavailable'}
            </div>
          </div>
          <div>
            <div className="vergil-metric-label">Signature Version</div>
            <div className="font-mono" style={{ marginTop: '6px', fontSize: '12.5px', color: 'var(--text-primary)' }}>
              {defenderStatus?.signatureVersion ?? 'Unavailable'}
            </div>
          </div>
          <div>
            <div className="vergil-metric-label">Last Signature Update</div>
            <div style={{ marginTop: '6px', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
              {formatDateTime(defenderStatus?.signatureLastUpdatedUtc)}
            </div>
          </div>
          <div>
            <div className="vergil-metric-label">Last Quick Scan</div>
            <div style={{ marginTop: '6px', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
              {formatDateTime(defenderStatus?.lastQuickScanUtc)}
            </div>
          </div>
        </div>

        {defenderStatus && defenderStatus.registeredProducts.length > 0 && (
          <div style={{ marginTop: '12px' }}>
            <div className="vergil-metric-label" style={{ marginBottom: '6px' }}>
              Registered Windows Security Center Antivirus Products
            </div>
            <div className="vergil-table-wrap">
              <table className="vergil-table">
                <thead>
                  <tr>
                    <th>Product</th>
                    <th>State</th>
                    <th>Definitions</th>
                  </tr>
                </thead>
                <tbody>
                  {defenderStatus.registeredProducts.map((prod, idx) => (
                    <tr key={`${prod.displayName}-${idx}`}>
                      <td style={{ fontWeight: 500 }}>{prod.displayName}</td>
                      <td>
                        <StatusBadge
                          label={prod.isEnabled ? 'Active' : 'Inactive'}
                          tone={prod.isEnabled ? 'normal' : 'neutral'}
                        />
                      </td>
                      <td>
                        <StatusBadge
                          label={prod.isUpToDate ? 'Up to date' : 'Out of date'}
                          tone={prod.isUpToDate ? 'normal' : 'warning'}
                        />
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </div>
        )}

        {defenderStatus && (
          <div style={{ marginTop: '10px', fontSize: '11.5px', color: 'var(--text-secondary)' }}>
            Source: {defenderStatus.dataSource}
            {defenderStatus.unavailableReason ? ` · Note: ${defenderStatus.unavailableReason}` : ''}
          </div>
        )}
      </section>

      {/* Software Updates Panel (Unimplemented) */}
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
                <td colSpan={3} style={{ textAlign: 'center', color: 'var(--text-secondary)', padding: '22px 14px' }}>
                  WinGet software update discovery is not implemented yet. Updates will require individual selection and manual confirmation.
                </td>
              </tr>
            </tbody>
          </table>
        </div>
      </section>
    </>
  );
}
