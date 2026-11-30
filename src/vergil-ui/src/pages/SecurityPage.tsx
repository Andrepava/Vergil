import { Fragment, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  AlertTriangle,
  ChevronDown,
  ChevronRight,
  Download,
  Globe,
  Play,
  RefreshCw,
  Shield,
  ShieldCheck
} from 'lucide-react';
import type {
  DefenderProtectionState,
  DefenderStatus,
  SecurityAndUpdatesStateSnapshot,
  SecurityOperationStatus,
  WinGetAvailableUpdate
} from '../types/telemetry';
import { PageHeader } from '../components/PageHeader';
import { StatusBadge, type BadgeTone } from '../components/StatusBadge';
import {
  discoverWinGetUpdates,
  requestSecurityUpdatesState,
  startDefenderAction,
  startWinGetUpdates
} from '../services/hostBridge';

interface SecurityPageProps {
  defenderStatus: DefenderStatus | null;
  defenderLoading: boolean;
  hostAvailable: boolean;
  onRefreshDefender: () => void;
  onOperationCompleted?: () => void;
}

const MAX_WINGET_BATCH = 20;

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

function opStatusLabel(status: SecurityOperationStatus): string {
  switch (status) {
    case 'NotRun':
      return 'Not run';
    case 'Running':
      return 'Running';
    case 'Completed':
      return 'Completed';
    case 'PartiallyCompleted':
      return 'Partially completed';
    case 'RestartRequired':
      return 'Restart required';
    case 'Skipped':
      return 'Skipped';
    case 'Failed':
      return 'Failed';
    case 'Unavailable':
      return 'Unavailable';
    case 'Inconclusive':
      return 'Inconclusive';
  }
}

function opStatusTone(status: SecurityOperationStatus): BadgeTone {
  switch (status) {
    case 'Completed':
      return 'normal';
    case 'Running':
      return 'accent';
    case 'RestartRequired':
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

function formatDuration(ms: number): string {
  if (ms < 1000) return `${ms} ms`;
  const sec = ms / 1000;
  if (sec < 60) return `${sec.toFixed(1)} s`;
  const m = Math.floor(sec / 60);
  const rem = Math.round(sec % 60);
  return `${m}m ${rem}s`;
}

export function SecurityPage({
  defenderStatus,
  defenderLoading,
  hostAvailable,
  onRefreshDefender,
  onOperationCompleted
}: SecurityPageProps) {
  const [secState, setSecState] = useState<SecurityAndUpdatesStateSnapshot | null>(null);
  const [discovering, setDiscovering] = useState(false);
  const [busyAction, setBusyAction] = useState(false);
  const [banner, setBanner] = useState<{ text: string; tone: BadgeTone } | null>(null);

  // Explicit Defender review & confirmation state (no auto-execution)
  const [pendingDefenderAction, setPendingDefenderAction] = useState<
    'defender:updateSignatures' | 'defender:quickScan' | null
  >(null);
  const [defenderConfirmed, setDefenderConfirmed] = useState(false);

  // Explicit WinGet package selection & confirmation state (zero preselected!)
  const [selectedPkgIds, setSelectedPkgIds] = useState<string[]>([]);
  const [reviewingWinGet, setReviewingWinGet] = useState(false);
  const [winGetConfirmed, setWinGetConfirmed] = useState(false);

  const [expandedRowKey, setExpandedRowKey] = useState<string | null>(null);
  const wasRunningRef = useRef(false);

  const refreshSecState = useCallback(async () => {
    if (!hostAvailable) return;
    const snap = await requestSecurityUpdatesState();
    if (snap) {
      setSecState(snap);
      if (wasRunningRef.current && !snap.progress.isRunning) {
        onOperationCompleted?.();
      }
      wasRunningRef.current = snap.progress.isRunning;
    }
  }, [hostAvailable, onOperationCompleted]);

  useEffect(() => {
    void refreshSecState();
  }, [refreshSecState, defenderStatus]);

  const isRunning = secState?.progress.isRunning ?? false;

  useEffect(() => {
    if (!hostAvailable || !isRunning) return;
    const timer = window.setInterval(() => {
      void refreshSecState();
    }, 1000);
    return () => window.clearInterval(timer);
  }, [hostAvailable, isRunning, refreshSecState]);

  const effectiveDefender = defenderStatus ?? secState?.defenderStatus ?? null;
  const defenderAvail = secState?.defenderAvailability ?? {
    canUpdateSignatures: effectiveDefender?.protectionState === 'Active',
    canRunQuickScan: effectiveDefender?.protectionState === 'Active',
    disabledReason: effectiveDefender ? null : 'Refresh Microsoft Defender status first.'
  };

  const badge = effectiveDefender
    ? protectionBadge(effectiveDefender.protectionState)
    : { label: hostAvailable ? 'Checking...' : 'Host unavailable', tone: 'neutral' as BadgeTone };

  const winGetCap = secState?.winGetCapability;
  const discovery = secState?.latestWinGetDiscovery ?? null;
  const updates = discovery?.updates ?? [];
  const selectableUpdates = useMemo(() => updates.filter((u) => !u.isAmbiguous), [updates]);
  const recentResults = secState?.recentResults ?? [];
  const progress = secState?.progress;

  const selectedPackages: WinGetAvailableUpdate[] = useMemo(
    () => selectableUpdates.filter((u) => selectedPkgIds.includes(u.packageId)),
    [selectableUpdates, selectedPkgIds]
  );

  const handleDiscoverUpdates = async () => {
    if (!hostAvailable || isRunning || discovering) return;
    setDiscovering(true);
    setBanner(null);
    setSelectedPkgIds([]);
    setReviewingWinGet(false);
    setWinGetConfirmed(false);
    try {
      const res = await discoverWinGetUpdates();
      if (res) {
        setBanner({ text: res.summary, tone: res.succeeded ? 'accent' : 'warning' });
      }
      await refreshSecState();
    } finally {
      setDiscovering(false);
    }
  };

  const togglePackage = (packageId: string) => {
    if (isRunning) return;
    setWinGetConfirmed(false);
    setSelectedPkgIds((prev) => {
      if (prev.includes(packageId)) {
        return prev.filter((id) => id !== packageId);
      }
      if (prev.length >= MAX_WINGET_BATCH) {
        setBanner({
          text: `A maximum of ${MAX_WINGET_BATCH} packages can be updated in a single reviewed batch.`,
          tone: 'warning'
        });
        return prev;
      }
      return [...prev, packageId];
    });
  };

  const selectAllSelectable = () => {
    if (isRunning) return;
    setWinGetConfirmed(false);
    const capped = selectableUpdates.slice(0, MAX_WINGET_BATCH).map((u) => u.packageId);
    setSelectedPkgIds(capped);
    if (selectableUpdates.length > MAX_WINGET_BATCH) {
      setBanner({
        text: `Selected first ${MAX_WINGET_BATCH} selectable packages (batch safety limit).`,
        tone: 'accent'
      });
    }
  };

  const handleConfirmDefender = async () => {
    if (!pendingDefenderAction || !defenderConfirmed || isRunning || busyAction) return;
    setBusyAction(true);
    setBanner(null);
    try {
      const resp = await startDefenderAction(pendingDefenderAction, true);
      if (resp.started) {
        wasRunningRef.current = true;
        setPendingDefenderAction(null);
        setDefenderConfirmed(false);
        setBanner({ text: resp.message, tone: 'accent' });
        await refreshSecState();
      } else {
        setBanner({ text: resp.message, tone: 'warning' });
      }
    } finally {
      setBusyAction(false);
    }
  };

  const handleConfirmWinGet = async () => {
    if (selectedPackages.length === 0 || !winGetConfirmed || isRunning || busyAction) return;
    setBusyAction(true);
    setBanner(null);
    try {
      const payload = selectedPackages.map((p) => ({
        packageId: p.packageId,
        source: p.source,
        targetVersion: p.availableVersion
      }));
      const resp = await startWinGetUpdates(payload, true);
      if (resp.started) {
        wasRunningRef.current = true;
        setReviewingWinGet(false);
        setWinGetConfirmed(false);
        setSelectedPkgIds([]);
        setBanner({ text: resp.message, tone: 'accent' });
        await refreshSecState();
      } else {
        setBanner({ text: resp.message, tone: 'warning' });
      }
    } finally {
      setBusyAction(false);
    }
  };

  return (
    <>
      <PageHeader
        title="Security & Updates"
        subtitle="Controlled Microsoft Defender operations and standard-user WinGet software updates with explicit manual confirmation"
        rightSlot={
          <StatusBadge
            label={isRunning ? 'Operation in progress' : 'Manual actions only'}
            tone={isRunning ? 'accent' : 'normal'}
          />
        }
      />

      {/* Active Progress / Status Banner */}
      {(isRunning || banner) && (
        <section className="vergil-panel" style={{ display: 'flex', flexDirection: 'column', gap: '10px' }}>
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
                  <span>{progress.activeLabel ?? 'Running operation...'}</span>
                </div>
                <span className="vergil-mono" style={{ fontSize: '12px', color: 'var(--accent-primary)' }}>
                  {progress.progressPercent !== null && progress.progressPercent !== undefined
                    ? `${progress.progressPercent}% (${progress.completedCount}/${progress.totalCount})`
                    : 'In progress...'}
                </span>
              </div>
              <div style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>{progress.statusMessage}</div>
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
                <div
                  style={{
                    width:
                      progress.progressPercent !== null && progress.progressPercent !== undefined
                        ? `${Math.max(4, Math.min(100, progress.progressPercent))}%`
                        : '35%',
                    height: '100%',
                    backgroundColor: 'var(--accent-primary)',
                    opacity: progress.progressPercent !== null && progress.progressPercent !== undefined ? 1 : 0.75,
                    transition: 'width 0.3s ease'
                  }}
                />
              </div>
              <div style={{ fontSize: '11.5px', color: 'var(--text-muted)' }}>
                Active installers and security scans are never forcibly terminated; respond to any trusted Windows installer or UAC prompts as needed.
              </div>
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
      )}

      {/* 1. Microsoft Defender Status & Controlled Actions */}
      <section className="vergil-panel">
        <div className="vergil-panel-header" style={{ flexWrap: 'wrap', gap: '10px' }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <Shield size={16} color="#58A6FF" />
            <h2 className="vergil-panel-title">Microsoft Defender</h2>
            <StatusBadge label={badge.label} tone={badge.tone} />
          </div>

          <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              disabled={!hostAvailable || defenderLoading || isRunning}
              onClick={onRefreshDefender}
            >
              <RefreshCw size={13} />
              <span>{defenderLoading ? 'Refreshing...' : 'Refresh status'}</span>
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              disabled={!hostAvailable || isRunning || !defenderAvail.canUpdateSignatures}
              title={defenderAvail.disabledReason ?? 'Review and update Microsoft Defender security intelligence signatures'}
              onClick={() => {
                setPendingDefenderAction('defender:updateSignatures');
                setDefenderConfirmed(false);
              }}
            >
              Update signatures
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-primary"
              disabled={!hostAvailable || isRunning || !defenderAvail.canRunQuickScan}
              title={defenderAvail.disabledReason ?? 'Review and start a Microsoft Defender Quick Scan'}
              onClick={() => {
                setPendingDefenderAction('defender:quickScan');
                setDefenderConfirmed(false);
              }}
            >
              Quick scan
            </button>
          </div>
        </div>

        {effectiveDefender && (
          <p style={{ margin: '0 0 12px', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
            {effectiveDefender.summary}
          </p>
        )}

        {defenderAvail.disabledReason && (
          <div
            style={{
              marginBottom: '12px',
              padding: '9px 12px',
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
            <AlertTriangle size={14} color="#D29922" />
            <span>{defenderAvail.disabledReason}</span>
          </div>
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
              {effectiveDefender?.runningMode ?? 'Unavailable'}
            </div>
          </div>
          <div>
            <div className="vergil-metric-label">Signature Version</div>
            <div className="vergil-mono" style={{ marginTop: '6px', fontSize: '12.5px', color: 'var(--text-primary)' }}>
              {effectiveDefender?.signatureVersion ?? 'Unavailable'}
            </div>
          </div>
          <div>
            <div className="vergil-metric-label">Last Signature Update</div>
            <div style={{ marginTop: '6px', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
              {formatDateTime(effectiveDefender?.signatureLastUpdatedUtc)}
            </div>
          </div>
          <div>
            <div className="vergil-metric-label">Last Quick Scan</div>
            <div style={{ marginTop: '6px', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
              {formatDateTime(effectiveDefender?.lastQuickScanUtc)}
            </div>
          </div>
        </div>

        {/* Explicit Review & Confirmation Drawer for Defender Actions */}
        {pendingDefenderAction && !isRunning && (
          <div
            style={{
              marginTop: '12px',
              padding: '12px 14px',
              borderRadius: 'var(--radius-sm)',
              backgroundColor: 'var(--bg-canvas)',
              border: '1px solid var(--accent-primary)',
              display: 'flex',
              flexDirection: 'column',
              gap: '10px'
            }}
          >
            <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '10px' }}>
              <div style={{ display: 'flex', alignItems: 'center', gap: '8px', fontWeight: 600, fontSize: '13px' }}>
                <ShieldCheck size={15} color="#58A6FF" />
                <span>
                  Confirm:{' '}
                  {pendingDefenderAction === 'defender:updateSignatures'
                    ? 'Microsoft Defender Security Intelligence Update (Update-MpSignature)'
                    : 'Microsoft Defender Quick Scan (Start-MpScan -ScanType QuickScan)'}
                </span>
              </div>
              <button
                type="button"
                className="vergil-btn vergil-btn-secondary"
                style={{ height: '26px', fontSize: '12px' }}
                onClick={() => {
                  setPendingDefenderAction(null);
                  setDefenderConfirmed(false);
                }}
              >
                Cancel
              </button>
            </div>

            <div style={{ fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.5 }}>
              {pendingDefenderAction === 'defender:updateSignatures' ? (
                <>
                  <div>
                    <strong>Network disclosure:</strong> Contacts Microsoft security intelligence distribution servers to fetch the latest definitions. VERGIL never transmits telemetry or activity logs externally.
                  </div>
                  <div>
                    <strong>Privilege:</strong> Runs fixed <code className="vergil-mono">Update-MpSignature</code>; reuses Vergil.Elevated only if standard-user access is denied. Never modifies Defender configuration or exclusions.
                  </div>
                </>
              ) : (
                <>
                  <div>
                    <strong>Remediation disclosure:</strong> Microsoft Defender Quick Scan inspects common system locations and <strong>may quarantine or remediate detected threats automatically according to your existing Windows antivirus policies</strong>.
                  </div>
                  <div>
                    <strong>Privilege:</strong> Runs fixed <code className="vergil-mono">Start-MpScan -ScanType QuickScan</code>; reuses Vergil.Elevated only if required. Never alters Defender settings or third-party antivirus configuration.
                  </div>
                </>
              )}
            </div>

            <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
              <label style={{ display: 'flex', alignItems: 'center', gap: '8px', fontSize: '12.5px', cursor: 'pointer' }}>
                <input
                  type="checkbox"
                  checked={defenderConfirmed}
                  onChange={(e) => setDefenderConfirmed(e.target.checked)}
                />
                <span>I have reviewed the disclosures and confirm starting this Microsoft Defender action.</span>
              </label>
              <button
                type="button"
                className="vergil-btn vergil-btn-primary"
                disabled={!defenderConfirmed || busyAction}
                onClick={() => void handleConfirmDefender()}
              >
                <Play size={13} />
                <span>Confirm & Start</span>
              </button>
            </div>
          </div>
        )}

        {effectiveDefender && effectiveDefender.registeredProducts.length > 0 && (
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
                  {effectiveDefender.registeredProducts.map((prod, idx) => (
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

        {effectiveDefender && (
          <div style={{ marginTop: '10px', fontSize: '11.5px', color: 'var(--text-secondary)' }}>
            Source: {effectiveDefender.dataSource}
            {effectiveDefender.unavailableReason ? ` · Note: ${effectiveDefender.unavailableReason}` : ''}
          </div>
        )}
      </section>

      {/* 2. Software Updates (WinGet — Standard User Only) */}
      <section className="vergil-panel" style={{ display: 'flex', flexDirection: 'column', gap: '12px' }}>
        <div className="vergil-panel-header" style={{ marginBottom: 0, flexWrap: 'wrap', gap: '10px' }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: '10px', flexWrap: 'wrap' }}>
            <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
              <Download size={16} color="#58A6FF" />
              <h2 className="vergil-panel-title">Software Updates (WinGet)</h2>
            </div>
            <StatusBadge
              label={
                winGetCap?.isAvailable
                  ? winGetCap.version
                    ? `WinGet ${winGetCap.version}`
                    : 'WinGet detected'
                  : 'WinGet unavailable'
              }
              tone={winGetCap?.isAvailable ? 'normal' : 'warning'}
            />
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ height: '28px', fontSize: '12px' }}
              disabled={!hostAvailable || isRunning || discovering || !winGetCap?.isAvailable}
              onClick={() => void handleDiscoverUpdates()}
            >
              <RefreshCw size={12} />
              <span>{discovering ? 'Checking...' : 'Check for updates'}</span>
            </button>
          </div>

          <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ height: '28px', fontSize: '12px' }}
              disabled={isRunning || selectableUpdates.length === 0}
              onClick={selectAllSelectable}
            >
              Select all ({Math.min(selectableUpdates.length, MAX_WINGET_BATCH)})
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ height: '28px', fontSize: '12px' }}
              disabled={selectedPkgIds.length === 0 || isRunning}
              onClick={() => {
                setSelectedPkgIds([]);
                setReviewingWinGet(false);
                setWinGetConfirmed(false);
              }}
            >
              Clear ({selectedPkgIds.length})
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-primary"
              style={{ height: '28px', fontSize: '12px' }}
              disabled={selectedPackages.length === 0 || isRunning}
              onClick={() => {
                setReviewingWinGet(true);
                setWinGetConfirmed(false);
              }}
            >
              Review selected ({selectedPackages.length})
            </button>
          </div>
        </div>

        <div style={{ display: 'flex', alignItems: 'center', gap: '8px', fontSize: '12px', color: 'var(--text-secondary)' }}>
          <Globe size={13} color="#58A6FF" />
          <span>
            Runs strictly under your standard user account (never through Vergil.Elevated). Trusted installers request UAC themselves when needed. No silent, force, hash-bypass, or automatic restart flags are used; package pins are respected.
          </span>
        </div>

        {discovery && (
          <div style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
            Last checked: {formatDateTime(discovery.discoveredAtUtc)} — {discovery.summary}
            {winGetCap?.configuredSources && winGetCap.configuredSources.length > 0
              ? ` · Sources: ${winGetCap.configuredSources.join(', ')}`
              : ''}
          </div>
        )}

        {/* Explicit Review & Confirmation Drawer for Selected WinGet Updates */}
        {reviewingWinGet && selectedPackages.length > 0 && !isRunning && (
          <div
            style={{
              padding: '12px 14px',
              borderRadius: 'var(--radius-sm)',
              backgroundColor: 'var(--bg-canvas)',
              border: '1px solid var(--accent-primary)',
              display: 'flex',
              flexDirection: 'column',
              gap: '10px'
            }}
          >
            <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '10px' }}>
              <strong style={{ fontSize: '13px' }}>
                Review & confirm {selectedPackages.length} selected software update(s)
              </strong>
              <button
                type="button"
                className="vergil-btn vergil-btn-secondary"
                style={{ height: '26px', fontSize: '12px' }}
                onClick={() => {
                  setReviewingWinGet(false);
                  setWinGetConfirmed(false);
                }}
              >
                Close review
              </button>
            </div>

            <div style={{ fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.5 }}>
              <strong>Network & installer disclosure:</strong> WinGet will contact Microsoft / upstream software distribution servers to download each exact package ID and version below sequentially. VERGIL never transmits VERGIL telemetry or activity logs externally. Installers may display standard interactive or UAC prompts and may require a manual restart afterward.
            </div>

            <div style={{ maxHeight: '160px', overflow: 'auto', border: '1px solid var(--border-muted)', borderRadius: 'var(--radius-sm)' }}>
              <table className="vergil-table">
                <thead>
                  <tr>
                    <th>Application</th>
                    <th>Exact Package ID</th>
                    <th>Version Change</th>
                    <th>Source</th>
                  </tr>
                </thead>
                <tbody>
                  {selectedPackages.map((p) => (
                    <tr key={p.packageId}>
                      <td style={{ fontWeight: 500 }}>{p.name}</td>
                      <td className="vergil-mono" style={{ fontSize: '11.5px' }}>{p.packageId}</td>
                      <td className="vergil-mono" style={{ fontSize: '11.5px' }}>
                        {p.installedVersion} → {p.availableVersion}
                      </td>
                      <td style={{ fontSize: '12px' }}>{p.source}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>

            <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
              <label style={{ display: 'flex', alignItems: 'center', gap: '8px', fontSize: '12.5px', cursor: 'pointer' }}>
                <input
                  type="checkbox"
                  checked={winGetConfirmed}
                  onChange={(e) => setWinGetConfirmed(e.target.checked)}
                />
                <span>I have reviewed these exact package IDs and target versions and confirm installing them sequentially.</span>
              </label>
              <button
                type="button"
                className="vergil-btn vergil-btn-primary"
                disabled={!winGetConfirmed || busyAction}
                onClick={() => void handleConfirmWinGet()}
              >
                <Download size={13} />
                <span>Confirm & Install ({selectedPackages.length})</span>
              </button>
            </div>
          </div>
        )}

        <div className="vergil-table-wrap">
          <table className="vergil-table">
            <thead>
              <tr>
                <th style={{ width: '36px' }}>Sel</th>
                <th>Application</th>
                <th>Package ID</th>
                <th>Installed</th>
                <th>Available</th>
                <th>Source</th>
              </tr>
            </thead>
            <tbody>
              {!discovery ? (
                <tr>
                  <td colSpan={6} style={{ textAlign: 'center', color: 'var(--text-secondary)', padding: '22px 14px' }}>
                    {winGetCap?.isAvailable
                      ? 'Click "Check for updates" to inspect available WinGet software updates manually. Nothing is checked or selected automatically.'
                      : winGetCap?.unavailableReason ?? 'Windows Package Manager (winget.exe) was not detected on this system.'}
                  </td>
                </tr>
              ) : updates.length === 0 ? (
                <tr>
                  <td colSpan={6} style={{ textAlign: 'center', color: 'var(--text-secondary)', padding: '22px 14px' }}>
                    {discovery.succeeded
                      ? 'All discovered WinGet packages are up to date (or pinned/unknown versions were safely excluded).'
                      : discovery.summary}
                  </td>
                </tr>
              ) : (
                updates.map((u) => {
                  const checked = selectedPkgIds.includes(u.packageId);
                  return (
                    <tr
                      key={`${u.packageId}-${u.source}`}
                      style={{ opacity: u.isAmbiguous ? 0.65 : 1 }}
                    >
                      <td>
                        <input
                          type="checkbox"
                          checked={checked}
                          disabled={isRunning || u.isAmbiguous}
                          title={u.ambiguityReason ?? `Select ${u.packageId}`}
                          onChange={() => togglePackage(u.packageId)}
                        />
                      </td>
                      <td>
                        <div style={{ fontWeight: 500 }}>{u.name}</div>
                        {u.isAmbiguous && u.ambiguityReason && (
                          <div style={{ fontSize: '11px', color: '#D29922' }}>{u.ambiguityReason}</div>
                        )}
                      </td>
                      <td className="vergil-mono" style={{ fontSize: '11.5px' }}>{u.packageId}</td>
                      <td className="vergil-mono" style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
                        {u.installedVersion}
                      </td>
                      <td className="vergil-mono" style={{ fontSize: '11.5px', color: 'var(--accent-primary)' }}>
                        {u.availableVersion}
                      </td>
                      <td>
                        <StatusBadge
                          label={u.source || 'Unknown'}
                          tone={u.isAmbiguous ? 'warning' : 'neutral'}
                        />
                      </td>
                    </tr>
                  );
                })
              )}
            </tbody>
          </table>
        </div>
      </section>

      {/* 3. Persisted Security & Update Operation Results (Clearly Separated) */}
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
          <h3 className="vergil-panel-title">Recent security & update operation results</h3>
          <StatusBadge
            label={recentResults.length > 0 ? `${recentResults.length} recorded` : 'No operations recorded'}
            tone={recentResults.length > 0 ? 'accent' : 'neutral'}
          />
        </div>
        <table className="vergil-table">
          <thead>
            <tr>
              <th>Operation / Package</th>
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
                <td colSpan={6} style={{ textAlign: 'center', color: 'var(--text-secondary)', padding: '22px 14px' }}>
                  No Microsoft Defender actions or WinGet software updates have been executed yet.
                </td>
              </tr>
            ) : (
              recentResults.map((res, idx) => {
                const rowKey = `${res.targetId}-${res.completedAtUtc}-${idx}`;
                const expanded = expandedRowKey === rowKey;
                return (
                  <Fragment key={rowKey}>
                    <tr onClick={() => setExpandedRowKey(expanded ? null : rowKey)} style={{ cursor: 'pointer' }}>
                      <td>
                        <div style={{ fontWeight: 500 }}>{res.displayName}</div>
                        <div style={{ fontSize: '11.5px', color: 'var(--text-muted)' }}>
                          {res.usedElevation ? 'Elevated' : 'Standard User'}
                          {res.installedVersionBefore && res.targetVersion
                            ? ` · ${res.installedVersionBefore} → ${res.targetVersion}`
                            : ''}
                        </div>
                      </td>
                      <td>
                        <StatusBadge label={opStatusLabel(res.status)} tone={opStatusTone(res.status)} />
                      </td>
                      <td style={{ maxWidth: '380px', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
                        {res.summary}
                      </td>
                      <td style={{ fontSize: '12px', whiteSpace: 'nowrap', color: 'var(--text-secondary)' }}>
                        {formatDateTime(res.completedAtUtc)}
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
                              {res.installedVersionAfter && (
                                <span>
                                  <strong>Version After:</strong> <span className="vergil-mono">{res.installedVersionAfter}</span>
                                </span>
                              )}
                              {res.restartRequired && (
                                <span style={{ color: '#D29922' }}>
                                  Manual Windows restart required (never automatic)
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
                                  Bounded Command Output Excerpt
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
