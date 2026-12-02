import { Fragment, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  AlertTriangle,
  ChevronDown,
  ChevronRight,
  Lock,
  Play,
  RefreshCw,
  Search,
  ShieldAlert,
  Trash2,
  Wrench
} from 'lucide-react';
import { PageHeader } from '../components/PageHeader';
import { StatusBadge, type BadgeTone } from '../components/StatusBadge';
import { useI18n } from '../i18n/I18nContext';
import {
  localizeMaintenanceOpDef,
  localizeMaintenanceOpName,
  localizeMaintenanceRecommendation,
  localizeRuntimeText
} from '../i18n/domainLocalizer';
import { formatBytesCompact, formatNumberLocale, formatTimestampDateTime } from '../utils/formatters';
import type {
  MaintenanceCategory,
  MaintenanceOperationDefinition,
  MaintenanceOperationStatus,
  MaintenanceStateSnapshot
} from '../types/telemetry';
import {
  executeMaintenanceOperation,
  openNativeWindowsTool,
  previewMaintenanceOperation,
  reconcileMaintenanceServicing,
  requestMaintenanceState
} from '../services/hostBridge';

type MaintenanceViewTab = 'operations' | 'history';

interface MaintenancePageProps {
  hostAvailable: boolean;
  initialFocusOperationId?: string | null;
  onConsumeFocusOperation?: () => void;
  onOperationCompleted?: () => void;
}

const CATEGORY_ORDER: Array<{ id: MaintenanceCategory; icon: typeof Trash2 }> = [
  { id: 'Cleanup', icon: Trash2 },
  { id: 'WindowsMaintenance', icon: Wrench },
  { id: 'SystemRepair', icon: ShieldAlert }
];

function statusTone(status: MaintenanceOperationStatus): BadgeTone {
  switch (status) {
    case 'Completed':
      return 'normal';
    case 'Running':
    case 'PreviewReady':
    case 'DelegatedToNativeInterface':
      return 'accent';
    case 'PartiallyCompleted':
    case 'Failed':
    case 'Inconclusive':
    case 'PendingReconciliation':
      return 'warning';
    case 'NotRun':
    case 'Cancelled':
    case 'Skipped':
    case 'Unavailable':
    case 'ConfirmedNotStarted':
    default:
      return 'neutral';
  }
}

function formatDuration(ms: number, locale: string): string {
  if (ms < 1000) return `${formatNumberLocale(ms, 0, locale)} ms`;
  const sec = ms / 1000;
  if (sec < 60) return `${formatNumberLocale(sec, 1, locale)} s`;
  const m = Math.floor(sec / 60);
  const rem = Math.round(sec % 60);
  return `${m}m ${rem}s`;
}

export function MaintenancePage({
  hostAvailable,
  initialFocusOperationId,
  onConsumeFocusOperation,
  onOperationCompleted
}: MaintenancePageProps) {
  const { t, language, locale, unitSystem } = useI18n();
  const [viewTab, setViewTab] = useState<MaintenanceViewTab>('operations');
  const [state, setState] = useState<MaintenanceStateSnapshot | null>(null);
  const [selectedOpId, setSelectedOpId] = useState<string | null>(null);
  const [selectedTempCandidateIds, setSelectedTempCandidateIds] = useState<string[]>([]);
  const [confirmed, setConfirmed] = useState(false);
  const [busyAction, setBusyAction] = useState(false);
  const [banner, setBanner] = useState<{ text: string; tone: BadgeTone } | null>(null);
  const [expandedKey, setExpandedKey] = useState<string | null>(null);

  const reviewPanelRef = useRef<HTMLDivElement | null>(null);
  const wasRunningRef = useRef(false);

  const localizeStatus = (status: MaintenanceOperationStatus): string =>
    t(`maintenance.status.${status}` as Parameters<typeof t>[0]);

  const localizeCatTitle = (cat: MaintenanceCategory): string =>
    t(`maintenance.cat.${cat}` as Parameters<typeof t>[0]);

  const localizeCatBadge = (cat: MaintenanceCategory): string =>
    t(`maintenance.cat.${cat}.badge` as Parameters<typeof t>[0]);

  const refreshState = useCallback(async () => {
    if (!hostAvailable) return;
    const next = await requestMaintenanceState();
    if (next) {
      setState(next);
      if (wasRunningRef.current && !next.progress.isRunning) {
        onOperationCompleted?.();
      }
      wasRunningRef.current = next.progress.isRunning;
    }
  }, [hostAvailable, onOperationCompleted]);

  useEffect(() => {
    void refreshState();
  }, [refreshState]);

  const isRunning = state?.progress.isRunning ?? false;
  useEffect(() => {
    if (!hostAvailable || !isRunning) return;
    const id = window.setInterval(() => {
      void refreshState();
    }, 1000);
    return () => window.clearInterval(id);
  }, [hostAvailable, isRunning, refreshState]);

  const catalog = useMemo(
    () => (state?.catalog ?? []).map((op) => localizeMaintenanceOpDef(language, op)),
    [state?.catalog, language]
  );
  const latestByOp = state?.latestByOperationId ?? {};
  const recentResults = state?.recentResults ?? [];
  const recommendations = useMemo(
    () => (state?.recommendations ?? []).map((rec) => localizeMaintenanceRecommendation(language, rec)),
    [state?.recommendations, language]
  );
  const progress = state?.progress;
  const tempPreview = state?.latestTempPreview ?? null;
  const recyclePreview = state?.latestRecycleBinPreview ?? null;

  // Reset explicit temp candidate selection whenever a fresh preview arrives (never silently auto-selecting uncertain candidates).
  useEffect(() => {
    setSelectedTempCandidateIds([]);
  }, [tempPreview?.previewId]);

  const toggleTempCandidate = (candidateId: string) => {
    setConfirmed(false);
    setSelectedTempCandidateIds((prev) =>
      prev.includes(candidateId) ? prev.filter((id) => id !== candidateId) : [...prev, candidateId]
    );
  };

  const handleOpenStorageSettings = async () => {
    if (!hostAvailable || busyAction) return;
    setBusyAction(true);
    try {
      const resp = await openNativeWindowsTool('storageSettings');
      setBanner({ text: localizeRuntimeText(language, resp.message), tone: resp.opened ? 'accent' : 'warning' });
    } finally {
      setBusyAction(false);
    }
  };

  const handleOpenNativeRecycleBin = async () => {
    if (!hostAvailable || busyAction) return;
    setBusyAction(true);
    try {
      const resp = await openNativeWindowsTool('recycleBin');
      setBanner({ text: localizeRuntimeText(language, resp.message), tone: resp.opened ? 'accent' : 'warning' });
    } finally {
      setBusyAction(false);
    }
  };

  const selectedOp: MaintenanceOperationDefinition | null = useMemo(
    () => catalog.find((c) => c.operationId === selectedOpId) ?? null,
    [catalog, selectedOpId]
  );

  const scrollToReview = useCallback(() => {
    window.setTimeout(() => {
      reviewPanelRef.current?.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }, 60);
  }, []);

  // When navigated from a Diagnostics finding, focus the relevant review panel WITHOUT auto-executing.
  useEffect(() => {
    if (!initialFocusOperationId || catalog.length === 0) return;
    const match = catalog.find((c) => c.operationId === initialFocusOperationId);
    if (match) {
      setViewTab('operations');
      setSelectedOpId(match.operationId);
      setConfirmed(false);
      scrollToReview();
    }
    onConsumeFocusOperation?.();
  }, [initialFocusOperationId, catalog, onConsumeFocusOperation, scrollToReview]);

  // Single clear entry action per operation: previews automatically when required and brings user to review panel.
  const handleOpenReview = async (op: MaintenanceOperationDefinition) => {
    setSelectedOpId(op.operationId);
    setConfirmed(false);
    setBanner(null);

    if (op.supportsPreview && hostAvailable && !isRunning) {
      setBusyAction(true);
      try {
        const resp = await previewMaintenanceOperation(op.operationId);
        if (resp) {
          setBanner({ text: localizeRuntimeText(language, resp.message), tone: resp.ok ? 'accent' : 'warning' });
        }
        await refreshState();
      } finally {
        setBusyAction(false);
      }
    }

    scrollToReview();
  };

  const handleRefreshPreview = async () => {
    if (!selectedOp || !selectedOp.supportsPreview || !hostAvailable || isRunning) return;
    setBusyAction(true);
    setConfirmed(false);
    try {
      const resp = await previewMaintenanceOperation(selectedOp.operationId);
      if (resp) {
        setBanner({ text: localizeRuntimeText(language, resp.message), tone: resp.ok ? 'accent' : 'warning' });
      }
      await refreshState();
    } finally {
      setBusyAction(false);
    }
  };

  const activePreviewId = useMemo(() => {
    if (!selectedOp) return undefined;
    if (selectedOp.operationId === 'cleanup:tempFiles') return tempPreview?.previewId;
    if (selectedOp.operationId === 'cleanup:recycleBin') return recyclePreview?.previewId;
    return undefined;
  }, [selectedOp, tempPreview, recyclePreview]);

  const canExecuteSelected = Boolean(
    selectedOp &&
      hostAvailable &&
      !isRunning &&
      !busyAction &&
      confirmed &&
      (!selectedOp.supportsPreview || Boolean(activePreviewId)) &&
      (selectedOp.operationId !== 'cleanup:tempFiles' || selectedTempCandidateIds.length > 0)
  );

  const handleExecute = async () => {
    if (!selectedOp || !canExecuteSelected) return;
    setBusyAction(true);
    setBanner(null);
    try {
      const resp = await executeMaintenanceOperation(
        selectedOp.operationId,
        true,
        activePreviewId,
        selectedOp.operationId === 'cleanup:tempFiles' ? selectedTempCandidateIds : undefined
      );
      if (resp.started) {
        wasRunningRef.current = true;
        setConfirmed(false);
        setSelectedTempCandidateIds([]);
        setBanner({ text: localizeRuntimeText(language, resp.message), tone: 'accent' });
        await refreshState();
      } else {
        setBanner({ text: localizeRuntimeText(language, resp.message), tone: 'warning' });
      }
    } finally {
      setBusyAction(false);
    }
  };

  const unresolvedOps = state?.unresolvedServicingOperations ?? [];

  const handleReconcile = async () => {
    if (!hostAvailable || busyAction) return;
    setBusyAction(true);
    setBanner(null);
    try {
      const resp = await reconcileMaintenanceServicing();
      setBanner({
        text: localizeRuntimeText(language, resp.message),
        tone: resp.remainingUnresolvedCount === 0 ? 'normal' : 'warning'
      });
      await refreshState();
    } finally {
      setBusyAction(false);
    }
  };

  return (
    <div className="vergil-page">
      <PageHeader
        title={t('maintenance.title')}
        subtitle={t('maintenance.subtitle')}
        rightSlot={
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
            <StatusBadge
              label={isRunning ? t('maintenance.badge.running') : t('maintenance.badge.manual')}
              tone={isRunning ? 'accent' : 'normal'}
            />
            {unresolvedOps.length > 0 && (
              <button
                type="button"
                className="vergil-btn vergil-btn-secondary"
                disabled={!hostAvailable || busyAction}
                onClick={() => void handleReconcile()}
              >
                <ShieldAlert size={13} />
                <span>{t('maintenance.reconcile.button')}</span>
              </button>
            )}
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              disabled={!hostAvailable || busyAction}
              onClick={() => void refreshState()}
            >
              <RefreshCw size={13} />
              <span>{t('common.refresh')}</span>
            </button>
          </div>
        }
      />

      {unresolvedOps.length > 0 && (
        <section
          className="vergil-panel"
          style={{ borderColor: 'var(--status-warning)', display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' }}
        >
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
            <AlertTriangle size={15} style={{ color: 'var(--status-warning)', flexShrink: 0 }} />
            <span>{t('maintenance.reconcile.banner')}</span>
          </div>
          <button
            type="button"
            className="vergil-btn vergil-btn-secondary"
            disabled={!hostAvailable || busyAction}
            onClick={() => void handleReconcile()}
          >
            <ShieldAlert size={13} />
            <span>{t('maintenance.reconcile.button')}</span>
          </button>
        </section>
      )}

      {/* Active Progress & Status Banner */}
      {(isRunning || banner) && (
        <section className="vergil-panel" style={{ display: 'flex', flexDirection: 'column', gap: '10px' }}>
          {isRunning && progress && (
            <div
              className="vergil-subpanel"
              style={{ borderColor: 'var(--accent-primary)', backgroundColor: 'rgba(88, 166, 255, 0.08)', display: 'flex', flexDirection: 'column', gap: '6px' }}
            >
              <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '10px' }}>
                <span style={{ fontWeight: 600, fontSize: '13px' }}>
                  {progress.activeOperationName
                    ? localizeMaintenanceOpName(language, progress.activeOperationId, progress.activeOperationName)
                    : t('maintenance.badge.running')}
                </span>
                <span className="font-mono" style={{ fontSize: '12px', color: 'var(--accent-primary)' }}>
                  {progress.progressPercent !== null && progress.progressPercent !== undefined
                    ? `${progress.progressPercent}%`
                    : t('common.loading')}
                </span>
              </div>
              {progress.statusMessage && (
                <div style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
                  {localizeRuntimeText(language, progress.statusMessage)}
                </div>
              )}
              {progress.isServicingOperation && (
                <div style={{ fontSize: '11.5px', color: 'var(--text-muted)' }}>
                  {t('diagnostics.servicingCancelNote')}
                </div>
              )}
            </div>
          )}

          {banner && (
            <div className={`vergil-notice ${banner.tone === 'warning' ? 'warning' : ''}`} role="status">
              <span>{banner.text}</span>
              <StatusBadge label={t('common.status')} tone={banner.tone} />
            </div>
          )}
        </section>
      )}

      {/* Separate Available Operations from Maintenance History */}
      <div className="vergil-tabs" role="tablist" aria-label={t('maintenance.title')}>
        <button
          type="button"
          role="tab"
          aria-selected={viewTab === 'operations'}
          className={`vergil-tab ${viewTab === 'operations' ? 'active' : ''}`}
          onClick={() => setViewTab('operations')}
        >
          {t('maintenance.tab.operations')}
        </button>
        <button
          type="button"
          role="tab"
          aria-selected={viewTab === 'history'}
          className={`vergil-tab ${viewTab === 'history' ? 'active' : ''}`}
          onClick={() => setViewTab('history')}
        >
          {t('maintenance.tab.history')} ({recentResults.length})
        </button>
      </div>

      {viewTab === 'operations' && (
        <div style={{ display: 'flex', flexDirection: 'column', gap: '16px' }}>
          {recommendations.length > 0 && (
            <section className="vergil-panel" style={{ borderLeft: '3px solid var(--accent-primary)' }}>
              <div className="vergil-panel-header" style={{ marginBottom: '8px' }}>
                <h3 className="vergil-panel-title">{t('maintenance.recommendationsTitle')}</h3>
              </div>
              <div style={{ display: 'flex', flexDirection: 'column', gap: '8px' }}>
                {recommendations.map((rec, idx) => (
                  <div key={idx} className="vergil-subpanel" style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: '12px', flexWrap: 'wrap' }}>
                    <div>
                      <div style={{ fontWeight: 600, fontSize: '12.5px' }}>{rec.title}</div>
                      <div style={{ fontSize: '12px', color: 'var(--text-secondary)', marginTop: '2px' }}>{rec.reason}</div>
                    </div>
                    <StatusBadge label={t('nav.diagnostics')} tone="accent" />
                  </div>
                ))}
              </div>
            </section>
          )}

          {/* Category Groups: System Cleanup, Windows Maintenance, System Repair */}
          {CATEGORY_ORDER.map(({ id: cat, icon: CatIcon }) => {
            const ops = catalog.filter((c) => c.category === cat);
            if (ops.length === 0) return null;

            return (
              <section key={cat} className="vergil-panel">
                <div className="vergil-panel-header" style={{ flexWrap: 'wrap' }}>
                  <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                    <CatIcon size={16} color="#58A6FF" />
                    <h2 className="vergil-panel-title">{localizeCatTitle(cat)}</h2>
                  </div>
                  <StatusBadge label={localizeCatBadge(cat)} tone={cat === 'Cleanup' ? 'normal' : 'warning'} />
                </div>

                <div className="vergil-grid-2" style={{ gap: '12px' }}>
                  {ops.map((op) => {
                    const latest = latestByOp[op.operationId];
                    const isSelected = selectedOpId === op.operationId;
                    return (
                      <div
                        key={op.operationId}
                        className="vergil-subpanel"
                        style={{
                          display: 'flex',
                          flexDirection: 'column',
                          justifyContent: 'space-between',
                          gap: '10px',
                          borderColor: isSelected ? 'var(--accent-primary)' : undefined
                        }}
                      >
                        <div>
                          <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '8px', flexWrap: 'wrap' }}>
                            <span style={{ fontWeight: 600, fontSize: '13.5px' }}>{op.displayName}</span>
                            <div style={{ display: 'flex', alignItems: 'center', gap: '6px' }}>
                              {op.requiresElevation ? (
                                <StatusBadge label={t('common.adminRequired')} tone="warning" />
                              ) : (
                                <StatusBadge label={t('common.standardUser')} tone="normal" />
                              )}
                              {latest && (
                                <StatusBadge label={localizeStatus(latest.status)} tone={statusTone(latest.status)} />
                              )}
                            </div>
                          </div>
                          <p style={{ margin: '6px 0 0', fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.5 }}>
                            {op.purpose}
                          </p>
                          {latest && (
                            <div style={{ marginTop: '8px', fontSize: '11.5px', color: 'var(--text-muted)' }}>
                              {t('diagnostics.latestSummary')}: {localizeRuntimeText(language, latest.summary)}
                            </div>
                          )}
                        </div>

                        <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'flex-end' }}>
                          <button
                            type="button"
                            className={`vergil-btn ${isSelected ? 'vergil-btn-primary' : 'vergil-btn-secondary'}`}
                            disabled={!hostAvailable || isRunning || busyAction}
                            onClick={() => void handleOpenReview(op)}
                          >
                            {op.supportsPreview ? <Search size={13} /> : <Wrench size={13} />}
                            <span>
                              {op.supportsPreview ? t('maintenance.action.preview') : t('maintenance.action.review')}
                            </span>
                          </button>
                        </div>
                      </div>
                    );
                  })}
                </div>
              </section>
            );
          })}

          {/* Dedicated Preview & Explicit Confirmation Panel */}
          {selectedOp && (
            <section
              ref={reviewPanelRef}
              className="vergil-panel"
              style={{ borderColor: 'var(--accent-primary)', display: 'flex', flexDirection: 'column', gap: '14px' }}
            >
              <div className="vergil-panel-header" style={{ marginBottom: 0, flexWrap: 'wrap' }}>
                <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                  <AlertTriangle size={16} color="#D29922" />
                  <h2 className="vergil-panel-title">
                    {t('maintenance.reviewPanelTitle')}: {selectedOp.displayName}
                  </h2>
                </div>
                <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                  {selectedOp.supportsPreview && (
                    <button
                      type="button"
                      className="vergil-btn vergil-btn-secondary"
                      disabled={isRunning || busyAction}
                      onClick={() => void handleRefreshPreview()}
                    >
                      <RefreshCw size={12} />
                      <span>{t('maintenance.action.refreshPreview')}</span>
                    </button>
                  )}
                  <button
                    type="button"
                    className="vergil-btn vergil-btn-secondary"
                    onClick={() => {
                      setSelectedOpId(null);
                      setConfirmed(false);
                    }}
                  >
                    {t('common.cancel')}
                  </button>
                </div>
              </div>

              <div className="vergil-notice warning">
                <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                  <AlertTriangle size={15} color="#D29922" />
                  <span>{t('maintenance.destructiveNotice')}</span>
                </div>
              </div>

              {/* Cleanup Preview Metrics */}
              {selectedOp.operationId === 'cleanup:tempFiles' && tempPreview && (
                <>
                  <div className="vergil-grid-4">
                    <div className="vergil-subpanel">
                      <div className="vergil-metric-label">{t('maintenance.reviewEstimatedSpace')}</div>
                      <div style={{ fontSize: '18px', fontWeight: 600, marginTop: '4px' }}>
                        {formatBytesCompact(tempPreview.estimatedRecoverableBytes, unitSystem, locale)}
                      </div>
                    </div>
                    <div className="vergil-subpanel">
                      <div className="vergil-metric-label">{t('maintenance.reviewEligibleFiles')}</div>
                      <div style={{ fontSize: '18px', fontWeight: 600, marginTop: '4px' }}>
                        {formatNumberLocale(tempPreview.eligibleFileCount, 0, locale)}
                      </div>
                    </div>
                    <div className="vergil-subpanel">
                      <div className="vergil-metric-label">{t('maintenance.reviewSkippedFiles')}</div>
                      <div style={{ fontSize: '18px', fontWeight: 600, marginTop: '4px' }}>
                        {formatNumberLocale(
                          tempPreview.excludedActiveOrRecentCount +
                            tempPreview.excludedLockedCount +
                            tempPreview.excludedReparseOrHardLinkCount +
                            tempPreview.excludedProtectedCount,
                          0,
                          locale
                        )}
                      </div>
                    </div>
                    <div className="vergil-subpanel">
                      <div className="vergil-metric-label">{t('activity.colTime')}</div>
                      <div className="font-mono" style={{ fontSize: '12px', marginTop: '6px' }}>
                        {formatTimestampDateTime(tempPreview.createdAtUtc, locale)}
                      </div>
                    </div>
                  </div>

                  <div className="vergil-notice warning" style={{ fontSize: '12px', display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '10px', flexWrap: 'wrap' }}>
                    <span>{t('maintenance.temp.cautionBanner')}</span>
                    <button
                      type="button"
                      className="vergil-btn vergil-btn-secondary"
                      style={{ height: '26px', fontSize: '11.5px' }}
                      disabled={!hostAvailable || busyAction}
                      onClick={() => void handleOpenStorageSettings()}
                    >
                      {t('maintenance.temp.openStorageOptional')}
                    </button>
                  </div>

                  {tempPreview.isTruncated && (
                    <div className="vergil-notice warning" style={{ fontSize: '12px' }}>
                      <span>
                        {t('maintenance.temp.truncatedNote', {
                          limit: tempPreview.previewCandidateLimit ?? 500,
                          omitted: tempPreview.omittedEligibleCount ?? 0
                        })}
                      </span>
                    </div>
                  )}

                  {tempPreview.sampleCandidates.length > 0 && (
                    <div className="vergil-subpanel" style={{ padding: '10px 12px' }}>
                      <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '8px', flexWrap: 'wrap', marginBottom: '8px' }}>
                        <div style={{ fontSize: '12px', fontWeight: 600 }}>
                          {t('maintenance.temp.candidatesTitle', { count: tempPreview.sampleCandidates.length })}
                        </div>
                        <div style={{ display: 'flex', alignItems: 'center', gap: '6px' }}>
                          <button
                            type="button"
                            className="vergil-btn vergil-btn-secondary"
                            style={{ height: '24px', fontSize: '11.5px' }}
                            disabled={isRunning || busyAction}
                            onClick={() => {
                              setConfirmed(false);
                              setSelectedTempCandidateIds(tempPreview.sampleCandidates.map((c) => c.candidateId));
                            }}
                          >
                            {t('maintenance.temp.selectAll', { count: tempPreview.sampleCandidates.length })}
                          </button>
                          <button
                            type="button"
                            className="vergil-btn vergil-btn-secondary"
                            style={{ height: '24px', fontSize: '11.5px' }}
                            disabled={isRunning || busyAction || selectedTempCandidateIds.length === 0}
                            onClick={() => {
                              setConfirmed(false);
                              setSelectedTempCandidateIds([]);
                            }}
                          >
                            {t('maintenance.temp.clearSelection', { count: selectedTempCandidateIds.length })}
                          </button>
                        </div>
                      </div>
                      <div style={{ maxHeight: '220px', overflow: 'auto', border: '1px solid var(--border-muted)', borderRadius: 'var(--radius-sm)' }}>
                        <table className="vergil-table">
                          <thead>
                            <tr>
                              <th style={{ width: '36px' }}>{t('maintenance.temp.colSelect')}</th>
                              <th>{t('maintenance.temp.colFile')}</th>
                              <th>{t('maintenance.temp.colClass')}</th>
                              <th>{t('maintenance.temp.colModified')}</th>
                              <th>{t('maintenance.temp.colSize')}</th>
                            </tr>
                          </thead>
                          <tbody>
                            {tempPreview.sampleCandidates.map((cand) => {
                              const isChecked = selectedTempCandidateIds.includes(cand.candidateId);
                              return (
                                <tr key={cand.candidateId}>
                                  <td>
                                    <input
                                      type="checkbox"
                                      checked={isChecked}
                                      disabled={isRunning || busyAction}
                                      aria-label={`${t('maintenance.temp.colSelect')} ${cand.relativeName}`}
                                      onChange={() => toggleTempCandidate(cand.candidateId)}
                                    />
                                  </td>
                                  <td className="font-mono" style={{ fontSize: '11.5px', wordBreak: 'break-all' }}>
                                    {cand.relativeName}
                                  </td>
                                  <td style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
                                    {cand.eligibilityClass ?? 'VerifiedTemporaryArtifact'}
                                  </td>
                                  <td className="font-mono" style={{ fontSize: '11px', whiteSpace: 'nowrap', color: 'var(--text-secondary)' }}>
                                    {formatTimestampDateTime(cand.lastWriteUtc, locale)}
                                  </td>
                                  <td className="font-mono" style={{ fontSize: '11.5px', whiteSpace: 'nowrap' }}>
                                    {formatBytesCompact(cand.sizeBytes, unitSystem, locale)}
                                  </td>
                                </tr>
                              );
                            })}
                          </tbody>
                        </table>
                      </div>
                    </div>
                  )}
                </>
              )}

              {selectedOp.operationId === 'cleanup:recycleBin' && recyclePreview && (
                <>
                  <div className="vergil-grid-3">
                    <div className="vergil-subpanel">
                      <div className="vergil-metric-label">{t('maintenance.recycleBin.snapshotSpaceLabel')}</div>
                      <div style={{ fontSize: '18px', fontWeight: 600, marginTop: '4px' }}>
                        {formatBytesCompact(recyclePreview.estimatedRecoverableBytes, unitSystem, locale)}
                      </div>
                    </div>
                    <div className="vergil-subpanel">
                      <div className="vergil-metric-label">{t('maintenance.recycleBin.snapshotItemsLabel')}</div>
                      <div style={{ fontSize: '18px', fontWeight: 600, marginTop: '4px' }}>
                        {formatNumberLocale(recyclePreview.itemCount, 0, locale)}
                      </div>
                    </div>
                    <div className="vergil-subpanel">
                      <div className="vergil-metric-label">{t('activity.colTime')}</div>
                      <div className="font-mono" style={{ fontSize: '12px', marginTop: '6px' }}>
                        {formatTimestampDateTime(recyclePreview.createdAtUtc, locale)}
                      </div>
                    </div>
                  </div>
                  <div className="vergil-notice warning" style={{ fontSize: '12px', display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '10px', flexWrap: 'wrap' }}>
                    <span>{t('maintenance.recycleBin.directPurgeWithheldNotice')}</span>
                    <button
                      type="button"
                      className="vergil-btn vergil-btn-secondary"
                      style={{ height: '26px', fontSize: '11.5px', flexShrink: 0 }}
                      disabled={!hostAvailable || busyAction}
                      onClick={() => void handleOpenNativeRecycleBin()}
                    >
                      {t('maintenance.recycleBin.openNativeButton')}
                    </button>
                  </div>
                </>
              )}

              <div className="vergil-grid-2">
                <div className="vergil-subpanel">
                  <div style={{ fontSize: '12px', fontWeight: 600, marginBottom: '6px' }}>
                    {t('maintenance.reviewScope')}
                  </div>
                  <div style={{ fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.55 }}>
                    {selectedOp.exactCommandOrScope}
                  </div>
                  {selectedOp.operationId === 'cleanup:tempFiles' && tempPreview && tempPreview.scannedRoots.length > 0 && (
                    <div className="font-mono" style={{ fontSize: '11px', color: 'var(--text-muted)', marginTop: '6px' }}>
                      {tempPreview.scannedRoots.join(' · ')}
                    </div>
                  )}
                </div>

                <div className="vergil-subpanel">
                  <div style={{ fontSize: '12px', fontWeight: 600, marginBottom: '6px', display: 'flex', alignItems: 'center', gap: '6px' }}>
                    {selectedOp.requiresElevation && <Lock size={12} color="#D29922" />}
                    <span>{t('maintenance.reviewConsequences')}</span>
                  </div>
                  <div style={{ fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.55 }}>
                    {selectedOp.consequences}
                  </div>
                </div>
              </div>

              <div
                style={{
                  display: 'flex',
                  alignItems: 'center',
                  justifyContent: 'space-between',
                  gap: '12px',
                  flexWrap: 'wrap',
                  paddingTop: '6px',
                  borderTop: '1px solid var(--border-muted)'
                }}
              >
                <label style={{ display: 'flex', alignItems: 'center', gap: '8px', fontSize: '12.5px', cursor: 'pointer' }}>
                  <input
                    type="checkbox"
                    checked={confirmed}
                    disabled={isRunning || busyAction}
                    onChange={(e) => setConfirmed(e.target.checked)}
                  />
                  <span>{t('maintenance.reviewConfirmCheckbox')}</span>
                </label>

                <button
                  type="button"
                  className={
                    selectedOp.delegatesToNativeInterface
                      ? 'vergil-btn vergil-btn-primary'
                      : selectedOp.category === 'Cleanup'
                        ? 'vergil-btn vergil-btn-danger'
                        : 'vergil-btn vergil-btn-primary'
                  }
                  disabled={!canExecuteSelected}
                  onClick={() => void handleExecute()}
                >
                  {selectedOp.delegatesToNativeInterface ? (
                    <Play size={13} />
                  ) : selectedOp.category === 'Cleanup' ? (
                    <Trash2 size={13} />
                  ) : (
                    <Play size={13} />
                  )}
                  <span>
                    {selectedOp.delegatesToNativeInterface
                      ? t('maintenance.recycleBin.openNativeButton')
                      : selectedOp.operationId === 'cleanup:recycleBin'
                        ? t('maintenance.recycleBin.emptyLiveButton')
                        : selectedOp.operationId === 'cleanup:tempFiles'
                          ? t('maintenance.temp.deleteSelectedButton', { count: selectedTempCandidateIds.length })
                          : t('maintenance.action.execute')}
                  </span>
                </button>
              </div>
            </section>
          )}
        </div>
      )}

      {viewTab === 'history' && (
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
            <h3 className="vergil-panel-title">{t('maintenance.recentHistory')}</h3>
            <StatusBadge label={`${recentResults.length}`} tone={recentResults.length > 0 ? 'accent' : 'neutral'} />
          </div>
          <table className="vergil-table">
            <thead>
              <tr>
                <th>{t('common.details')}</th>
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
                  <td colSpan={6} style={{ textAlign: 'center', color: 'var(--text-secondary)', padding: '24px 14px' }}>
                    {t('maintenance.recentHistoryEmpty')}
                  </td>
                </tr>
              ) : (
                recentResults.map((res, idx) => {
                  const rowKey = `${res.operationId}-${res.completedAtUtc}-${idx}`;
                  const expanded = expandedKey === rowKey;
                  return (
                    <Fragment key={rowKey}>
                      <tr style={{ cursor: 'pointer' }} onClick={() => setExpandedKey(expanded ? null : rowKey)}>
                        <td>
                          <div style={{ fontWeight: 600 }}>
                            {localizeMaintenanceOpName(language, res.operationId, res.displayName)}
                          </div>
                          <div style={{ fontSize: '11px', color: 'var(--text-muted)' }}>
                            {res.usedElevation ? t('common.elevated') : t('common.standardUser')}
                            {res.deletionMetricsAvailable !== false && res.deletedBytes > 0
                              ? ` · ${formatBytesCompact(res.deletedBytes, unitSystem, locale)}`
                              : ''}
                          </div>
                        </td>
                        <td>
                          <StatusBadge label={localizeStatus(res.status)} tone={statusTone(res.status)} />
                        </td>
                        <td style={{ maxWidth: '400px', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
                          {localizeRuntimeText(language, res.summary)}
                        </td>
                        <td className="font-mono tabular-nums" style={{ fontSize: '12px', whiteSpace: 'nowrap', color: 'var(--text-secondary)' }}>
                          {formatTimestampDateTime(res.completedAtUtc, locale)}
                        </td>
                        <td className="font-mono tabular-nums" style={{ fontSize: '12px', whiteSpace: 'nowrap' }}>
                          {formatDuration(res.durationMs, locale)}
                        </td>
                        <td>
                          <button
                            type="button"
                            className="vergil-btn vergil-btn-secondary"
                            style={{ minHeight: '26px', fontSize: '11.5px', padding: '0 8px' }}
                            onClick={(e) => {
                              e.stopPropagation();
                              setExpandedKey(expanded ? null : rowKey);
                            }}
                          >
                            {expanded ? <ChevronDown size={13} /> : <ChevronRight size={13} />}
                            <span>{expanded ? t('common.collapse') : t('common.details')}</span>
                          </button>
                        </td>
                      </tr>
                      {expanded && (
                        <tr>
                          <td colSpan={6} style={{ backgroundColor: 'var(--bg-canvas)', padding: '14px 16px' }}>
                            <div style={{ display: 'flex', flexDirection: 'column', gap: '10px' }}>
                              <div style={{ fontSize: '12px', color: 'var(--text-secondary)', display: 'flex', gap: '14px', flexWrap: 'wrap' }}>
                                <span><strong>{t('common.source')}:</strong> {res.dataSource}</span>
                                {res.exitCode !== null && res.exitCode !== undefined && (
                                  <span><strong>{t('common.exitCode')}:</strong> <code className="font-mono">{res.exitCode}</code></span>
                                )}
                                {res.deletionMetricsAvailable === false && (
                                  <span>{t('maintenance.recycleBin.metricsUnavailable')}</span>
                                )}
                              </div>
                              {res.details.length > 0 && (
                                <ul style={{ margin: 0, paddingLeft: '18px', fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.55 }}>
                                  {res.details.map((d, dIdx) => (
                                    <li key={dIdx}>{localizeRuntimeText(language, d)}</li>
                                  ))}
                                </ul>
                              )}
                              {res.rawOutputExcerpt && (
                                <pre
                                  className="font-mono"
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
      )}
    </div>
  );
}
