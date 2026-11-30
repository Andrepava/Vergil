import { Fragment, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  AlertTriangle,
  CheckCircle2,
  ChevronDown,
  ChevronRight,
  Lock,
  Play,
  RefreshCw,
  Search,
  ShieldAlert,
  SlidersHorizontal,
  Trash2,
  Wrench
} from 'lucide-react';
import { PageHeader } from '../components/PageHeader';
import { StatusBadge, type BadgeTone } from '../components/StatusBadge';
import type {
  MaintenanceCategory,
  MaintenanceOperationDefinition,
  MaintenanceOperationStatus,
  MaintenanceStateSnapshot
} from '../types/telemetry';
import {
  executeMaintenanceOperation,
  previewMaintenanceOperation,
  requestMaintenanceState
} from '../services/hostBridge';

interface MaintenancePageProps {
  hostAvailable: boolean;
  onOperationCompleted?: () => void;
}

function formatBytes(bytes: number): string {
  if (bytes <= 0) return '0 B';
  if (bytes < 1024) return `${bytes} B`;
  const kb = bytes / 1024;
  if (kb < 1024) return `${kb.toFixed(1)} KB`;
  const mb = kb / 1024;
  if (mb < 1024) return `${mb.toFixed(1)} MB`;
  return `${(mb / 1024).toFixed(2)} GB`;
}

function formatDuration(ms: number): string {
  if (ms < 1000) return `${ms} ms`;
  const sec = ms / 1000;
  if (sec < 60) return `${sec.toFixed(1)} s`;
  const m = Math.floor(sec / 60);
  const rem = Math.round(sec % 60);
  return `${m}m ${rem}s`;
}

function formatTimestamp(iso?: string | null): string {
  if (!iso) return '—';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '—';
  return d.toLocaleString(undefined, {
    year: 'numeric',
    month: 'short',
    day: '2-digit',
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit'
  });
}

function statusLabel(status: MaintenanceOperationStatus): string {
  switch (status) {
    case 'NotRun':
      return 'Not run';
    case 'PreviewReady':
      return 'Preview ready';
    case 'Running':
      return 'Running';
    case 'Completed':
      return 'Completed';
    case 'PartiallyCompleted':
      return 'Partially completed';
    case 'Failed':
      return 'Failed';
    case 'Skipped':
      return 'Skipped';
    case 'Unavailable':
      return 'Unavailable';
    case 'Inconclusive':
      return 'Inconclusive';
  }
}

function statusTone(status: MaintenanceOperationStatus): BadgeTone {
  switch (status) {
    case 'Completed':
      return 'normal';
    case 'Running':
    case 'PreviewReady':
      return 'accent';
    case 'PartiallyCompleted':
    case 'Failed':
    case 'Inconclusive':
      return 'warning';
    case 'NotRun':
    case 'Skipped':
    case 'Unavailable':
    default:
      return 'neutral';
  }
}

const CATEGORY_SECTIONS: Array<{
  id: MaintenanceCategory;
  title: string;
  badge: string;
  icon: typeof Trash2;
}> = [
  { id: 'Cleanup', title: 'System Cleanup', badge: 'Standard User · Preview Required', icon: Trash2 },
  { id: 'WindowsMaintenance', title: 'Windows Maintenance', badge: 'Elevated Servicing', icon: Wrench },
  { id: 'SystemRepair', title: 'System Repair', badge: 'Elevated Servicing · Confirmation Required', icon: ShieldAlert }
];

export function MaintenancePage({ hostAvailable, onOperationCompleted }: MaintenancePageProps) {
  const [state, setState] = useState<MaintenanceStateSnapshot | null>(null);
  const [selectedOpId, setSelectedOpId] = useState<string | null>(null); // Never preselect any destructive action
  const [confirmed, setConfirmed] = useState(false);
  const [busyAction, setBusyAction] = useState(false);
  const [banner, setBanner] = useState<{ text: string; tone: BadgeTone } | null>(null);
  const [expandedRowKey, setExpandedRowKey] = useState<string | null>(null);

  const wasRunningRef = useRef(false);

  const refreshState = useCallback(async () => {
    if (!hostAvailable) return;
    const snap = await requestMaintenanceState();
    if (snap) {
      setState(snap);
      if (wasRunningRef.current && !snap.progress.isRunning) {
        onOperationCompleted?.();
      }
      wasRunningRef.current = snap.progress.isRunning;
    }
  }, [hostAvailable, onOperationCompleted]);

  useEffect(() => {
    void refreshState();
  }, [refreshState]);

  const isRunning = state?.progress.isRunning ?? false;

  // Poll every 1s only while an operation is actively executing.
  useEffect(() => {
    if (!hostAvailable || !isRunning) return;
    const timer = window.setInterval(() => {
      void refreshState();
    }, 1000);
    return () => window.clearInterval(timer);
  }, [hostAvailable, isRunning, refreshState]);

  const catalog = state?.catalog ?? [];
  const progress = state?.progress;
  const recommendations = state?.recommendations ?? [];
  const recentResults = state?.recentResults ?? [];
  const latestByOp = state?.latestByOperationId ?? {};
  const tempPreview = state?.latestTempPreview ?? null;
  const rbPreview = state?.latestRecycleBinPreview ?? null;

  const selectedDef: MaintenanceOperationDefinition | null = useMemo(
    () => catalog.find((d) => d.operationId === selectedOpId) ?? null,
    [catalog, selectedOpId]
  );

  // Reset confirmation whenever user changes selected operation.
  const handleSelectOperation = (operationId: string) => {
    if (isRunning) return;
    setSelectedOpId(operationId);
    setConfirmed(false);
    setBanner(null);
  };

  const handleGeneratePreview = async (operationId: string) => {
    if (!hostAvailable || isRunning) return;
    setSelectedOpId(operationId);
    setConfirmed(false);
    setBusyAction(true);
    setBanner(null);
    try {
      const resp = await previewMaintenanceOperation(operationId);
      setBanner({ text: resp.message, tone: resp.ok ? 'accent' : 'warning' });
      await refreshState();
    } finally {
      setBusyAction(false);
    }
  };

  const activePreviewId = useMemo(() => {
    if (!selectedDef) return undefined;
    if (selectedDef.operationId === 'cleanup:tempFiles') return tempPreview?.previewId;
    if (selectedDef.operationId === 'cleanup:recycleBin') return rbPreview?.isAvailable ? rbPreview.previewId : undefined;
    return undefined;
  }, [selectedDef, tempPreview, rbPreview]);

  const canExecuteSelected = useMemo(() => {
    if (!hostAvailable || !selectedDef || isRunning || busyAction || !confirmed) {
      return false;
    }
    if (selectedDef.supportsPreview) {
      return Boolean(activePreviewId);
    }
    return true;
  }, [hostAvailable, selectedDef, isRunning, busyAction, confirmed, activePreviewId]);

  const handleExecuteSelected = async () => {
    if (!selectedDef || !canExecuteSelected) return;
    setBusyAction(true);
    setBanner(null);
    try {
      const resp = await executeMaintenanceOperation(
        selectedDef.operationId,
        true,
        activePreviewId
      );
      if (resp.started) {
        wasRunningRef.current = true;
        setConfirmed(false);
        setBanner({ text: resp.message, tone: 'accent' });
        await refreshState();
      } else {
        setBanner({ text: resp.message, tone: 'warning' });
      }
    } finally {
      setBusyAction(false);
    }
  };

  // Current step indicator for the 5-step guided flow
  const currentStep = useMemo(() => {
    if (isRunning) return 4;
    if (!selectedDef) return 1;
    if (selectedDef.supportsPreview && !activePreviewId) return 2;
    if (!confirmed) return 3;
    return 3;
  }, [isRunning, selectedDef, activePreviewId, confirmed]);

  return (
    <>
      <PageHeader
        title="Maintenance"
        subtitle="Controlled, individually reviewed Windows cleanup and servicing operations with explicit manual confirmation"
        rightSlot={
          <StatusBadge
            label={isRunning ? 'Operation in progress' : 'Manual confirmation enforced'}
            tone={isRunning ? 'accent' : 'normal'}
          />
        }
      />

      {/* 5-Step Workflow Status Header */}
      <section className="vergil-panel" style={{ display: 'flex', flexDirection: 'column', gap: '12px' }}>
        <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '16px', flexWrap: 'wrap' }}>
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
              <h2 className="vergil-panel-title">Guided maintenance workflow</h2>
              <p style={{ margin: '2px 0 0', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
                1. Select operation · 2. Preview / review scope · 3. Confirm explicitly · 4. Execute · 5. Inspect persisted result
              </p>
            </div>
          </div>

          <div style={{ display: 'flex', gap: '6px', flexWrap: 'wrap' }}>
            {[
              { n: 1, label: '1. Select' },
              { n: 2, label: '2. Preview / Review' },
              { n: 3, label: '3. Confirm' },
              { n: 4, label: '4. Execute' },
              { n: 5, label: '5. Result' }
            ].map((s) => (
              <StatusBadge
                key={s.n}
                label={s.label}
                tone={currentStep === s.n ? 'accent' : recentResults.length > 0 && s.n === 5 && !isRunning ? 'normal' : 'neutral'}
              />
            ))}
          </div>
        </div>

        {/* Distinct Active Execution & Progress Banner */}
        {isRunning && progress && (
          <div
            style={{
              padding: '12px 14px',
              borderRadius: 'var(--radius-sm)',
              backgroundColor: 'rgba(88, 166, 255, 0.08)',
              border: '1px solid var(--accent-primary)',
              display: 'flex',
              flexDirection: 'column',
              gap: '8px'
            }}
          >
            <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px' }}>
              <div style={{ display: 'flex', alignItems: 'center', gap: '8px', fontSize: '13px', fontWeight: 600 }}>
                <RefreshCw size={15} color="#58A6FF" />
                <span>Executing: {progress.activeOperationName}</span>
              </div>
              <span className="vergil-mono" style={{ fontSize: '12px', color: 'var(--accent-primary)' }}>
                {progress.progressPercent !== null && progress.progressPercent !== undefined
                  ? `${progress.progressPercent}%`
                  : 'In progress...'}
              </span>
            </div>

            <div style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
              {progress.statusMessage}
            </div>

            {/* Real determinate bar when percent is reported, indeterminate visual bar otherwise */}
            <div
              style={{
                width: '100%',
                height: '6px',
                borderRadius: '3px',
                backgroundColor: 'var(--bg-canvas)',
                overflow: 'hidden',
                border: '1px solid var(--border-subtle)'
              }}
            >
              {progress.progressPercent !== null && progress.progressPercent !== undefined ? (
                <div
                  style={{
                    width: `${Math.max(2, Math.min(100, progress.progressPercent))}%`,
                    height: '100%',
                    backgroundColor: 'var(--accent-primary)',
                    transition: 'width 0.3s ease'
                  }}
                />
              ) : (
                <div
                  style={{
                    width: '35%',
                    height: '100%',
                    backgroundColor: 'var(--accent-primary)',
                    opacity: 0.75
                  }}
                />
              )}
            </div>

            {progress.isServicingOperation && (
              <div style={{ fontSize: '11.5px', color: 'var(--text-muted)' }}>
                Servicing safety active: Windows servicing cannot be force-cancelled once started and runs detached so closing VERGIL will never interrupt or corrupt Windows servicing.
              </div>
            )}
          </div>
        )}

        {banner && (
          <div
            style={{
              padding: '8px 12px',
              borderRadius: 'var(--radius-sm)',
              backgroundColor: 'var(--bg-canvas)',
              border: '1px solid var(--border-muted)',
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'space-between',
              gap: '10px',
              fontSize: '12.5px'
            }}
          >
            <span>{banner.text}</span>
            <StatusBadge
              label={banner.tone === 'warning' ? 'Notice' : banner.tone === 'normal' ? 'Done' : 'Status'}
              tone={banner.tone}
            />
          </div>
        )}
      </section>

      {/* Diagnostic-Driven Recommendations (Advisory Only — Never Auto-Executed) */}
      {recommendations.length > 0 && (
        <section className="vergil-panel" style={{ display: 'flex', flexDirection: 'column', gap: '10px', borderColor: 'rgba(210, 153, 34, 0.45)' }}>
          <div className="vergil-panel-header" style={{ marginBottom: 0 }}>
            <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
              <AlertTriangle size={15} color="#D29922" />
              <h3 className="vergil-panel-title">Recommendations from Diagnostics</h3>
            </div>
            <StatusBadge label="Advisory only · Manual review required" tone="warning" />
          </div>

          {recommendations.map((rec) => (
            <div
              key={`${rec.operationId}-${rec.sourceDiagnosticCheckId}`}
              className="vergil-row-item"
              style={{ alignItems: 'center', gap: '12px' }}
            >
              <div>
                <div className="vergil-row-title">{rec.title}</div>
                <div className="vergil-row-desc">
                  {rec.reason} (Source: {rec.sourceDiagnosticCheckId} · {formatTimestamp(rec.sourceCompletedAtUtc)})
                </div>
              </div>
              <button
                type="button"
                className="vergil-btn vergil-btn-secondary"
                disabled={isRunning || !hostAvailable}
                onClick={() => handleSelectOperation(rec.operationId)}
              >
                Review
              </button>
            </div>
          ))}
        </section>
      )}

      {/* Operation Selection Categories */}
      {CATEGORY_SECTIONS.map((section) => {
        const Icon = section.icon;
        const ops = catalog.filter((c) => c.category === section.id);
        return (
          <section key={section.id} className="vergil-panel">
            <div className="vergil-panel-header">
              <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                <Icon size={15} color="#58A6FF" />
                <h3 className="vergil-panel-title">{section.title}</h3>
              </div>
              <StatusBadge label={section.badge} tone="neutral" />
            </div>

            {ops.map((op) => {
              const isSelected = selectedOpId === op.operationId;
              const isThisRunning = isRunning && progress?.activeOperationId === op.operationId;
              const latest = latestByOp[op.operationId];
              const effectiveStatus: MaintenanceOperationStatus = isThisRunning
                ? 'Running'
                : op.operationId === 'cleanup:tempFiles' && tempPreview
                  ? 'PreviewReady'
                  : op.operationId === 'cleanup:recycleBin' && rbPreview?.isAvailable
                    ? 'PreviewReady'
                    : latest?.status ?? 'NotRun';

              return (
                <div
                  key={op.operationId}
                  className="vergil-row-item"
                  style={{
                    padding: '10px 12px',
                    marginBottom: '6px',
                    borderRadius: 'var(--radius-sm)',
                    border: `1px solid ${isThisRunning ? 'var(--accent-primary)' : isSelected ? 'var(--accent-primary)' : 'var(--border-muted)'}`,
                    backgroundColor: isSelected ? 'rgba(88, 166, 255, 0.06)' : 'var(--bg-canvas)',
                    alignItems: 'center',
                    gap: '12px'
                  }}
                >
                  <div style={{ flex: 1 }}>
                    <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
                      <span className="vergil-row-title">{op.displayName}</span>
                      <StatusBadge label={statusLabel(effectiveStatus)} tone={statusTone(effectiveStatus)} />
                      {op.requiresElevation && <StatusBadge label="Admin (UAC)" tone="accent" />}
                      {op.usesWindowsUpdate && <StatusBadge label="May use Windows Update" tone="warning" />}
                    </div>
                    <div className="vergil-row-desc" style={{ marginTop: '3px' }}>
                      {op.purpose}
                    </div>
                    <div style={{ fontSize: '11.5px', color: 'var(--text-muted)', marginTop: '3px' }}>
                      Expected duration: {op.expectedDuration}
                    </div>
                  </div>

                  <div style={{ display: 'flex', gap: '8px', flexShrink: 0 }}>
                    {op.supportsPreview && (
                      <button
                        type="button"
                        className="vergil-btn vergil-btn-secondary"
                        disabled={!hostAvailable || isRunning || busyAction}
                        onClick={() => void handleGeneratePreview(op.operationId)}
                      >
                        <Search size={13} />
                        <span>Preview</span>
                      </button>
                    )}
                    <button
                      type="button"
                      className={`vergil-btn ${isSelected ? 'vergil-btn-primary' : 'vergil-btn-secondary'}`}
                      disabled={!hostAvailable || isRunning}
                      onClick={() => handleSelectOperation(op.operationId)}
                    >
                      <span>{isSelected ? 'Reviewing' : 'Review'}</span>
                    </button>
                  </div>
                </div>
              );
            })}
          </section>
        );
      })}

      {/* Step 2 & 3: Selected Operation Review, Preview Details & Explicit Confirmation */}
      {selectedDef && !isRunning && (
        <section
          className="vergil-panel"
          style={{
            display: 'flex',
            flexDirection: 'column',
            gap: '14px',
            borderColor: 'var(--accent-primary)'
          }}
        >
          <div className="vergil-panel-header" style={{ marginBottom: 0 }}>
            <div>
              <h3 className="vergil-panel-title">Review & confirm: {selectedDef.displayName}</h3>
              <div className="vergil-mono" style={{ fontSize: '11.5px', color: 'var(--text-muted)', marginTop: '3px' }}>
                Scope: {selectedDef.exactCommandOrScope}
              </div>
            </div>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ height: '28px', fontSize: '12px' }}
              onClick={() => {
                setSelectedOpId(null);
                setConfirmed(false);
              }}
            >
              Close review
            </button>
          </div>

          <div
            style={{
              display: 'grid',
              gridTemplateColumns: 'repeat(auto-fit, minmax(220px, 1fr))',
              gap: '10px',
              padding: '10px 12px',
              borderRadius: 'var(--radius-sm)',
              backgroundColor: 'var(--bg-canvas)',
              border: '1px solid var(--border-muted)',
              fontSize: '12.5px'
            }}
          >
            <div>
              <div style={{ fontWeight: 600, marginBottom: '3px' }}>Purpose</div>
              <div style={{ color: 'var(--text-secondary)', lineHeight: 1.45 }}>{selectedDef.purpose}</div>
            </div>
            <div>
              <div style={{ fontWeight: 600, marginBottom: '3px' }}>Consequences & Guardrails</div>
              <div style={{ color: 'var(--text-secondary)', lineHeight: 1.45 }}>{selectedDef.consequences}</div>
            </div>
            <div>
              <div style={{ fontWeight: 600, marginBottom: '3px' }}>Execution Profile</div>
              <div style={{ color: 'var(--text-secondary)', lineHeight: 1.5 }}>
                <div>Duration: {selectedDef.expectedDuration}</div>
                <div>Privilege: {selectedDef.requiresElevation ? 'Elevated via Vergil.Launcher (UAC)' : 'Standard User'}</div>
                <div>Restart: {selectedDef.mayRequireRestart ? 'Manual restart may be recommended afterward (never automatic)' : 'Not typically required'}</div>
                {selectedDef.usesWindowsUpdate && (
                  <div style={{ color: '#D29922', marginTop: '3px' }}>
                    Network disclosure: DISM /RestoreHealth may contact Windows Update to download healthy source files.
                  </div>
                )}
              </div>
            </div>
          </div>

          {/* Preview Panel for Temporary Files */}
          {selectedDef.operationId === 'cleanup:tempFiles' && (
            <div
              style={{
                padding: '12px',
                borderRadius: 'var(--radius-sm)',
                backgroundColor: 'var(--bg-canvas)',
                border: '1px solid var(--border-subtle)',
                display: 'flex',
                flexDirection: 'column',
                gap: '10px'
              }}
            >
              <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '10px' }}>
                <strong style={{ fontSize: '13px' }}>Temporary Files Preview</strong>
                <button
                  type="button"
                  className="vergil-btn vergil-btn-secondary"
                  style={{ height: '28px', fontSize: '12px' }}
                  disabled={busyAction}
                  onClick={() => void handleGeneratePreview('cleanup:tempFiles')}
                >
                  <Search size={13} />
                  <span>{tempPreview ? 'Refresh Preview' : 'Generate Preview'}</span>
                </button>
              </div>

              {!tempPreview ? (
                <div style={{ fontSize: '12.5px', color: 'var(--text-secondary)' }}>
                  Generate a live preview first to inspect allowlisted current-user temporary directories, eligible file count, and estimated recoverable space before confirmation is enabled.
                </div>
              ) : (
                <>
                  <div style={{ display: 'flex', flexWrap: 'wrap', gap: '16px', fontSize: '12.5px' }}>
                    <span>
                      <strong>Eligible files:</strong> <span className="vergil-mono">{tempPreview.eligibleFileCount.toLocaleString()}</span>
                    </span>
                    <span>
                      <strong>Estimated recoverable:</strong> <span className="vergil-mono">{formatBytes(tempPreview.estimatedRecoverableBytes)}</span>
                    </span>
                    <span style={{ color: 'var(--text-secondary)' }}>
                      Excluded: {tempPreview.excludedActiveOrRecentCount} recent · {tempPreview.excludedLockedCount} locked · {tempPreview.excludedReparseOrHardLinkCount} reparse/hard-link · {tempPreview.excludedProtectedCount} protected
                    </span>
                  </div>

                  <div className="vergil-mono" style={{ fontSize: '11.5px', color: 'var(--text-muted)' }}>
                    Allowlisted roots: {tempPreview.scannedRoots.join(' | ') || 'None'}
                  </div>

                  {tempPreview.sampleCandidates.length > 0 && (
                    <div style={{ maxHeight: '180px', overflow: 'auto', border: '1px solid var(--border-muted)', borderRadius: 'var(--radius-sm)' }}>
                      <table className="vergil-table">
                        <thead>
                          <tr>
                            <th>Relative Path (Largest Candidates)</th>
                            <th>Size</th>
                            <th>Last Modified</th>
                          </tr>
                        </thead>
                        <tbody>
                          {tempPreview.sampleCandidates.slice(0, 20).map((c) => (
                            <tr key={c.candidateId}>
                              <td className="vergil-mono" style={{ fontSize: '11.5px' }}>
                                {c.directoryLabel}\{c.relativeName}
                              </td>
                              <td className="vergil-mono" style={{ fontSize: '11.5px', whiteSpace: 'nowrap' }}>
                                {formatBytes(c.sizeBytes)}
                              </td>
                              <td style={{ fontSize: '11.5px', color: 'var(--text-secondary)', whiteSpace: 'nowrap' }}>
                                {formatTimestamp(c.lastWriteUtc)}
                              </td>
                            </tr>
                          ))}
                        </tbody>
                      </table>
                    </div>
                  )}
                </>
              )}
            </div>
          )}

          {/* Preview Panel for Recycle Bin */}
          {selectedDef.operationId === 'cleanup:recycleBin' && (
            <div
              style={{
                padding: '12px',
                borderRadius: 'var(--radius-sm)',
                backgroundColor: 'var(--bg-canvas)',
                border: '1px solid var(--border-subtle)',
                display: 'flex',
                flexDirection: 'column',
                gap: '8px'
              }}
            >
              <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '10px' }}>
                <strong style={{ fontSize: '13px' }}>Recycle Bin Preview (Current User)</strong>
                <button
                  type="button"
                  className="vergil-btn vergil-btn-secondary"
                  style={{ height: '28px', fontSize: '12px' }}
                  disabled={busyAction}
                  onClick={() => void handleGeneratePreview('cleanup:recycleBin')}
                >
                  <Search size={13} />
                  <span>{rbPreview ? 'Refresh Preview' : 'Inspect Recycle Bin'}</span>
                </button>
              </div>

              {!rbPreview ? (
                <div style={{ fontSize: '12.5px', color: 'var(--text-secondary)' }}>
                  Click Inspect Recycle Bin to check item count and recoverable space before confirmation is enabled.
                </div>
              ) : !rbPreview.isAvailable ? (
                <div style={{ fontSize: '12.5px', color: '#D29922' }}>
                  {rbPreview.unavailableReason ?? 'Unable to inspect Recycle Bin.'}
                </div>
              ) : (
                <div style={{ display: 'flex', flexWrap: 'wrap', gap: '18px', fontSize: '12.5px' }}>
                  <span>
                    <strong>Items:</strong> <span className="vergil-mono">{rbPreview.itemCount.toLocaleString()}</span>
                  </span>
                  <span>
                    <strong>Estimated recoverable:</strong> <span className="vergil-mono">{formatBytes(rbPreview.estimatedRecoverableBytes)}</span>
                  </span>
                  <span style={{ color: '#D29922' }}>
                    Warning: Emptying the Recycle Bin permanently deletes these items and cannot be undone.
                  </span>
                </div>
              )}
            </div>
          )}

          {/* Explicit Confirmation Checkbox & Execute Button */}
          <div
            style={{
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'space-between',
              gap: '14px',
              flexWrap: 'wrap',
              paddingTop: '10px',
              borderTop: '1px solid var(--border-muted)'
            }}
          >
            <label style={{ display: 'flex', alignItems: 'center', gap: '8px', fontSize: '12.5px', cursor: 'pointer' }}>
              <input
                type="checkbox"
                checked={confirmed}
                disabled={selectedDef.supportsPreview && !activePreviewId}
                onChange={(e) => setConfirmed(e.target.checked)}
              />
              <span>
                {selectedDef.isIrreversible
                  ? `I have reviewed the preview and confirm permanent execution of ${selectedDef.displayName}.`
                  : `I have reviewed the command, consequences, and disclosures and confirm running ${selectedDef.displayName}.`}
              </span>
            </label>

            <button
              type="button"
              className="vergil-btn vergil-btn-primary"
              disabled={!canExecuteSelected}
              onClick={() => void handleExecuteSelected()}
            >
              {selectedDef.requiresElevation ? <Lock size={14} /> : <Play size={14} />}
              <span>Confirm & Execute</span>
            </button>
          </div>
        </section>
      )}

      {/* Step 5: Persisted Recent Maintenance Results */}
      <section className="vergil-table-wrap">
        <div
          style={{
            padding: '12px 14px',
            borderBottom: '1px solid var(--border-subtle)',
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'space-between'
          }}
        >
          <h3 className="vergil-panel-title">Recent maintenance results</h3>
          <StatusBadge
            label={recentResults.length > 0 ? `${recentResults.length} recorded` : 'No maintenance runs yet'}
            tone={recentResults.length > 0 ? 'accent' : 'neutral'}
          />
        </div>
        <table className="vergil-table">
          <thead>
            <tr>
              <th>Operation</th>
              <th>Status</th>
              <th>Summary</th>
              <th>Executed</th>
              <th>Duration</th>
              <th>Details</th>
            </tr>
          </thead>
          <tbody>
            {recentResults.length === 0 ? (
              <tr>
                <td colSpan={6} style={{ textAlign: 'center', color: 'var(--text-secondary)', padding: '24px 14px' }}>
                  No maintenance or repair operations have been executed yet. Select an operation above to preview or review.
                </td>
              </tr>
            ) : (
              recentResults.map((res, idx) => {
                const rowKey = `${res.operationId}-${res.completedAtUtc}-${idx}`;
                const expanded = expandedRowKey === rowKey;

                return (
                  <Fragment key={rowKey}>
                    <tr onClick={() => setExpandedRowKey(expanded ? null : rowKey)} style={{ cursor: 'pointer' }}>
                      <td>
                        <div style={{ fontWeight: 500 }}>{res.displayName}</div>
                        <div style={{ fontSize: '11.5px', color: 'var(--text-muted)' }}>
                          {res.usedElevation ? 'Elevated Servicing' : 'Standard User'}
                          {res.restartRecommended ? ' · Manual restart recommended' : ''}
                        </div>
                      </td>
                      <td>
                        <StatusBadge label={statusLabel(res.status)} tone={statusTone(res.status)} />
                      </td>
                      <td style={{ maxWidth: '380px', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
                        {res.summary}
                      </td>
                      <td style={{ fontSize: '12px', whiteSpace: 'nowrap', color: 'var(--text-secondary)' }}>
                        {formatTimestamp(res.completedAtUtc)}
                      </td>
                      <td className="vergil-mono" style={{ fontSize: '12px', whiteSpace: 'nowrap' }}>
                        {formatDuration(res.durationMs)}
                      </td>
                      <td>
                        <button
                          type="button"
                          className="vergil-btn vergil-btn-secondary"
                          style={{ height: '26px', fontSize: '11.5px', padding: '0 8px' }}
                          onClick={(e) => {
                            e.stopPropagation();
                            setExpandedRowKey(expanded ? null : rowKey);
                          }}
                        >
                          {expanded ? <ChevronDown size={13} /> : <ChevronRight size={13} />}
                          <span>{expanded ? 'Hide' : 'Inspect'}</span>
                        </button>
                      </td>
                    </tr>
                    {expanded && (
                      <tr>
                        <td colSpan={6} style={{ backgroundColor: 'var(--bg-canvas)', padding: '14px 16px' }}>
                          <div style={{ display: 'flex', flexDirection: 'column', gap: '10px' }}>
                            <div
                              style={{
                                display: 'flex',
                                flexWrap: 'wrap',
                                gap: '16px',
                                fontSize: '12px',
                                color: 'var(--text-secondary)',
                                borderBottom: '1px solid var(--border-muted)',
                                paddingBottom: '8px'
                              }}
                            >
                              <span>
                                <strong>Source:</strong> {res.dataSource}
                              </span>
                              <span>
                                <strong>Exit Code:</strong> <span className="vergil-mono">{res.exitCode ?? 'n/a'}</span>
                              </span>
                              {(res.deletedFileCount > 0 || res.deletedBytes > 0 || res.skippedCount > 0 || res.failedCount > 0) && (
                                <span>
                                  <strong>Cleanup:</strong> {res.deletedFileCount} deleted ({formatBytes(res.deletedBytes)}), {res.skippedCount} skipped, {res.failedCount} failed
                                </span>
                              )}
                              {res.restartRecommended && (
                                <span style={{ color: '#D29922', display: 'inline-flex', alignItems: 'center', gap: '4px' }}>
                                  <CheckCircle2 size={13} /> Manual restart recommended (never automatic)
                                </span>
                              )}
                            </div>

                            {res.details.length > 0 && (
                              <ul style={{ margin: 0, paddingLeft: '18px', fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.55 }}>
                                {res.details.map((line, dIdx) => (
                                  <li key={dIdx}>{line}</li>
                                ))}
                              </ul>
                            )}

                            {res.rawOutputExcerpt && (
                              <div>
                                <div style={{ fontSize: '12px', fontWeight: 600, marginBottom: '6px' }}>
                                  Bounded Tool Output Excerpt
                                </div>
                                <pre
                                  className="vergil-mono"
                                  style={{
                                    margin: 0,
                                    padding: '10px 12px',
                                    borderRadius: 'var(--radius-sm)',
                                    backgroundColor: '#0A0E14',
                                    border: '1px solid var(--border-muted)',
                                    fontSize: '11.5px',
                                    lineHeight: 1.45,
                                    maxHeight: '220px',
                                    overflow: 'auto',
                                    whiteSpace: 'pre-wrap',
                                    wordBreak: 'break-word',
                                    color: 'var(--text-secondary)'
                                  }}
                                >
                                  {res.rawOutputExcerpt}
                                </pre>
                              </div>
                            )}
                          </div>
                        </td>
                      </tr>
                    )}
                  </Fragment>
                );
              })
            )}
          </tbody>
        </table>
      </section>
    </>
  );
}
