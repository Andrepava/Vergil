import { SlidersHorizontal, ShieldAlert, Trash2, Wrench } from 'lucide-react';
import { PageHeader } from '../components/PageHeader';
import { StatusBadge } from '../components/StatusBadge';

export function MaintenancePage() {
  return (
    <>
      <PageHeader
        title="Maintenance"
        subtitle="Inspect, clean, and repair Windows components with explicit manual confirmation"
        rightSlot={<StatusBadge label="Disabled in Foundation" tone="warning" />}
      />

      {/* Safety Notice */}
      <div className="vergil-notice warning">
        <div style={{ display: 'flex', alignItems: 'center', gap: '10px' }}>
          <ShieldAlert size={16} color="#D29922" />
          <span>
            Maintenance and repair operations are disabled until path validation, allowlists, preview workflows, and explicit privilege elevation are implemented and verified.
          </span>
        </div>
      </div>

      {/* Guided Maintenance Banner */}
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
            <SlidersHorizontal size={18} />
          </div>
          <div>
            <h2 className="vergil-panel-title">Guided maintenance</h2>
            <p style={{ margin: '2px 0 0', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
              Step-by-step review of approved cleanup and integrity operations with explicit confirmation and no preselected actions.
            </p>
          </div>
        </div>

        <button type="button" className="vergil-btn vergil-btn-primary" disabled>
          Configure
        </button>
      </section>

      {/* System Cleanup */}
      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <Trash2 size={15} color="#8B949E" />
            <h3 className="vergil-panel-title">System Cleanup</h3>
          </div>
          <StatusBadge label="Not implemented" tone="neutral" />
        </div>

        <div className="vergil-row-item">
          <div>
            <div className="vergil-row-title">Temporary files</div>
            <div className="vergil-row-desc">
              Preview allowlisted temporary directories with canonical path validation and reparse-point exclusions.
            </div>
          </div>
          <button type="button" className="vergil-btn vergil-btn-secondary" disabled>
            Preview
          </button>
        </div>

        <div className="vergil-row-item">
          <div>
            <div className="vergil-row-title">Recycle Bin</div>
            <div className="vergil-row-desc">Review deleted items across local drives with explicit confirmation before removal.</div>
          </div>
          <button type="button" className="vergil-btn vergil-btn-secondary" disabled>
            Review
          </button>
        </div>
      </section>

      {/* Windows Maintenance */}
      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <Wrench size={15} color="#8B949E" />
            <h3 className="vergil-panel-title">Windows Maintenance</h3>
          </div>
          <StatusBadge label="Not implemented" tone="neutral" />
        </div>

        <div className="vergil-row-item">
          <div>
            <div className="vergil-row-title">Component store cleanup</div>
            <div className="vergil-row-desc">
              Scoped to DISM /Online /Cleanup-Image /StartComponentCleanup (DISM /ResetBase is prohibited).
            </div>
          </div>
          <button type="button" className="vergil-btn vergil-btn-secondary" disabled>
            Review
          </button>
        </div>
      </section>

      {/* System Repair */}
      <section className="vergil-panel">
        <div className="vergil-panel-header">
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <ShieldAlert size={15} color="#8B949E" />
            <h3 className="vergil-panel-title">System Repair</h3>
          </div>
          <StatusBadge label="Elevation required (Future)" tone="neutral" />
        </div>

        <div className="vergil-row-item">
          <div>
            <div className="vergil-row-title">Windows image repair (DISM RestoreHealth)</div>
            <div className="vergil-row-desc">Inspects and repairs Windows Component Store with explicit user confirmation.</div>
          </div>
          <button type="button" className="vergil-btn vergil-btn-secondary" disabled>
            Review
          </button>
        </div>

        <div className="vergil-row-item">
          <div>
            <div className="vergil-row-title">System file repair (SFC /scannow)</div>
            <div className="vergil-row-desc">Verifies and restores protected Windows system files with explicit user confirmation.</div>
          </div>
          <button type="button" className="vergil-btn vergil-btn-secondary" disabled>
            Review
          </button>
        </div>
      </section>
    </>
  );
}
