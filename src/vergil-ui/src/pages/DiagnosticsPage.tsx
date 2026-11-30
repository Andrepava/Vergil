import { Fragment, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  Activity,
  BatteryCharging,
  ChevronDown,
  ChevronRight,
  Download,
  HardDrive,
  Lock,
  Monitor,
  Play,
  RefreshCw,
  ShieldCheck,
  Square
} from 'lucide-react';
import { PageHeader } from '../components/PageHeader';
import { StatusBadge, type BadgeTone } from '../components/StatusBadge';
import type {
  DiagnosticCheckDefinition,
  DiagnosticCheckResult,
  DiagnosticCheckStatus,
  DiagnosticDomain,
  DiagnosticsStateSnapshot,
  TelemetrySnapshotEnvelope
} from '../types/telemetry';
import {
  cancelDiagnosticsRun,
  exportBatteryReport,
  requestDiagnosticsState,
  startDiagnosticsRun
} from '../services/hostBridge';

interface DiagnosticsPageProps {
  snapshot: TelemetrySnapshotEnvelope | null;
  hostAvailable: boolean;
  onRunCompleted?: () => void;
}

const DOMAIN_META: Array<{
  id: DiagnosticDomain;
  title: string;
  description: string;
  icon: typeof Monitor;
}> = [
  {
    id: 'System',
    title: 'System',
    description: 'Windows version & build info, pending restart indicators, startup inventory, and Event Log error/shutdown inspection.',
    icon: Monitor
  },
  {
    id: 'Storage',
    title: 'Storage',
    description: 'Physical drive health & SMART assessment, logical volume capacity, dirty-bit query, and strictly read-only CHKDSK.',
    icon: HardDrive
  },
  {
    id: 'Integrity',
    title: 'Windows Integrity',
    description: 'Read-only SFC /verifyonly and DISM /CheckHealth, /ScanHealth, and /AnalyzeComponentStore (never runs repairs).',
    icon: ShieldCheck
  },
  {
    id: 'Power',
    title: 'Battery & Power',
    description: 'Battery wear & cycle assessment, Windows powercfg /batteryreport generation with optional export, and power events.',
    icon: BatteryCharging
  }
];

function statusLabel(status: DiagnosticCheckStatus): string {
  switch (status) {
    case 'NotRun':
      return 'Not run';
    case 'Running':
      return 'Running';
    case 'Passed':
      return 'Passed';
    case 'FindingsDetected':
      return 'Findings detected';
    case 'Failed':
      return 'Failed';
    case 'Cancelled':
      return 'Cancelled';
    case 'Unavailable':
      return 'Unavailable';
    case 'Inconclusive':
      return 'Inconclusive';
  }
}

function statusTone(status: DiagnosticCheckStatus): BadgeTone {
  switch (status) {
    case 'Passed':
      return 'normal';
    case 'Running':
      return 'accent';
    case 'FindingsDetected':
    case 'Failed':
    case 'Inconclusive':
      return 'warning';
    case 'NotRun':
    case 'Cancelled':
    case 'Unavailable':
    default:
      return 'neutral';
  }
}

function findingSeverityTone(severity: string): BadgeTone {
  const norm = severity.toLowerCase();
  if (norm === 'warning' || norm === 'error') return 'warning';
  return 'neutral';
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

function computeDomainSummary(
  domain: DiagnosticDomain,
  catalog: DiagnosticCheckDefinition[],
  latestByCheckId: Record<string, DiagnosticCheckResult>,
  activeCheckId?: string | null
): { status: DiagnosticCheckStatus; lastRunIso: string | null } {
  const defs = catalog.filter((d) => d.domain === domain);
  if (activeCheckId && defs.some((d) => d.checkId === activeCheckId)) {
    return { status: 'Running', lastRunIso: null };
  }

  const results = defs
    .map((d) => latestByCheckId[d.checkId])
    .filter((r): r is DiagnosticCheckResult => Boolean(r));

  if (results.length === 0) {
    return { status: 'NotRun', lastRunIso: null };
  }

  const newest = results.reduce((a, b) =>
    new Date(a.completedAtUtc).getTime() >= new Date(b.completedAtUtc).getTime() ? a : b
  );

  if (results.some((r) => r.status === 'Failed')) return { status: 'Failed', lastRunIso: newest.completedAtUtc };
  if (results.some((r) => r.status === 'FindingsDetected')) return { status: 'FindingsDetected', lastRunIso: newest.completedAtUtc };
  if (results.some((r) => r.status === 'Inconclusive')) return { status: 'Inconclusive', lastRunIso: newest.completedAtUtc };
  if (results.some((r) => r.status === 'Passed')) return { status: 'Passed', lastRunIso: newest.completedAtUtc };
  if (results.some((r) => r.status === 'Cancelled')) return { status: 'Cancelled', lastRunIso: newest.completedAtUtc };
  return { status: 'Unavailable', lastRunIso: newest.completedAtUtc };
}

export function DiagnosticsPage({ snapshot, hostAvailable, onRunCompleted }: DiagnosticsPageProps) {
  const [diagState, setDiagState] = useState<DiagnosticsStateSnapshot | null>(null);
  const [selectedIds, setSelectedIds] = useState<string[]>([]); // Never preselect expensive checks or auto-run
  const [domainFilter, setDomainFilter] = useState<'All' | DiagnosticDomain>('All');
  const [selectedVolume, setSelectedVolume] = useState<string>('C:');
  const [actionBanner, setActionBanner] = useState<{ text: string; tone: BadgeTone } | null>(null);
  const [busyAction, setBusyAction] = useState(false);
  const [expandedKey, setExpandedKey] = useState<string | null>(null);

  const wasRunningRef = useRef(false);

  const availableVolumes = useMemo(() => {
    const vols = snapshot?.storage.logicalVolumes ?? [];
    if (vols.length === 0) {
      return [{ driveLetter: 'C:', label: 'System Volume', fileSystem: 'NTFS' }];
    }
    return vols.map((v) => ({
      driveLetter: v.driveLetter.endsWith(':') ? v.driveLetter : `${v.driveLetter}:`,
      label: v.label || 'Local Volume',
      fileSystem: v.fileSystem || 'Unknown'
    }));
  }, [snapshot]);

  useEffect(() => {
    if (availableVolumes.length > 0 && !availableVolumes.some((v) => v.driveLetter === selectedVolume)) {
      setSelectedVolume(availableVolumes[0].driveLetter);
    }
  }, [availableVolumes, selectedVolume]);

  const refreshState = useCallback(async () => {
    if (!hostAvailable) return;
    const state = await requestDiagnosticsState();
    if (state) {
      setDiagState(state);
      if (wasRunningRef.current && !state.progress.isRunning) {
        onRunCompleted?.();
      }
      wasRunningRef.current = state.progress.isRunning;
    }
  }, [hostAvailable, onRunCompleted]);

  // Load persisted diagnostic catalog and past results (never starts any scan automatically).
  useEffect(() => {
    void refreshState();
  }, [refreshState]);

  const isRunning = diagState?.progress.isRunning ?? false;

  // Poll state every 1s only while a diagnostic run is actively executing.
  useEffect(() => {
    if (!hostAvailable || !isRunning) return;
    const timer = window.setInterval(() => {
      void refreshState();
    }, 1000);
    return () => window.clearInterval(timer);
  }, [hostAvailable, isRunning, refreshState]);

  const catalog = diagState?.catalog ?? [];
  const latestByCheckId = diagState?.latestByCheckId ?? {};
  const recentResults = diagState?.recentResults ?? [];
  const progress = diagState?.progress;

  const hasBatteryReport = Boolean(latestByCheckId['power:batteryReport']?.reportFilePath);

  const filteredCatalog = useMemo(
    () => (domainFilter === 'All' ? catalog : catalog.filter((c) => c.domain === domainFilter)),
    [catalog, domainFilter]
  );

  const selectedNeedsVolume = selectedIds.includes('storage:chkdskReadOnly');
  const selectedNeedsElevation = useMemo(
    () => catalog.some((c) => selectedIds.includes(c.checkId) && c.requiresElevation),
    [catalog, selectedIds]
  );

  const toggleCheck = (checkId: string) => {
    setSelectedIds((prev) =>
      prev.includes(checkId) ? prev.filter((id) => id !== checkId) : [...prev, checkId]
    );
  };

  const selectQuickStandardChecks = () => {
    const quickStd = catalog
      .filter((c) => c.speed === 'Quick' && !c.requiresElevation && c.checkId !== 'power:batteryReport')
      .map((c) => c.checkId);
    setSelectedIds(quickStd);
    setActionBanner({
      text: `Selected ${quickStd.length} quick standard-user checks (no elevation or comprehensive servicing scans included).`,
      tone: 'accent'
    });
  };

  const clearSelection = () => {
    setSelectedIds([]);
  };

  const handleRunSelected = async () => {
    if (!hostAvailable || selectedIds.length === 0 || isRunning) return;
    setBusyAction(true);
    setActionBanner(null);
    try {
      const resp = await startDiagnosticsRun(
        selectedIds,
        selectedNeedsVolume ? selectedVolume : undefined
      );
      if (resp.started) {
        wasRunningRef.current = true;
        setActionBanner({ text: resp.message, tone: 'accent' });
        await refreshState();
      } else {
        setActionBanner({ text: resp.message, tone: 'warning' });
      }
    } finally {
      setBusyAction(false);
    }
  };

  const handleCancelRun = async () => {
    if (!hostAvailable || !isRunning) return;
    setBusyAction(true);
    try {
      const resp = await cancelDiagnosticsRun();
      if (resp) {
        setActionBanner({
          text: resp.message,
          tone: resp.deferredForServicing ? 'warning' : 'neutral'
        });
        await refreshState();
      }
    } finally {
      setBusyAction(false);
    }
  };

  const handleExportBatteryReport = async () => {
    if (!hostAvailable) return;
    setBusyAction(true);
    try {
      const resp = await exportBatteryReport();
      setActionBanner({
        text: resp.message,
        tone: resp.exported ? 'normal' : resp.canceled ? 'neutral' : 'warning'
      });
    } finally {
      setBusyAction(false);
    }
  };

  return (
    <>
      <PageHeader
        title="Diagnostics"
        subtitle="Guided, strictly read-only Windows diagnostics — no automatic scans, repairs, or system modifications"
        rightSlot={
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <StatusBadge
              label={isRunning ? 'Scan in progress' : 'Read-only diagnostics'}
              tone={isRunning ? 'accent' : 'normal'}
            />
            {hasBatteryReport && (
              <button
                type="button"
                className="vergil-btn vergil-btn-secondary"
                disabled={!hostAvailable || busyAction}
                onClick={() => void handleExportBatteryReport()}
                title="Save a copy of the generated Windows HTML battery report"
              >
                <Download size={14} />
                <span>Export Battery Report</span>
              </button>
            )}
          </div>
        }
      />

      {/* Active Run Progress / Action Banner */}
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
              <Activity size={18} />
            </div>
            <div>
              <h2 className="vergil-panel-title">Guided diagnostic execution</h2>
              <p style={{ margin: '2px 0 0', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
                {isRunning && progress
                  ? `${progress.statusMessage ?? 'Running diagnostics...'} (${progress.completedCount}/${progress.totalCount})`
                  : 'Select individual checks below or choose Quick Standard Checks. Administrative checks prompt via Vergil.Launcher only when selected.'}
              </p>
            </div>
          </div>

          <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
            {!isRunning ? (
              <>
                <button
                  type="button"
                  className="vergil-btn vergil-btn-secondary"
                  disabled={!hostAvailable || catalog.length === 0}
                  onClick={selectQuickStandardChecks}
                >
                  <span>Select Quick Standard</span>
                </button>
                <button
                  type="button"
                  className="vergil-btn vergil-btn-secondary"
                  disabled={selectedIds.length === 0}
                  onClick={clearSelection}
                >
                  <span>Clear ({selectedIds.length})</span>
                </button>
                <button
                  type="button"
                  className="vergil-btn vergil-btn-primary"
                  disabled={!hostAvailable || selectedIds.length === 0 || busyAction}
                  onClick={() => void handleRunSelected()}
                >
                  <Play size={14} />
                  <span>
                    Run {selectedIds.length > 0 ? `${selectedIds.length} Selected` : 'Selected'}
                  </span>
                </button>
              </>
            ) : (
              <button
                type="button"
                className="vergil-btn vergil-btn-secondary"
                disabled={busyAction || progress?.cancellationRequested}
                onClick={() => void handleCancelRun()}
                title={
                  progress?.activeCheckIsServicing
                    ? 'Windows servicing scans (SFC/DISM) are never forcibly killed; cancels remaining queued checks'
                    : 'Stop the active diagnostic run'
                }
              >
                <Square size={14} />
                <span>
                  {progress?.cancellationRequested
                    ? 'Cancelling...'
                    : progress?.activeCheckIsServicing
                      ? 'Stop After Active Servicing Scan'
                      : 'Cancel Run'}
                </span>
              </button>
            )}
          </div>
        </div>

        {isRunning && progress && (
          <div
            style={{
              padding: '10px 12px',
              borderRadius: 'var(--radius-sm)',
              backgroundColor: 'var(--bg-canvas)',
              border: '1px solid var(--border-subtle)',
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'space-between',
              gap: '12px',
              fontSize: '12.5px'
            }}
          >
            <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
              <RefreshCw size={14} color="#58A6FF" />
              <span>
                Active: <strong>{progress.activeCheckName ?? 'Preparing...'}</strong>
                {progress.activeCheckIsServicing
                  ? ' — Windows servicing scan (will never be forcibly terminated)'
                  : ''}
              </span>
            </div>
            <span className="vergil-mono" style={{ color: 'var(--text-secondary)' }}>
              {progress.completedCount} / {progress.totalCount}
            </span>
          </div>
        )}

        {actionBanner && (
          <div
            style={{
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'space-between',
              gap: '10px',
              padding: '8px 12px',
              borderRadius: 'var(--radius-sm)',
              backgroundColor: 'var(--bg-canvas)',
              border: '1px solid var(--border-muted)',
              fontSize: '12.5px',
              color: 'var(--text-primary)'
            }}
          >
            <span>{actionBanner.text}</span>
            <StatusBadge
              label={actionBanner.tone === 'warning' ? 'Notice' : actionBanner.tone === 'normal' ? 'Done' : 'Status'}
              tone={actionBanner.tone}
            />
          </div>
        )}
      </section>

      {/* 2x2 Diagnostic Domain Overview Cards */}
      <section className="vergil-grid-2">
        {DOMAIN_META.map((domain) => {
          const Icon = domain.icon;
          const summary = computeDomainSummary(domain.id, catalog, latestByCheckId, progress?.activeCheckId);
          const isSelectedFilter = domainFilter === domain.id;

          return (
            <div
              key={domain.id}
              className="vergil-panel"
              style={{
                display: 'flex',
                flexDirection: 'column',
                justifyContent: 'space-between',
                gap: '14px',
                borderColor: isSelectedFilter ? 'var(--accent-primary)' : undefined
              }}
            >
              <div>
                <div className="vergil-panel-header" style={{ marginBottom: '8px' }}>
                  <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                    <Icon size={16} color="#58A6FF" />
                    <h3 className="vergil-panel-title">{domain.title}</h3>
                  </div>
                  <StatusBadge label={statusLabel(summary.status)} tone={statusTone(summary.status)} />
                </div>
                <p style={{ margin: 0, fontSize: '12.5px', color: 'var(--text-secondary)', lineHeight: 1.5 }}>
                  {domain.description}
                </p>
              </div>

              <div
                style={{
                  display: 'flex',
                  alignItems: 'center',
                  justifyContent: 'space-between',
                  paddingTop: '10px',
                  borderTop: '1px solid var(--border-muted)'
                }}
              >
                <span style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
                  Last run: {formatTimestamp(summary.lastRunIso)}
                </span>
                <button
                  type="button"
                  className="vergil-btn vergil-btn-secondary"
                  style={{ height: '28px', fontSize: '12px' }}
                  onClick={() => setDomainFilter(isSelectedFilter ? 'All' : domain.id)}
                >
                  {isSelectedFilter ? 'Show all domains' : `Filter ${domain.title}`}
                </button>
              </div>
            </div>
          );
        })}
      </section>

      {/* Check Selection Catalog */}
      <section className="vergil-panel" style={{ display: 'flex', flexDirection: 'column', gap: '12px' }}>
        <div className="vergil-panel-header" style={{ marginBottom: 0, flexWrap: 'wrap', gap: '10px' }}>
          <div>
            <h3 className="vergil-panel-title">Diagnostic checks</h3>
            <p style={{ margin: '2px 0 0', fontSize: '12px', color: 'var(--text-secondary)' }}>
              Quick checks complete in seconds; Comprehensive checks (CHKDSK, SFC, DISM deep scan) can take several minutes.
            </p>
          </div>
          <div style={{ display: 'flex', gap: '6px', flexWrap: 'wrap' }}>
            {(['All', 'System', 'Storage', 'Integrity', 'Power'] as const).map((tab) => (
              <button
                key={tab}
                type="button"
                className={`vergil-btn ${domainFilter === tab ? 'vergil-btn-primary' : 'vergil-btn-secondary'}`}
                style={{ height: '28px', fontSize: '12px', padding: '0 10px' }}
                onClick={() => setDomainFilter(tab)}
              >
                {tab}
              </button>
            ))}
          </div>
        </div>

        {selectedNeedsVolume && (
          <div
            style={{
              padding: '10px 12px',
              borderRadius: 'var(--radius-sm)',
              backgroundColor: 'var(--bg-canvas)',
              border: '1px solid var(--border-subtle)',
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'space-between',
              gap: '12px',
              flexWrap: 'wrap'
            }}
          >
            <div style={{ fontSize: '12.5px' }}>
              <strong>Target volume for read-only CHKDSK:</strong>{' '}
              <span style={{ color: 'var(--text-secondary)' }}>
                Active mounted volumes may show transient false positives while files change. No repair or dismount flags are ever used.
              </span>
            </div>
            <select
              aria-label="Target volume for read-only CHKDSK"
              value={selectedVolume}
              disabled={isRunning}
              onChange={(e) => setSelectedVolume(e.target.value)}
              style={{
                backgroundColor: 'var(--bg-surface)',
                color: 'var(--text-primary)',
                border: '1px solid var(--border-subtle)',
                borderRadius: 'var(--radius-sm)',
                padding: '5px 10px',
                fontSize: '12.5px'
              }}
            >
              {availableVolumes.map((v) => (
                <option key={v.driveLetter} value={v.driveLetter}>
                  {v.driveLetter} — {v.label} ({v.fileSystem})
                </option>
              ))}
            </select>
          </div>
        )}

        {selectedNeedsElevation && (
          <div
            style={{
              padding: '8px 12px',
              borderRadius: 'var(--radius-sm)',
              backgroundColor: 'var(--bg-canvas)',
              border: '1px solid var(--border-muted)',
              display: 'flex',
              alignItems: 'center',
              gap: '8px',
              fontSize: '12px',
              color: 'var(--text-secondary)'
            }}
          >
            <Lock size={14} color="#58A6FF" />
            <span>
              One or more selected checks require administrator privileges and will run through the trusted Vergil.Launcher / Vergil.Elevated helper (read-only operations only).
            </span>
          </div>
        )}

        {!hostAvailable ? (
          <div style={{ padding: '16px', textAlign: 'center', color: 'var(--text-secondary)', fontSize: '13px' }}>
            Launch VERGIL inside the Windows desktop host to run local diagnostics.
          </div>
        ) : (
          <div style={{ display: 'flex', flexDirection: 'column', gap: '8px' }}>
            {filteredCatalog.map((def) => {
              const checked = selectedIds.includes(def.checkId);
              const latest = latestByCheckId[def.checkId];
              const isCheckActive = progress?.isRunning && progress.activeCheckId === def.checkId;
              const effectiveStatus: DiagnosticCheckStatus = isCheckActive
                ? 'Running'
                : latest?.status ?? 'NotRun';

              return (
                <label
                  key={def.checkId}
                  style={{
                    display: 'flex',
                    alignItems: 'flex-start',
                    justifyContent: 'space-between',
                    gap: '12px',
                    padding: '10px 12px',
                    borderRadius: 'var(--radius-sm)',
                    backgroundColor: checked ? 'rgba(88, 166, 255, 0.08)' : 'var(--bg-canvas)',
                    border: `1px solid ${checked ? 'var(--accent-primary)' : 'var(--border-muted)'}`,
                    cursor: isRunning ? 'not-allowed' : 'pointer'
                  }}
                >
                  <div style={{ display: 'flex', alignItems: 'flex-start', gap: '10px', flex: 1 }}>
                    <input
                      type="checkbox"
                      checked={checked}
                      disabled={isRunning}
                      onChange={() => toggleCheck(def.checkId)}
                      style={{ marginTop: '3px' }}
                    />
                    <div style={{ flex: 1 }}>
                      <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
                        <span style={{ fontSize: '13px', fontWeight: 600, color: 'var(--text-primary)' }}>
                          {def.displayName}
                        </span>
                        <StatusBadge
                          label={def.speed === 'Comprehensive' ? 'Comprehensive' : 'Quick'}
                          tone={def.speed === 'Comprehensive' ? 'warning' : 'neutral'}
                        />
                        {def.requiresElevation && <StatusBadge label="Admin (UAC)" tone="accent" />}
                      </div>
                      <p style={{ margin: '3px 0 0', fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.45 }}>
                        {def.description}
                      </p>
                      {def.caveatNote && (
                        <p style={{ margin: '4px 0 0', fontSize: '11.5px', color: 'var(--text-muted)', lineHeight: 1.4 }}>
                          Note: {def.caveatNote}
                        </p>
                      )}
                    </div>
                  </div>

                  <div style={{ display: 'flex', flexDirection: 'column', alignItems: 'flex-end', gap: '4px', flexShrink: 0 }}>
                    <StatusBadge label={statusLabel(effectiveStatus)} tone={statusTone(effectiveStatus)} />
                    {latest && (
                      <span style={{ fontSize: '11px', color: 'var(--text-muted)' }}>
                        {formatDuration(latest.durationMs)}
                      </span>
                    )}
                  </div>
                </label>
              );
            })}
          </div>
        )}
      </section>

      {/* Persisted Recent Diagnostic Results Table */}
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
          <h3 className="vergil-panel-title">Recent diagnostic results</h3>
          <StatusBadge
            label={recentResults.length > 0 ? `${recentResults.length} recorded` : 'No results stored'}
            tone={recentResults.length > 0 ? 'accent' : 'neutral'}
          />
        </div>
        <table className="vergil-table">
          <thead>
            <tr>
              <th>Check Name</th>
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
                  No diagnostic checks have been executed yet. Select one or more checks above to run a read-only diagnostic.
                </td>
              </tr>
            ) : (
              recentResults.map((res, idx) => {
                const rowKey = `${res.runGroupId}-${res.checkId}-${res.completedAtUtc}-${idx}`;
                const expanded = expandedKey === rowKey;

                return (
                  <Fragment key={rowKey}>
                    <tr
                      onClick={() => setExpandedKey(expanded ? null : rowKey)}
                      style={{ cursor: 'pointer' }}
                    >
                      <td>
                        <div style={{ fontWeight: 500 }}>{res.displayName}</div>
                        <div style={{ fontSize: '11.5px', color: 'var(--text-muted)' }}>
                          {res.domain} {res.usedElevation ? '· Elevated' : '· Standard User'}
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
                            setExpandedKey(expanded ? null : rowKey);
                          }}
                        >
                          {expanded ? <ChevronDown size={13} /> : <ChevronRight size={13} />}
                          <span>{expanded ? 'Hide' : 'Inspect'}</span>
                        </button>
                      </td>
                    </tr>
                    {expanded && (
                      <tr key={`${rowKey}-detail`}>
                        <td colSpan={6} style={{ backgroundColor: 'var(--bg-canvas)', padding: '14px 16px' }}>
                          <div style={{ display: 'flex', flexDirection: 'column', gap: '12px' }}>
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
                                <strong>Started:</strong> {formatTimestamp(res.startedAtUtc)}
                              </span>
                              <span>
                                <strong>Exit Code:</strong>{' '}
                                <span className="vergil-mono">{res.exitCode ?? 'n/a'}</span>
                              </span>
                              <span>
                                <strong>Privilege:</strong> {res.usedElevation ? 'Elevated (Vergil.Elevated)' : 'Standard User'}
                              </span>
                            </div>

                            {res.findings.length > 0 && (
                              <div style={{ display: 'flex', flexDirection: 'column', gap: '8px' }}>
                                <div style={{ fontSize: '12px', fontWeight: 600, color: 'var(--text-primary)' }}>
                                  Findings ({res.findings.length})
                                </div>
                                {res.findings.map((f, fIdx) => (
                                  <div
                                    key={fIdx}
                                    style={{
                                      padding: '8px 10px',
                                      borderRadius: 'var(--radius-sm)',
                                      backgroundColor: 'var(--bg-surface)',
                                      border: '1px solid var(--border-muted)'
                                    }}
                                  >
                                    <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '8px' }}>
                                      <span style={{ fontSize: '12.5px', fontWeight: 600 }}>{f.title}</span>
                                      <StatusBadge label={f.severity} tone={findingSeverityTone(f.severity)} />
                                    </div>
                                    <div style={{ fontSize: '12px', color: 'var(--text-secondary)', marginTop: '3px', lineHeight: 1.45 }}>
                                      {f.detail}
                                    </div>
                                    {f.recommendation && (
                                      <div style={{ fontSize: '11.5px', color: 'var(--accent-primary)', marginTop: '4px' }}>
                                        Recommendation: {f.recommendation}
                                      </div>
                                    )}
                                  </div>
                                ))}
                              </div>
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
                                    maxHeight: '240px',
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
