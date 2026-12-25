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
  DurableSoftwareUpdateOperationRecord,
  SecurityAndUpdatesStateSnapshot,
  SecurityOperationResult,
  SecurityOperationStatus,
  WinGetAvailableUpdate
} from '../types/telemetry';
import { actionable, candidateKey, selectedUpdates, selectionCounts } from '../utils/winGetSelection';
import { PageHeader } from '../components/PageHeader';
import { StatusBadge, type BadgeTone } from '../components/StatusBadge';
import { useI18n } from '../i18n/I18nContext';
import { localizeRuntimeText } from '../i18n/domainLocalizer';
import { formatNumberLocale, formatTimestampDateTime } from '../utils/formatters';
import {
  discoverWinGetUpdates,
  openNativeWindowsTool,
  reconcileSoftwareUpdates,
  recoverInterruptedSoftwareUpdate,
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
    case 'UnknownOrContradictory':
      return { label: state === 'Disabled' ? 'Disabled' : 'Uncertain / Contradictory', tone: 'warning' };
    case 'Unavailable':
    default:
      return { label: 'Unavailable', tone: 'neutral' };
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
    case 'PendingReconciliation':
      return 'warning';
    case 'NotRun':
    case 'Skipped':
    case 'Unavailable':
    default:
      return 'neutral';
  }
}

function formatDateTime(iso: string | null | undefined): string {
  if (!iso) return '--';
  return formatTimestampDateTime(iso);
}

function formatDuration(ms: number, locale: string): string {
  if (ms < 1000) return `${formatNumberLocale(ms, 0, locale)} ms`;
  const sec = ms / 1000;
  if (sec < 60) return `${formatNumberLocale(sec, 1, locale)} s`;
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
  const { t, language, locale } = useI18n();
  const [secState, setSecState] = useState<SecurityAndUpdatesStateSnapshot | null>(null);
  const [discovering, setDiscovering] = useState(false);
  const [busyAction, setBusyAction] = useState(false);
  const [banner, setBanner] = useState<{ text: string; tone: BadgeTone } | null>(null);
  const [winGetInlineFeedback, setWinGetInlineFeedback] = useState<{ text: string; tone: BadgeTone } | null>(null);

  // Explicit Defender review & confirmation state (no auto-execution)
  const [pendingDefenderAction, setPendingDefenderAction] = useState<
    'defender:updateSignatures' | 'defender:quickScan' | null
  >(null);
  const [defenderConfirmed, setDefenderConfirmed] = useState(false);

  // Explicit WinGet package selection & confirmation state (zero preselected!)
  const [selectedKeys, setSelectedKeys] = useState<string[]>([]);
  const [retryKey, setRetryKey] = useState<string | null>(null);
  const [postponed, setPostponed] = useState('');
  const [versionChecks, setVersionChecks] = useState<Record<string, boolean>>({});
  const [dismissed, setDismissed] = useState<string[]>(() => {
    try { return (localStorage.getItem('vergil.rebootNotices') ?? '').split(','); }
    catch { return []; }
  });
  const [reviewingWinGet, setReviewingWinGet] = useState(false);
  const [winGetConfirmed, setWinGetConfirmed] = useState(false);
  const [recoveringOpId, setRecoveringOpId] = useState<string | null>(null);
  const [recoveryInFlight, setRecoveryInFlight] = useState(false);

  const [expandedRowKey, setExpandedRowKey] = useState<string | null>(null);
  const wasRunningRef = useRef(false);
  const stateRequest = useRef(0);
  const appliedRequest = useRef(0);
  const [snapshotAvailable, setSnapshotAvailable] = useState(false);
  const progressBannerRef = useRef<HTMLElement | null>(null);
  const reviewHeading = useRef<HTMLElement | null>(null);
  useEffect(() => {
    if (reviewingWinGet) reviewHeading.current?.focus();
  }, [reviewingWinGet, retryKey]);

  const scrollToProgress = useCallback(() => {
    window.setTimeout(() => {
      progressBannerRef.current?.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }, 60);
  }, []);

  const refreshSecState = useCallback(async () => {
    const request = ++stateRequest.current;
    if (!hostAvailable) {
      appliedRequest.current = request;
      setSnapshotAvailable(false);
      return;
    }
    const snap = await requestSecurityUpdatesState().catch(() => null);
    if (request < appliedRequest.current) return;
    appliedRequest.current = request;
    setSnapshotAvailable(!!snap);
    if (snap) {
      setSecState(snap);
      if (wasRunningRef.current && !snap.progress.isRunning) {
        const latest = snap.recentResults[0];
        const batch = snap.progress.batchSummary;
        // The outstanding restart panel below survives navigation and includes earlier batches.
        const pending = snap.winGetRestartNotices?.some(n => !n.rebootVerified);
        const completionMsg = batch ? t('notif.winget.summary', pending ? {
          ...batch, deferred: '', prerequisite: '', initiated: ''
        } : batch) : snap.progress.statusMessage
          ? localizeRuntimeText(language, snap.progress.statusMessage)
          : latest
            ? localizeRuntimeText(language, latest.summary)
            : null;
        if (completionMsg) {
          if (batch) setWinGetInlineFeedback(null);
          const isFailureOrWarn = batch
            ? batch.halted === '1' || !!batch.deferred || Number(batch.verified) !== snap.progress.totalCount
            : latest?.status === 'Failed' ||
              latest?.status === 'PartiallyCompleted' ||
              latest?.status === 'RestartRequired' ||
              latest?.status === 'Inconclusive' ||
              latest?.status === 'PendingReconciliation';
          setBanner({ text: completionMsg, tone: isFailureOrWarn ? 'warning' : 'normal' });
        }
        onOperationCompleted?.();
      }
      wasRunningRef.current = snap.progress.isRunning;
    }
  }, [hostAvailable, language, onOperationCompleted, t]);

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
    ? {
        label: t(`security.prot.${effectiveDefender.protectionState}` as Parameters<typeof t>[0]),
        tone: protectionBadge(effectiveDefender.protectionState).tone
      }
    : {
        label: hostAvailable ? t('common.loading') : t('shell.status.previewMode'),
        tone: 'neutral' as BadgeTone
      };

  const localizeOpStatus = (status: SecurityOperationStatus): string =>
    t(`security.op.${status}` as Parameters<typeof t>[0]);

  const historySummary = (res: SecurityOperationResult) => {
    if (res.reconciliationState === 'UserAcknowledgedLockCleared') return t('security.winget.recoverStateLabel');
    if (res.status === 'PendingReconciliation') return t('security.winget.historicalPending');
    if (res.operationKind !== 'WinGetPackageUpdate') return localizeRuntimeText(language, res.summary);
    if (res.restartDisposition === 'Initiated') return t('security.winget.wasInitiated');
    if (res.restartDisposition === 'Prerequisite') return t('security.winget.wasPrerequisite');
    if (res.restartDisposition === 'Deferred') {
      return t('security.winget.wasDeferred') + ' ' + t(res.status === 'RestartRequired'
        ? 'security.winget.verified' : 'security.winget.uncheckedAfter');
    }
    if (res.winGetReason) return t(`security.winget.${res.winGetReason}`);
    if (res.status === 'Completed') return t('security.winget.verified');
    if (res.status === 'Failed') return t('security.winget.failure');
    if (res.status === 'Skipped') return t('security.winget.skipped');
    return t('security.winget.uncertain');
  };

  const historyStatus = (res: SecurityOperationResult) => {
    if (res.winGetReason === 'NotApplicable') return t('security.winget.manual');
    if (res.winGetReason === 'Integrity') return t('security.winget.blocked');
    if (res.winGetReason === 'InUse') return t('security.winget.retryable');
    if (res.status === 'RestartRequired' && res.operationKind === 'WinGetPackageUpdate')
      return t('security.winget.recordedRestart');
    return localizeOpStatus(res.status);
  };

  const winGetCap = secState?.winGetCapability;
  const winGetDirectWithheld = winGetCap?.directExecutionWithheld === true;
  const discovery = secState?.latestWinGetDiscovery ?? null;
  const updates = discovery?.updates ?? [];
  const selectableUpdates = useMemo(() => updates.filter(actionable), [updates]);
  const recentResults = secState?.recentResults ?? [];
  const unresolvedWinGetOps = secState?.unresolvedWinGetOperations ?? [];
  const progress = secState?.progress;
  const locked = !snapshotAvailable || isRunning || busyAction || discovering || !!secState?.winGetBacklogReadError ||
    unresolvedWinGetOps.length > 0;
  const notices = secState?.winGetRestartNotices ?? [];
  const pending = notices.filter(n => !n.rebootVerified);
  const rebooted = notices.filter(n => n.rebootVerified && !dismissed.includes(n.operationInstanceId));
  const pendingKey = pending.map(n => n.operationInstanceId).join(',');
  const restartIds = (kind: typeof pending[number]['disposition']) =>
    [...new Set(pending.filter(n => n.disposition === kind).map(n => n.packageId))].join(', ');
  const initiated = restartIds('Initiated');
  const installerActive = unresolvedWinGetOps.some(op => op.recoveryReason === 'InstallerActive');
  const manualRestart = !initiated && !installerActive;
  const deferred = restartIds('Deferred');
  const prerequisite = restartIds('Prerequisite');
  const recoveryEligible = (op: DurableSoftwareUpdateOperationRecord) =>
    snapshotAvailable && !secState?.winGetBacklogReadError && op.recoveryEligible === true &&
    !op.recoveryReason && !op.recoveryBlockedReason &&
    (!op.rebootEvidenceRequired || op.rebootEvidenceEstablished === true);

  const handleOpenWindowsSecurity = async () => {
    if (!hostAvailable || busyAction) return;
    setBusyAction(true);
    try {
      const resp = await openNativeWindowsTool('windowsSecurity');
      setBanner({
        text: localizeRuntimeText(language, resp.message),
        tone: resp.opened ? 'accent' : 'warning'
      });
    } finally {
      setBusyAction(false);
    }
  };

  const handleOpenMicrosoftStoreUpdates = async () => {
    if (!hostAvailable || busyAction) return;
    setBusyAction(true);
    try {
      const resp = await openNativeWindowsTool('microsoftStoreUpdates');
      setBanner({
        text: localizeRuntimeText(language, resp.message),
        tone: resp.opened ? 'accent' : 'warning'
      });
    } finally {
      setBusyAction(false);
    }
  };

  const handleReconcileWinGet = async () => {
    if (!hostAvailable || busyAction || isRunning || recoveryInFlight) return;
    setBusyAction(true);
    setBanner(null);
    try {
      const resp = await reconcileSoftwareUpdates();
      const msg = !resp.attempted || resp.remainingUnresolvedCount == null
        ? t('security.winget.BacklogUnavailable')
        : resp.remainingUnresolvedCount === 0 ? t('security.winget.reconcileClear')
        : t('security.winget.reconcilePending', { count: resp.remainingUnresolvedCount });
      setBanner({ text: msg, tone: resp.remainingUnresolvedCount === 0 ? 'normal' : 'warning' });
      setWinGetInlineFeedback({ text: msg, tone: resp.remainingUnresolvedCount === 0 ? 'normal' : 'warning' });
      await refreshSecState();
    } finally {
      setBusyAction(false);
    }
  };

  const handleRecoverInterruptedUpdate = async (operationInstanceId: string) => {
    if (!hostAvailable || busyAction || isRunning || recoveryInFlight) return;
    const op = unresolvedWinGetOps.find(item => item.operationInstanceId === operationInstanceId);
    if (!op || !recoveryEligible(op)) return;
    setRecoveryInFlight(true);
    setBusyAction(true);
    setBanner(null);
    try {
      const resp = await recoverInterruptedSoftwareUpdate(operationInstanceId, true);
      const msg = resp.cleared
        ? t(resp.auditWriteFailed ? 'security.winget.recoverAudit' : 'security.winget.recoverStateLabel')
        : resp.cancelledByUser ? t('security.winget.recoverCancelled')
        : resp.recoveryReason ? t(`security.winget.${resp.recoveryReason}`)
        : resp.rebootEvidenceRequired && !resp.rebootEvidenceEstablished ? t('security.winget.RebootRequired')
        : t('security.winget.recoverUnavailable');
      const tone: BadgeTone = resp.cleared && !resp.auditWriteFailed ? 'normal' : 'warning';
      setBanner({ text: msg, tone });
      setWinGetInlineFeedback({ text: msg, tone });
      if (resp.cleared) {
        setRecoveringOpId(null);
        onOperationCompleted?.();
      }
      await refreshSecState();
    } finally {
      setRecoveryInFlight(false);
      setBusyAction(false);
    }
  };

  const selectedPackages: WinGetAvailableUpdate[] = retryKey
    ? updates.filter(u => !u.isAmbiguous && u.retryOperationId && candidateKey(u) === retryKey)
    : selectedUpdates(selectableUpdates, selectedKeys);

  const verifyAfterRestart = async (id: string) => {
    if (locked) return;
    setBusyAction(true);
    try {
      const response = await reconcileSoftwareUpdates(id);
      setVersionChecks(prev => ({ ...prev, [id]: response.attempted && response.targetVersionVerified === true }));
      await refreshSecState();
    } finally { setBusyAction(false); }
  };

  const handleDiscoverUpdates = async () => {
    if (!hostAvailable || isRunning || discovering) return;
    setDiscovering(true);
    setRetryKey(null);
    setBanner(null);
    setWinGetInlineFeedback(null);
    setSelectedKeys([]);
    setReviewingWinGet(false);
    setWinGetConfirmed(false);
    try {
      const res = await discoverWinGetUpdates();
      if (res) {
        const msg = localizeRuntimeText(language, res.summary);
        setBanner({ text: msg, tone: res.succeeded ? 'accent' : 'warning' });
        setWinGetInlineFeedback({ text: msg, tone: res.succeeded ? 'accent' : 'warning' });
      }
      await refreshSecState();
    } catch {
      const fallbackErr = localizeRuntimeText(language, 'Unable to start WinGet package updates.');
      setBanner({ text: fallbackErr, tone: 'warning' });
      setWinGetInlineFeedback({ text: fallbackErr, tone: 'warning' });
    } finally {
      setDiscovering(false);
    }
  };

  const togglePackage = (key: string) => {
    if (isRunning) return;
    setRetryKey(null);
    setWinGetConfirmed(false);
    setWinGetInlineFeedback(null);
    setSelectedKeys((prev) => {
      if (prev.includes(key)) {
        return prev.filter((id) => id !== key);
      }
      if (prev.length >= MAX_WINGET_BATCH) {
        const msg = t('security.winget.batchLimit', { max: MAX_WINGET_BATCH });
        setBanner({ text: msg, tone: 'warning' });
        setWinGetInlineFeedback({ text: msg, tone: 'warning' });
        return prev;
      }
      return [...prev, key];
    });
  };

  const selectAllSelectable = () => {
    if (isRunning) return;
    setRetryKey(null);
    setWinGetConfirmed(false);
    setWinGetInlineFeedback(null);
    const capped = selectableUpdates.slice(0, MAX_WINGET_BATCH).map(candidateKey);
    setSelectedKeys(capped);
    if (selectableUpdates.length > MAX_WINGET_BATCH) {
      const msg = t('security.winget.batchCapped', { max: MAX_WINGET_BATCH });
      setBanner({ text: msg, tone: 'accent' });
      setWinGetInlineFeedback({ text: msg, tone: 'accent' });
    }
  };

  const handleConfirmDefender = async () => {
    if (!pendingDefenderAction || !defenderConfirmed || isRunning || busyAction) return;
    setBusyAction(true);
    setBanner(null);
    try {
      const resp = await startDefenderAction(pendingDefenderAction, true);
      const localizedMsg = localizeRuntimeText(language, resp.message);
      if (resp.started) {
        wasRunningRef.current = true;
        setPendingDefenderAction(null);
        setDefenderConfirmed(false);
        setBanner({ text: localizedMsg, tone: 'accent' });
        await refreshSecState();
        scrollToProgress();
      } else {
        setBanner({ text: localizedMsg, tone: 'warning' });
      }
    } catch {
      setBanner({ text: localizeRuntimeText(language, 'Unable to start Microsoft Defender action.'), tone: 'warning' });
    } finally {
      setBusyAction(false);
    }
  };

  const handleConfirmWinGet = async () => {
    if (selectedPackages.length === 0 || !winGetConfirmed || locked || winGetDirectWithheld) return;
    setBusyAction(true);
    setBanner(null);
    setWinGetInlineFeedback({ text: t('security.winget.startingUpdates'), tone: 'accent' });
    try {
      const payload = selectedPackages.map((p) => ({
        packageId: p.packageId,
        source: p.source,
        targetVersion: p.availableVersion,
        retryOperationId: p.retryOperationId ?? undefined
      }));
      const resp = await startWinGetUpdates(payload, true);
      const localizedMsg = localizeRuntimeText(language, resp.message);
      if (resp.started) {
        wasRunningRef.current = true;
        setRetryKey(null);
        setReviewingWinGet(false);
        setWinGetConfirmed(false);
        setSelectedKeys([]);
        setBanner({ text: localizedMsg, tone: 'accent' });
        setWinGetInlineFeedback({ text: localizedMsg, tone: 'accent' });
        await refreshSecState();
        scrollToProgress();
      } else {
        setBanner({ text: localizedMsg, tone: 'warning' });
        setWinGetInlineFeedback({ text: localizedMsg, tone: 'warning' });
      }
    } catch {
      const errMsg = localizeRuntimeText(language, 'Unable to start WinGet package updates.');
      setBanner({ text: errMsg, tone: 'warning' });
      setWinGetInlineFeedback({ text: errMsg, tone: 'warning' });
    } finally {
      setBusyAction(false);
    }
  };

  return (
    <>
      <PageHeader
        title={t('security.title')}
        subtitle={t('security.subtitle')}
        rightSlot={
          <StatusBadge
            label={isRunning ? t('security.badge.running') : t('security.badge.manual')}
            tone={isRunning ? 'accent' : 'normal'}
          />
        }
      />

      {/* Active Progress / Status Banner */}
      {(isRunning || banner || pendingKey) && (
        <section ref={progressBannerRef} className="vergil-panel" style={{ display: 'flex', flexDirection: 'column', gap: '10px' }}>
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
                  <span>
                    {progress.activeLabel
                      ? localizeRuntimeText(language, progress.activeLabel)
                      : t('security.runningFallback')}
                  </span>
                </div>
                <span className="vergil-mono" style={{ fontSize: '12px', color: 'var(--accent-primary)' }}>
                  {progress.progressPercent !== null && progress.progressPercent !== undefined
                    ? `${progress.progressPercent}% (${progress.completedCount}/${progress.totalCount})`
                    : t('security.inProgress')}
                </span>
              </div>
              <div style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
                {localizeRuntimeText(language, progress.statusMessage)}
              </div>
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
                {t('security.winget.activeInstallerNote')}
              </div>
            </div>
          )}

          {banner && (
            <div
              role="status"
              style={{
                padding: '8px 12px',
                borderRadius: 'var(--radius-sm)',
                backgroundColor: 'var(--bg-canvas)',
                border: `1px solid ${banner.tone === 'warning' ? 'var(--status-warning-border)' : 'var(--border-muted)'}`,
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'space-between',
                gap: '10px',
                fontSize: '12.5px'
              }}
            >
              <span>{banner.text}</span>
              <StatusBadge
                label={
                  banner.tone === 'warning'
                    ? t('common.notice')
                    : banner.tone === 'normal'
                      ? t('common.done')
                      : t('common.status')
                }
                tone={banner.tone}
              />
            </div>
          )}
          {pendingKey && !isRunning && (
            <div role="status" className="vergil-notice warning">
              {manualRestart && postponed === pendingKey ? (
                <button type="button" className="vergil-btn vergil-btn-secondary" onClick={() => setPostponed('')}>
                  {t('security.winget.pendingRestart')}
                </button>
              ) : (
                <>
                  <span>
                    {initiated && t('notif.winget.initiated', { initiated })}{' '}
                    {prerequisite && t('notif.winget.prerequisite', { prerequisite })}{' '}
                    {deferred && t(manualRestart ? 'notif.winget.deferred' : 'notif.winget.restartPending', { deferred })}{' '}
                    {installerActive && t('security.winget.InstallerActive')}
                    {manualRestart && t('security.winget.howRestart')}
                  </span>
                  {manualRestart && <button type="button" className="vergil-btn vergil-btn-secondary"
                    onClick={() => setPostponed(pendingKey)}>{t('security.winget.later')}</button>}
                </>
              )}
            </div>
          )}
        </section>
      )}

      {/* 1. Microsoft Defender Status & Controlled Actions */}
      <section className="vergil-panel">
        <div className="vergil-panel-header" style={{ flexWrap: 'wrap', gap: '10px' }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <Shield size={16} color="#58A6FF" />
            <h2 className="vergil-panel-title">{t('security.defenderTitle')}</h2>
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
              <span>{defenderLoading ? t('common.loading') : t('security.refreshStatus')}</span>
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              disabled={!hostAvailable || isRunning || !defenderAvail.canUpdateSignatures}
              title={defenderAvail.disabledReason ?? t('security.updateSignatures')}
              onClick={() => {
                setPendingDefenderAction('defender:updateSignatures');
                setDefenderConfirmed(false);
              }}
            >
              {t('security.updateSignatures')}
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-primary"
              disabled={!hostAvailable || isRunning || !defenderAvail.canRunQuickScan}
              title={defenderAvail.disabledReason ?? t('security.quickScan')}
              onClick={() => {
                setPendingDefenderAction('defender:quickScan');
                setDefenderConfirmed(false);
              }}
            >
              {t('security.quickScan')}
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              disabled={!hostAvailable || busyAction}
              onClick={() => void handleOpenWindowsSecurity()}
            >
              <Shield size={13} />
              <span>{t('security.defender.openWindowsSecurity')}</span>
            </button>
          </div>
        </div>

        {effectiveDefender && (
          <p style={{ margin: '0 0 12px', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
            {localizeRuntimeText(language, effectiveDefender.summary)}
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
            <span>{localizeRuntimeText(language, defenderAvail.disabledReason)}</span>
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
            <div className="vergil-metric-label">{t('security.defender.protectionState')}</div>
            <div style={{ marginTop: '6px', fontSize: '13px', fontWeight: 500 }}>
              {effectiveDefender?.runningMode ?? t('common.unavailable')}
            </div>
          </div>
          <div>
            <div className="vergil-metric-label">{t('security.defender.signatureVersion')}</div>
            <div className="vergil-mono" style={{ marginTop: '6px', fontSize: '12.5px', color: 'var(--text-primary)' }}>
              {effectiveDefender?.signatureVersion ?? t('common.unavailable')}
            </div>
          </div>
          <div>
            <div className="vergil-metric-label">{t('security.defender.signatureUpdated')}</div>
            <div style={{ marginTop: '6px', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
              {formatDateTime(effectiveDefender?.signatureLastUpdatedUtc)}
            </div>
          </div>
          <div>
            <div className="vergil-metric-label">{t('security.defender.lastQuickScan')}</div>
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
                  {t('security.confirmTitle')}:{' '}
                  {pendingDefenderAction === 'defender:updateSignatures'
                    ? `${t('security.updateSignatures')} (Update-MpSignature)`
                    : `${t('security.quickScan')} (Start-MpScan -ScanType QuickScan)`}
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
                {t('common.cancel')}
              </button>
            </div>

            <div style={{ fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.5 }}>
              {pendingDefenderAction === 'defender:updateSignatures' ? (
                <>
                  <div>
                    <strong>{t('security.defender.networkDisclosureLabel')}</strong>{' '}
                    {t('security.defender.networkDisclosureBody')}
                  </div>
                  <div>
                    <strong>{t('security.defender.sigPrivilegeLabel')}</strong>{' '}
                    {t('security.defender.sigPrivilegeBody')}
                  </div>
                </>
              ) : (
                <>
                  <div>
                    <strong>{t('security.defender.remediationLabel')}</strong>{' '}
                    {t('security.defender.remediationBody')}
                  </div>
                  <div>
                    <strong>{t('security.defender.sigPrivilegeLabel')}</strong>{' '}
                    {t('security.defender.scanPrivilegeBody')}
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
                <span>{t('security.defender.confirmCheckbox')}</span>
              </label>
              <button
                type="button"
                className="vergil-btn vergil-btn-primary"
                disabled={!defenderConfirmed || busyAction}
                onClick={() => void handleConfirmDefender()}
              >
                <Play size={13} />
                <span>{busyAction ? t('common.starting') : t('common.confirm')}</span>
              </button>
            </div>
          </div>
        )}

        {effectiveDefender && effectiveDefender.registeredProducts.length > 0 && (
          <div style={{ marginTop: '12px' }}>
            <div className="vergil-metric-label" style={{ marginBottom: '6px' }}>
              {t('security.defender.registeredProducts')}
            </div>
            <div className="vergil-table-wrap">
              <table className="vergil-table">
                <thead>
                  <tr>
                    <th>{t('security.defender.colProduct')}</th>
                    <th>{t('security.defender.colState')}</th>
                    <th>{t('security.defender.colDefinitions')}</th>
                  </tr>
                </thead>
                <tbody>
                  {effectiveDefender.registeredProducts.map((prod, idx) => {
                    const isStateUnknown = prod.protectionStatus === 'Unknown' || prod.isEnabled === null || prod.isEnabled === undefined;
                    const isDefsUnknown = prod.definitionStatus === 'Unknown' || prod.isUpToDate === null || prod.isUpToDate === undefined;
                    return (
                      <tr key={`${prod.displayName}-${idx}`}>
                        <td style={{ fontWeight: 500 }}>{prod.displayName}</td>
                        <td>
                          <StatusBadge
                            label={
                              isStateUnknown
                                ? t('security.defender.stateUnknown')
                                : prod.isEnabled
                                  ? t('security.defender.stateActive')
                                  : t('security.defender.stateInactive')
                            }
                            tone={isStateUnknown ? 'warning' : prod.isEnabled ? 'normal' : 'neutral'}
                          />
                        </td>
                        <td>
                          <StatusBadge
                            label={
                              isDefsUnknown
                                ? t('security.defender.defsUnknown')
                                : prod.isUpToDate
                                  ? t('security.defender.defsUpToDate')
                                  : t('security.defender.defsOutOfDate')
                            }
                            tone={isDefsUnknown ? 'warning' : prod.isUpToDate ? 'normal' : 'warning'}
                          />
                        </td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </div>
          </div>
        )}

        {effectiveDefender && (
          <div style={{ marginTop: '10px', fontSize: '11.5px', color: 'var(--text-secondary)' }}>
            {t('common.source')}: {effectiveDefender.dataSource}
            {effectiveDefender.unavailableReason
              ? ` · ${t('security.defender.notePrefix')}: ${localizeRuntimeText(language, effectiveDefender.unavailableReason)}`
              : ''}
          </div>
        )}
      </section>

      {/* 2. Software Updates (WinGet — Standard User Only) */}
      <section className="vergil-panel" style={{ display: 'flex', flexDirection: 'column', gap: '12px' }}>
        <div className="vergil-panel-header" style={{ marginBottom: 0, flexWrap: 'wrap', gap: '10px' }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: '10px', flexWrap: 'wrap' }}>
            <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
              <Download size={16} color="#58A6FF" />
              <h2 className="vergil-panel-title">{t('security.wingetTitle')}</h2>
            </div>
            <StatusBadge
              label={
                winGetCap?.isAvailable
                  ? winGetCap.version
                    ? `WinGet ${winGetCap.version}`
                    : 'WinGet'
                  : `WinGet ${t('common.unavailable')}`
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
              <span>{discovering ? t('security.checkingUpdates') : t('security.checkUpdates')}</span>
            </button>
          </div>

          <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
            {winGetDirectWithheld ? (
              <button
                type="button"
                className="vergil-btn vergil-btn-secondary"
                style={{ height: '28px', fontSize: '12px' }}
                disabled={!hostAvailable || busyAction}
                onClick={() => void handleOpenMicrosoftStoreUpdates()}
              >
                <Download size={12} />
                <span>{t('security.winget.openStoreUpdatesButton')}</span>
              </button>
            ) : (
              <>
                <button
                  type="button"
                  className="vergil-btn vergil-btn-secondary"
                  style={{ height: '28px', fontSize: '12px' }}
                  disabled={locked || selectableUpdates.length === 0}
                  onClick={selectAllSelectable}
                >
                  {t('common.all')} ({Math.min(selectableUpdates.length, MAX_WINGET_BATCH)})
                </button>
                <button
                  type="button"
                  className="vergil-btn vergil-btn-secondary"
                  style={{ height: '28px', fontSize: '12px' }}
                  disabled={selectedPackages.length === 0 || isRunning}
                  onClick={() => {
                    setRetryKey(null);
                    setSelectedKeys([]);
                    setReviewingWinGet(false);
                    setWinGetConfirmed(false);
                  }}
                >
                  {t('common.clear')} ({selectedPackages.length})
                </button>
                <button
                  type="button"
                  className="vergil-btn vergil-btn-primary"
                  style={{ height: '28px', fontSize: '12px' }}
                  disabled={selectedPackages.length === 0 || locked}
                  onClick={() => {
                    setReviewingWinGet(true);
                    setWinGetConfirmed(false);
                  }}
                >
                  {t('security.reviewSelected', { count: selectedPackages.length })}
                </button>
                <button
                  type="button"
                  className="vergil-btn vergil-btn-secondary"
                  style={{ height: '28px', fontSize: '12px' }}
                  disabled={!hostAvailable || busyAction}
                  onClick={() => void handleOpenMicrosoftStoreUpdates()}
                >
                  <span>{t('security.winget.openStoreUpdatesButton')}</span>
                </button>
              </>
            )}
          </div>
        </div>

        {winGetDirectWithheld && (
          <div className="vergil-notice warning" style={{ fontSize: '12px' }}>
            <span>{t('security.winget.directWithheldNotice')}</span>
          </div>
        )}

        {(unresolvedWinGetOps.length > 0 || secState?.winGetBacklogReadError) && (
          <div
            className="vergil-notice warning"
            style={{ display: 'flex', flexDirection: 'column', gap: '10px', alignItems: 'stretch' }}
          >
            <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
              <div style={{ display: 'flex', alignItems: 'center', gap: '8px', fontSize: '12.5px' }}>
                <AlertTriangle size={14} color="#D29922" />
                <span>
                  {secState?.winGetBacklogReadError
                    ? t('security.winget.BacklogUnavailable')
                    : `${t('security.winget.reconcileBanner')} (${unresolvedWinGetOps.map((u) => `${u.packageId} → ${u.targetVersion}`).join(', ')})`}
                </span>
              </div>
              <button
                type="button"
                className="vergil-btn vergil-btn-secondary"
                disabled={!hostAvailable || busyAction || isRunning || recoveryInFlight}
                onClick={() => void handleReconcileWinGet()}
              >
                <RefreshCw size={12} />
                <span>{t('security.winget.reconcileButton')}</span>
              </button>
            </div>

            {unresolvedWinGetOps.map((op) => {
              const isExpanded = recoveringOpId === op.operationInstanceId;
              const eligible = recoveryEligible(op);
              const disabled = !hostAvailable || isRunning || busyAction || recoveryInFlight || !eligible;
              const needsReboot = op.rebootEvidenceRequired && !op.rebootEvidenceEstablished;
              return (
                <div
                  key={op.operationInstanceId}
                  style={{
                    padding: '10px 12px',
                    borderRadius: 'var(--radius-sm)',
                    backgroundColor: 'var(--bg-canvas)',
                    border: '1px solid var(--border-muted)',
                    display: 'flex',
                    flexDirection: 'column',
                    gap: '8px'
                  }}
                >
                  <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '10px', flexWrap: 'wrap' }}>
                    <div style={{ display: 'flex', flexDirection: 'column', gap: '2px', fontSize: '12px' }}>
                      <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
                        <strong>
                          {op.packageName} ({op.packageId}) → {op.targetVersion}
                        </strong>
                        <span className="vergil-mono" style={{ fontSize: '11px', color: 'var(--text-muted)' }}>
                          {t('security.winget.recoverOperationId')}: {op.operationInstanceId}
                        </span>
                        {eligible && (
                          <StatusBadge label={t('security.winget.recoverEligibleBadge')} tone="accent" />
                        )}
                        {op.rebootEvidenceRequired && op.rebootEvidenceEstablished && (
                          <StatusBadge label={t('security.winget.recoverRebootVerifiedBadge')} tone="normal" />
                        )}
                        {!eligible && (
                          <StatusBadge label={t('security.winget.recoverBlockedBadge')} tone="warning" />
                        )}
                      </div>
                      {needsReboot && (
                        <strong role="alert" style={{ color: 'var(--text-primary)', fontSize: '13px' }}>
                          {t('security.winget.RebootRequired')}
                        </strong>
                      )}
                      {(op.processTreeObservationIncomplete || op.descendantEvidenceCorrupted) && (
                        <span>{t('security.winget.recoverHistory')}</span>
                      )}
                      {(!snapshotAvailable || op.recoveryReason !== 'RebootRequired') && (
                        <span role="status">
                          {!snapshotAvailable ? t('security.winget.InspectionUnavailable')
                            : eligible ? t('security.winget.recoverInactive')
                            : op.recoveryReason ? t(`security.winget.${op.recoveryReason}`)
                            : t('security.winget.recoverVerifyFirstHint')}
                        </span>
                      )}
                      {(op.reason || op.recoveryBlockedReason) && (
                        <details style={{ color: 'var(--text-secondary)', overflowWrap: 'anywhere' }}>
                          <summary>{t('security.winget.observationDetails')}</summary>
                          <div>{op.reason}</div>
                          <div>{op.recoveryBlockedReason}</div>
                        </details>
                      )}
                    </div>

                    <button
                      type="button"
                      className="vergil-btn vergil-btn-secondary"
                      style={{ height: '28px', fontSize: '12px' }}
                      aria-expanded={isExpanded}
                      disabled={disabled}
                      onClick={() => setRecoveringOpId(isExpanded ? null : op.operationInstanceId)}
                    >
                      <span>{t('security.winget.recoverAction')}</span>
                    </button>
                  </div>

                  {isExpanded && !isRunning && (
                    <div
                      style={{
                        padding: '10px 12px',
                        borderRadius: 'var(--radius-sm)',
                        border: '1px solid var(--accent-primary)',
                        backgroundColor: 'rgba(88, 166, 255, 0.05)',
                        display: 'flex',
                        flexDirection: 'column',
                        gap: '8px'
                      }}
                    >
                      <div style={{ fontSize: '12.5px', fontWeight: 600 }}>
                        {t('security.winget.recoverDisclosureTitle')}
                      </div>
                      <ul style={{ margin: 0, paddingLeft: '18px', fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.55 }}>
                        <li>{t('security.winget.recoverDisclosure1')}</li>
                        <li>{t('security.winget.recoverDisclosure2')}</li>
                        <li>{t('security.winget.recoverDisclosure3')}</li>
                        <li>{t('security.winget.recoverDisclosure4')}</li>
                        <li>{t('security.winget.recoverDisclosure5')}</li>
                        <li>{t('security.winget.recoverDisclosure6')}</li>
                      </ul>
                      <div style={{ fontSize: '11.5px', color: 'var(--text-muted)' }}>
                        {t('security.winget.recoverNativeNote')}
                      </div>
                      <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'flex-end', gap: '8px', flexWrap: 'wrap' }}>
                        <button
                          type="button"
                          className="vergil-btn vergil-btn-secondary"
                          style={{ height: '28px', fontSize: '12px' }}
                          disabled={recoveryInFlight}
                          onClick={() => setRecoveringOpId(null)}
                        >
                          {t('common.cancel')}
                        </button>
                        <button
                          type="button"
                          className="vergil-btn vergil-btn-primary"
                          style={{ height: '28px', fontSize: '12px' }}
                          disabled={disabled}
                          onClick={() => void handleRecoverInterruptedUpdate(op.operationInstanceId)}
                        >
                          <span>
                            {recoveryInFlight
                              ? t('security.winget.recoverProcessing')
                              : t('security.winget.recoverConfirmNativeButton')}
                          </span>
                        </button>
                      </div>
                    </div>
                  )}
                </div>
              );
            })}
          </div>
        )}

        <div style={{ display: 'flex', alignItems: 'center', gap: '8px', fontSize: '12px', color: 'var(--text-secondary)' }}>
          <Globe size={13} color="#58A6FF" />
          <span>{t('security.winget.standardUserDisclosure')}</span>
        </div>

        {winGetCap?.trustVerificationSummary && (
          <div style={{ fontSize: '11.5px', color: 'var(--text-muted)' }}>
            {localizeRuntimeText(language, winGetCap.trustVerificationSummary)}
          </div>
        )}

        {discovery && (
          <div style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
            {t('security.winget.lastChecked')}: {formatDateTime(discovery.discoveredAtUtc)} — {discovery.succeeded && !winGetDirectWithheld
              ? t('security.winget.selection', selectionCounts(updates)) : localizeRuntimeText(language, discovery.summary)}
            {!!(discovery.unknownVersionCount || discovery.pinnedOrFilteredCount) && ' ' + t('security.winget.omitted', {
              unknown: discovery.unknownVersionCount, pins: discovery.pinnedOrFilteredCount
            })}
            {winGetCap?.configuredSources && winGetCap.configuredSources.length > 0
              ? ` · ${t('security.winget.sourcesLabel')}: ${winGetCap.configuredSources.join(', ')}`
              : ''}
          </div>
        )}

        {winGetInlineFeedback && !reviewingWinGet && (
          <div
            role="status"
            className={`vergil-notice ${winGetInlineFeedback.tone === 'warning' ? 'warning' : ''}`}
          >
            <span>{winGetInlineFeedback.text}</span>
            <StatusBadge
              label={winGetInlineFeedback.tone === 'warning' ? t('common.notice') : t('common.status')}
              tone={winGetInlineFeedback.tone}
            />
          </div>
        )}

        {/* Explicit Review & Confirmation Drawer for Selected WinGet Updates */}
        {reviewingWinGet && selectedPackages.length > 0 && !isRunning && !winGetDirectWithheld && (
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
              <strong ref={reviewHeading} tabIndex={-1} style={{ fontSize: '13px' }}>
                {t('security.winget.reviewHeading', { count: selectedPackages.length })}
              </strong>
              <button
                type="button"
                className="vergil-btn vergil-btn-secondary"
                style={{ height: '26px', fontSize: '12px' }}
                onClick={() => {
                  setReviewingWinGet(false);
                  setRetryKey(null);
                  setWinGetConfirmed(false);
                }}
              >
                {t('security.winget.closeReview')}
              </button>
            </div>

            <div style={{ fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.5 }}>
              {retryKey && <p role="status">{t('security.winget.retryReview')}</p>}
              <strong>{t('security.winget.networkInstallerLabel')}</strong>{' '}
              {t('security.winget.networkInstallerBody')}
            </div>

            <div style={{ maxHeight: '160px', overflow: 'auto', border: '1px solid var(--border-muted)', borderRadius: 'var(--radius-sm)' }}>
              <table className="vergil-table">
                <thead>
                  <tr>
                    <th>{t('security.winget.colApp')}</th>
                    <th>{t('security.winget.colExactId')}</th>
                    <th>{t('security.winget.colVersionChange')}</th>
                    <th>{t('security.winget.colSource')}</th>
                  </tr>
                </thead>
                <tbody>
                  {selectedPackages.map((p) => (
                    <tr key={candidateKey(p)}>
                      <td style={{ fontWeight: 500 }}>{p.name}
                        {p.selectionReason && <div>{t(`security.winget.${p.selectionReason}`)}</div>}
                      </td>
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

            {winGetInlineFeedback && (
              <div
                role="alert"
                className={`vergil-notice ${winGetInlineFeedback.tone === 'warning' ? 'warning' : ''}`}
              >
                <span>{winGetInlineFeedback.text}</span>
                <StatusBadge
                  label={winGetInlineFeedback.tone === 'warning' ? t('common.notice') : t('common.status')}
                  tone={winGetInlineFeedback.tone}
                />
              </div>
            )}

            <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}>
              <label style={{ display: 'flex', alignItems: 'center', gap: '8px', fontSize: '12.5px', cursor: 'pointer' }}>
                <input
                  type="checkbox"
                  checked={winGetConfirmed}
                  disabled={busyAction || isRunning}
                  onChange={(e) => setWinGetConfirmed(e.target.checked)}
                />
                <span>{t('security.winget.confirmCheckbox')}</span>
              </label>
              <button
                type="button"
                className="vergil-btn vergil-btn-primary"
                disabled={!winGetConfirmed || locked}
                onClick={() => void handleConfirmWinGet()}
              >
                <Download size={13} />
                <span>
                  {busyAction
                    ? t('common.starting')
                    : t('security.updateSelected', { count: selectedPackages.length })}
                </span>
              </button>
            </div>
          </div>
        )}

        <div className="vergil-table-wrap">
          <table className="vergil-table">
            <thead>
              <tr>
                {!winGetDirectWithheld && <th style={{ width: '36px' }}>{t('security.winget.colSelect')}</th>}
                <th>{t('security.winget.colName')}</th>
                <th>{t('security.winget.colId')}</th>
                <th>{t('security.winget.colInstalled')}</th>
                <th>{t('security.winget.colAvailable')}</th>
                <th>{t('security.winget.colSource')}</th>
                {winGetDirectWithheld && <th>{t('security.winget.colManualCommand')}</th>}
              </tr>
            </thead>
            <tbody>
              {!discovery ? (
                <tr>
                  <td colSpan={6} style={{ textAlign: 'center', color: 'var(--text-secondary)', padding: '22px 14px' }}>
                    {winGetCap?.isAvailable
                      ? t('security.winget.noCheckYet')
                      : winGetCap?.unavailableReason
                        ? localizeRuntimeText(language, winGetCap.unavailableReason)
                        : t('common.unavailable')}
                  </td>
                </tr>
              ) : updates.length === 0 ? (
                <tr>
                  <td colSpan={6} style={{ textAlign: 'center', color: 'var(--text-secondary)', padding: '22px 14px' }}>
                    {discovery.succeeded ? t('security.winget.upToDate') : localizeRuntimeText(language, discovery.summary)}
                  </td>
                </tr>
              ) : (
                updates.map((u) => {
                  const checked = actionable(u) && selectedKeys.includes(candidateKey(u));
                  const manualCmd = actionable(u)
                    ? `winget upgrade --id ${u.packageId} --exact --source ${u.source} --version ${u.availableVersion}`
                    : '';
                  return (
                    <tr
                      key={candidateKey(u)}
                      style={{ opacity: u.isAmbiguous ? 0.65 : 1 }}
                    >
                      {!winGetDirectWithheld && (
                        <td>
                          <input
                            type="checkbox"
                            checked={checked}
                            disabled={locked || !actionable(u)}
                            aria-label={`${t('security.winget.colSelect')} ${u.packageId}`}
                            title={u.ambiguityReason ? localizeRuntimeText(language, u.ambiguityReason) : `${t('security.winget.colSelect')} ${u.packageId}`}
                            onChange={() => togglePackage(candidateKey(u))}
                          />
                        </td>
                      )}
                      <td>
                        <div style={{ fontWeight: 500 }}>{u.name}</div>
                        {(u.isAmbiguous || u.selectionReason) && (
                          <div style={{ fontSize: '12px', color: '#D29922', whiteSpace: 'normal' }}>
                            {u.isAmbiguous ? t('security.winget.ambiguous') : t(`security.winget.${u.selectionReason!}`)}
                          </div>
                        )}
                        {!winGetDirectWithheld && !u.isAmbiguous && u.retryOperationId && (
                          <button type="button" className="vergil-btn vergil-btn-secondary" disabled={locked}
                            aria-label={`${t('security.winget.retry')} ${u.packageId}`}
                            onClick={() => {
                              setSelectedKeys([]);
                              setRetryKey(candidateKey(u));
                              setWinGetConfirmed(false);
                              setWinGetInlineFeedback(null);
                              setReviewingWinGet(true);
                            }}>{t('security.winget.retry')}</button>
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
                          label={u.source || t('common.unknown')}
                          tone={u.isAmbiguous ? 'warning' : 'neutral'}
                        />
                      </td>
                      {winGetDirectWithheld && (
                        <td className="vergil-mono" style={{ fontSize: '11px', color: 'var(--text-secondary)', wordBreak: 'break-all' }}>
                          {manualCmd || t('common.unavailable')}
                        </td>
                      )}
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
          <h3 className="vergil-panel-title">{t('security.recentHistory')}</h3>
          <StatusBadge
            label={recentResults.length > 0 ? `${recentResults.length}` : t('common.none')}
            tone={recentResults.length > 0 ? 'accent' : 'neutral'}
          />
        </div>
        {rebooted.length > 0 && (
          <div className="vergil-notice" role="status">
            <div>
              <strong>{t('security.winget.rebooted')}</strong>
              {rebooted.map(n => (
                <div key={n.operationInstanceId}>
                  {n.packageId} → {n.targetVersion} · {unresolvedWinGetOps.some(op => op.operationInstanceId === n.operationInstanceId)
                    ? t('security.winget.reconcileBanner')
                    : n.disposition === 'Prerequisite'
                    ? t('security.winget.retryAfter')
                    : versionChecks[n.operationInstanceId] === true ? t('security.winget.checkedAfter') : <>
                      {t(versionChecks[n.operationInstanceId] === false ? 'security.winget.checkFailed' : 'security.winget.uncheckedAfter')}{' '}
                      <button type="button" className="vergil-btn vergil-btn-secondary" disabled={locked}
                        aria-label={`${t('security.winget.reconcileButton')} ${n.packageId}`}
                        onClick={() => void verifyAfterRestart(n.operationInstanceId)}>
                        {t('security.winget.reconcileButton')}
                      </button>
                    </>}
                </div>
              ))}
            </div>
            <button type="button" className="vergil-btn vergil-btn-secondary" onClick={() => {
              const ids = notices.filter(n => n.rebootVerified).map(n => n.operationInstanceId);
              setDismissed(ids);
              try { localStorage.setItem('vergil.rebootNotices', ids.join(',')); }
              catch { /* The notice stays dismissed for this view. */ }
            }}>{t('security.winget.dismiss')}</button>
          </div>
        )}
        <table className="vergil-table">
          <thead>
            <tr>
              <th>{t('security.winget.colName')}</th>
              <th>{t('common.status')}</th>
              <th>{t('diagnostics.latestSummary')}</th>
              <th>{t('activity.colTime')}</th>
              <th>ms/s</th>
              <th>{t('common.details')}</th>
            </tr>
          </thead>
          <tbody>
            {recentResults.length === 0 ? (
              <tr>
                <td colSpan={6} style={{ textAlign: 'center', color: 'var(--text-secondary)', padding: '22px 14px' }}>
                  {t('security.recentHistoryEmpty')}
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
                          {res.usedElevation ? t('common.elevated') : t('common.standardUser')}
                          {res.installedVersionBefore && res.targetVersion
                            ? ` · ${res.installedVersionBefore} → ${res.targetVersion}`
                            : ''}
                        </div>
                      </td>
                      <td>
                        <div style={{ display: 'flex', flexDirection: 'column', gap: '4px', alignItems: 'flex-start' }}>
                          <StatusBadge label={historyStatus(res)} tone={opStatusTone(res.status)} />
                        </div>
                      </td>
                      <td style={{ maxWidth: '380px', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
                        {historySummary(res)}
                      </td>
                      <td style={{ fontSize: '12px', whiteSpace: 'nowrap', color: 'var(--text-secondary)' }}>
                        {formatDateTime(res.completedAtUtc)}
                      </td>
                      <td className="vergil-mono" style={{ fontSize: '12px', whiteSpace: 'nowrap' }}>
                        {formatDuration(res.durationMs, locale)}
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
                          <span>{expanded ? t('common.hide') : t('common.inspect')}</span>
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
                                <strong>{t('common.source')}:</strong> {res.dataSource}
                              </span>
                              <span>
                                <strong>{t('common.exitCode')}:</strong> <span className="vergil-mono">{res.exitCode ?? 'n/a'}
                                  {res.exitCode != null && ` (0x${(res.exitCode >>> 0).toString(16).toUpperCase().padStart(8, '0')})`}
                                </span>
                              </span>
                              {res.installedVersionAfter && (
                                <span>
                                  <strong>{t('security.winget.versionAfter')}:</strong> <span className="vergil-mono">{res.installedVersionAfter}</span>
                                </span>
                              )}
                            </div>
                            <div>{res.summary}</div>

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
                                  {t('security.winget.rawOutputTitle')}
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
