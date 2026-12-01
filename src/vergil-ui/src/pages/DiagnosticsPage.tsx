import { Fragment, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  Activity,
  BatteryCharging,
  ChevronDown,
  ChevronRight,
  Download,
  ExternalLink,
  HardDrive,
  Lock,
  Monitor,
  Play,
  RefreshCw,
  ShieldCheck,
  Square,
  Wrench
} from 'lucide-react';
import { PageHeader } from '../components/PageHeader';
import { StatusBadge, type BadgeTone } from '../components/StatusBadge';
import { useI18n } from '../i18n/I18nContext';
import {
  localizeDiagnosticCheckDef,
  localizeDiagnosticCheckName,
  localizeDiagnosticFinding,
  localizeRuntimeText
} from '../i18n/domainLocalizer';
import { formatNumberLocale, formatTimestampDateTime } from '../utils/formatters';
import type {
  DiagnosticCheckDefinition,
  DiagnosticCheckResult,
  DiagnosticCheckStatus,
  DiagnosticDomain,
  DiagnosticsStateSnapshot,
  NativeWindowsToolTarget,
  TelemetrySnapshotEnvelope
} from '../types/telemetry';
import {
  cancelDiagnosticsRun,
  exportBatteryReport,
  openNativeWindowsTool,
  requestDiagnosticsState,
  startDiagnosticsRun
} from '../services/hostBridge';

type DiagnosticsViewTab = 'overview' | 'custom' | 'history';

interface DiagnosticsPageProps {
  snapshot: TelemetrySnapshotEnvelope | null;
  hostAvailable: boolean;
  onRunCompleted?: () => void;
  onOpenMaintenanceReview?: (operationId: string) => void;
}

const DOMAIN_ORDER: Array<{ id: DiagnosticDomain; icon: typeof Monitor }> = [
  { id: 'System', icon: Monitor },
  { id: 'Storage', icon: HardDrive },
  { id: 'Integrity', icon: ShieldCheck },
  { id: 'Power', icon: BatteryCharging }
];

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

function formatDuration(ms: number, locale: string): string {
  if (ms < 1000) return `${formatNumberLocale(ms, 0, locale)} ms`;
  const sec = ms / 1000;
  if (sec < 60) return `${formatNumberLocale(sec, 1, locale)} s`;
  const m = Math.floor(sec / 60);
  const rem = Math.round(sec % 60);
  return `${m}m ${rem}s`;
}

function computeDomainSummary(
  domain: DiagnosticDomain,
  catalog: DiagnosticCheckDefinition[],
  latestByCheckId: Record<string, DiagnosticCheckResult>,
  activeCheckId?: string | null
): { status: DiagnosticCheckStatus; lastRunIso: string | null; completedCount: number; totalCount: number; latestSummary: string | null } {
  const defs = catalog.filter((d) => d.domain === domain);
  const results = defs
    .map((d) => latestByCheckId[d.checkId])
    .filter((r): r is DiagnosticCheckResult => Boolean(r));

  if (activeCheckId && defs.some((d) => d.checkId === activeCheckId)) {
    return { status: 'Running', lastRunIso: null, completedCount: results.length, totalCount: defs.length, latestSummary: null };
  }

  if (results.length === 0) {
    return { status: 'NotRun', lastRunIso: null, completedCount: 0, totalCount: defs.length, latestSummary: null };
  }

  const newest = results.reduce((a, b) =>
    new Date(a.completedAtUtc).getTime() >= new Date(b.completedAtUtc).getTime() ? a : b
  );

  if (results.some((r) => r.status === 'Failed')) {
    return { status: 'Failed', lastRunIso: newest.completedAtUtc, completedCount: results.length, totalCount: defs.length, latestSummary: newest.summary };
  }
  if (results.some((r) => r.status === 'FindingsDetected')) {
    return { status: 'FindingsDetected', lastRunIso: newest.completedAtUtc, completedCount: results.length, totalCount: defs.length, latestSummary: newest.summary };
  }
  if (results.some((r) => r.status === 'Inconclusive')) {
    return { status: 'Inconclusive', lastRunIso: newest.completedAtUtc, completedCount: results.length, totalCount: defs.length, latestSummary: newest.summary };
  }
  if (results.every((r) => r.status === 'Unavailable' || r.status === 'Cancelled')) {
    return { status: newest.status, lastRunIso: newest.completedAtUtc, completedCount: results.length, totalCount: defs.length, latestSummary: newest.summary };
  }
  return { status: 'Passed', lastRunIso: newest.completedAtUtc, completedCount: results.length, totalCount: defs.length, latestSummary: newest.summary };
}

function extractVolumeFromResult(res: DiagnosticCheckResult, fallbackVolume: string): string {
  const fromSource = /chkdsk\.exe\s+([A-Za-z]:)/i.exec(res.dataSource);
  if (fromSource?.[1]) return fromSource[1].toUpperCase();
  const fromSummary = /\b([A-Za-z]:)(?:\s|$|\.)/.exec(res.summary);
  if (fromSummary?.[1]) return fromSummary[1].toUpperCase();
  return fallbackVolume;
}

export function DiagnosticsPage({
  snapshot,
  hostAvailable,
  onRunCompleted,
  onOpenMaintenanceReview
}: DiagnosticsPageProps) {
  const { t, language, locale } = useI18n();
  const [viewTab, setViewTab] = useState<DiagnosticsViewTab>('overview');
  const [diagState, setDiagState] = useState<DiagnosticsStateSnapshot | null>(null);
  const [selectedIds, setSelectedIds] = useState<string[]>([]);
  const [domainFilter, setDomainFilter] = useState<'All' | DiagnosticDomain>('All');
  const [selectedVolume, setSelectedVolume] = useState<string>('C:');
  const [actionBanner, setActionBanner] = useState<{ text: string; tone: BadgeTone } | null>(null);
  const [busyAction, setBusyAction] = useState(false);
  const [expandedKey, setExpandedKey] = useState<string | null>(null);

  const wasRunningRef = useRef(false);

  const localizeStatus = (status: DiagnosticCheckStatus): string =>
    t(`diagnostics.status.${status}` as Parameters<typeof t>[0]);

  const localizeDomain = (domain: DiagnosticDomain): string =>
    t(`diagnostics.domain.${domain}` as Parameters<typeof t>[0]);

  const localizeDomainDesc = (domain: DiagnosticDomain): string =>
    t(`diagnostics.domain.${domain}.desc` as Parameters<typeof t>[0]);

  const localizeFindingSeverity = (severity: string): string => {
    const norm = severity.toLowerCase();
    if (norm === 'warning') return t('diagnostics.findingSev.Warning');
    if (norm === 'error') return t('diagnostics.findingSev.Error');
    return t('diagnostics.findingSev.Info');
  };

  const handleOpenNativeTool = async (target: NativeWindowsToolTarget, volumeLetter?: string) => {
    if (!hostAvailable || busyAction) return;
    setBusyAction(true);
    try {
      const resp = await openNativeWindowsTool(target, volumeLetter);
      const msg = localizeRuntimeText(language, resp.message);
      const followUp = resp.followUpInstructions ? ` ${localizeRuntimeText(language, resp.followUpInstructions)}` : '';
      setActionBanner({
        text: `${msg}${followUp}`,
        tone: resp.opened ? (resp.usedFallback ? 'accent' : 'normal') : 'warning'
      });
    } finally {
      setBusyAction(false);
    }
  };

  const availableVolumes = useMemo(() => {
    const vols = snapshot?.storage.logicalVolumes ?? [];
    if (vols.length === 0) {
      return [{ driveLetter: 'C:', label: t('diagnostics.volume.systemDefault'), fileSystem: 'NTFS' }];
    }
    return vols.map((v) => ({
      driveLetter: v.driveLetter.endsWith(':') ? v.driveLetter : `${v.driveLetter}:`,
      label: v.label || t('diagnostics.volume.localDefault'),
      fileSystem: v.fileSystem || t('common.unknown')
    }));
  }, [snapshot, t]);

  useEffect(() => {
    if (availableVolumes.length > 0 && !availableVolumes.some((v) => v.driveLetter === selectedVolume)) {
      setSelectedVolume(availableVolumes[0].driveLetter);
    }
  }, [availableVolumes, selectedVolume]);

  const refreshState = useCallback(async () => {
    if (!hostAvailable) return;
    const next = await requestDiagnosticsState();
    if (next) {
      setDiagState(next);
      if (wasRunningRef.current && !next.progress.isRunning) {
        onRunCompleted?.();
      }
      wasRunningRef.current = next.progress.isRunning;
    }
  }, [hostAvailable, onRunCompleted]);

  useEffect(() => {
    void refreshState();
  }, [refreshState]);

  const isRunning = diagState?.progress.isRunning ?? false;
  useEffect(() => {
    if (!hostAvailable || !isRunning) return;
    const id = window.setInterval(() => {
      void refreshState();
    }, 1000);
    return () => window.clearInterval(id);
  }, [hostAvailable, isRunning, refreshState]);

  const catalog = diagState?.catalog ?? [];
  const latestByCheckId = diagState?.latestByCheckId ?? {};
  const recentResults = diagState?.recentResults ?? [];
  const progress = diagState?.progress;

  const standardCheckIds = useMemo(
    () => catalog.filter((c) => !c.requiresElevation && c.checkId !== 'power:batteryReport').map((c) => c.checkId),
    [catalog]
  );

  const visibleCatalog = useMemo(
    () => (domainFilter === 'All' ? catalog : catalog.filter((c) => c.domain === domainFilter)),
    [catalog, domainFilter]
  );

  const hasBatteryReport = Boolean(
    latestByCheckId['power:batteryReport'] &&
      (latestByCheckId['power:batteryReport'].status === 'Passed' ||
        latestByCheckId['power:batteryReport'].status === 'FindingsDetected')
  );

  const toggleCheck = (checkId: string) => {
    if (isRunning) return;
    setSelectedIds((prev) =>
      prev.includes(checkId) ? prev.filter((id) => id !== checkId) : [...prev, checkId]
    );
  };

  const runChecks = async (idsToRun: string[]) => {
    if (!hostAvailable || idsToRun.length === 0 || isRunning) return;
    setBusyAction(true);
    setActionBanner(null);
    try {
      const resp = await startDiagnosticsRun(idsToRun, selectedVolume);
      if (resp.started) {
        wasRunningRef.current = true;
        setActionBanner({ text: localizeRuntimeText(language, resp.message), tone: 'accent' });
        await refreshState();
      } else {
        setActionBanner({ text: localizeRuntimeText(language, resp.message), tone: 'warning' });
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
          text: localizeRuntimeText(language, resp.message),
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
        text: localizeRuntimeText(language, resp.message),
        tone: resp.exported ? 'normal' : resp.canceled ? 'neutral' : 'warning'
      });
    } finally {
      setBusyAction(false);
    }
  };

  const tabs: Array<{ id: DiagnosticsViewTab; label: string }> = [
    { id: 'overview', label: t('diagnostics.tab.overview') },
    { id: 'custom', label: t('diagnostics.tab.custom') },
    { id: 'history', label: `${t('diagnostics.tab.history')} (${recentResults.length})` }
  ];

  return (
    <div className="vergil-page">
      <PageHeader
        title={t('diagnostics.title')}
        subtitle={t('diagnostics.subtitle')}
        rightSlot={
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
            <StatusBadge
              label={isRunning ? t('diagnostics.badge.running') : t('diagnostics.badge.readonly')}
              tone={isRunning ? 'accent' : 'normal'}
            />
            {hasBatteryReport && (
              <button
                type="button"
                className="vergil-btn vergil-btn-secondary"
                disabled={!hostAvailable || busyAction}
                onClick={() => void handleExportBatteryReport()}
              >
                <Download size={13} />
                <span>{t('diagnostics.exportBatteryReport')}</span>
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

      {/* Active Execution Progress Banner (Visible across all 3 views) */}
      {(isRunning || actionBanner) && (
        <section className="vergil-panel" style={{ display: 'flex', flexDirection: 'column', gap: '10px' }}>
          {isRunning && progress && (
            <div
              className="vergil-subpanel"
              style={{ borderColor: 'var(--accent-primary)', backgroundColor: 'rgba(88, 166, 255, 0.08)', display: 'flex', flexDirection: 'column', gap: '8px' }}
            >
              <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '10px', flexWrap: 'wrap' }}>
                <div style={{ display: 'flex', alignItems: 'center', gap: '8px', fontWeight: 600, fontSize: '13px' }}>
                  <Activity size={15} color="#58A6FF" />
                  <span>
                    {progress.activeCheckName
                      ? localizeDiagnosticCheckName(language, progress.activeCheckId, progress.activeCheckName)
                      : t('diagnostics.badge.running')}
                  </span>
                </div>
                <div style={{ display: 'flex', alignItems: 'center', gap: '10px' }}>
                  <span className="font-mono tabular-nums" style={{ fontSize: '12px', color: 'var(--accent-primary)' }}>
                    {progress.completedCount}/{progress.totalCount}
                  </span>
                  <button
                    type="button"
                    className="vergil-btn vergil-btn-secondary"
                    style={{ minHeight: '26px', fontSize: '11.5px' }}
                    disabled={busyAction || progress.cancellationRequested}
                    onClick={() => void handleCancelRun()}
                  >
                    <Square size={11} />
                    <span>{t('diagnostics.cancelRun')}</span>
                  </button>
                </div>
              </div>
              {progress.statusMessage && (
                <div style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
                  {localizeRuntimeText(language, progress.statusMessage)}
                </div>
              )}
              <div className="vergil-progress-track" style={{ marginTop: 0 }}>
                <div
                  className="vergil-progress-fill"
                  style={{
                    width: `${progress.totalCount > 0 ? Math.max(8, Math.round((progress.completedCount / progress.totalCount) * 100)) : 25}%`
                  }}
                />
              </div>
              {progress.activeCheckIsServicing && (
                <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
                  {t('diagnostics.servicingCancelNote')}
                </div>
              )}
            </div>
          )}

          {actionBanner && (
            <div className={`vergil-notice ${actionBanner.tone === 'warning' ? 'warning' : ''}`} role="status">
              <span>{actionBanner.text}</span>
              <StatusBadge label={t('common.status')} tone={actionBanner.tone} />
            </div>
          )}
        </section>
      )}

      {/* Three Clear Views: Overview | Custom Checks | History */}
      <div className="vergil-tabs" role="tablist" aria-label={t('diagnostics.title')}>
        {tabs.map((tab) => (
          <button
            key={tab.id}
            type="button"
            role="tab"
            aria-selected={viewTab === tab.id}
            className={`vergil-tab ${viewTab === tab.id ? 'active' : ''}`}
            onClick={() => setViewTab(tab.id)}
          >
            {tab.label}
          </button>
        ))}
      </div>

      {/* VIEW 1: OVERVIEW */}
      {viewTab === 'overview' && (
        <div style={{ display: 'flex', flexDirection: 'column', gap: '16px' }}>
          <section
            className="vergil-panel"
            style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '16px', flexWrap: 'wrap' }}
          >
            <div style={{ maxWidth: '760px' }}>
              <div style={{ display: 'flex', alignItems: 'center', gap: '8px', marginBottom: '4px' }}>
                <Activity size={16} color="#58A6FF" />
                <h2 className="vergil-panel-title">{t('diagnostics.quickStandardTitle')}</h2>
                <StatusBadge label={t('common.standardUser')} tone="normal" />
              </div>
              <p style={{ margin: 0, fontSize: '12.5px', color: 'var(--text-secondary)', lineHeight: 1.5 }}>
                {t('diagnostics.quickStandardDesc')}
              </p>
            </div>
            <button
              type="button"
              className="vergil-btn vergil-btn-primary"
              disabled={!hostAvailable || isRunning || busyAction || standardCheckIds.length === 0}
              onClick={() => void runChecks(standardCheckIds)}
            >
              <Play size={13} />
              <span>{t('diagnostics.quickStandardBtn')}</span>
            </button>
          </section>

          <section className="vergil-grid-2">
            {DOMAIN_ORDER.map(({ id, icon: Icon }) => {
              const summary = computeDomainSummary(id, catalog, latestByCheckId, progress?.activeCheckId);
              return (
                <div key={id} className="vergil-panel" style={{ display: 'flex', flexDirection: 'column', justifyContent: 'space-between', gap: '12px' }}>
                  <div>
                    <div className="vergil-panel-header" style={{ marginBottom: '8px' }}>
                      <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                        <Icon size={16} color="#58A6FF" />
                        <h3 className="vergil-panel-title">{localizeDomain(id)}</h3>
                      </div>
                      <StatusBadge label={localizeStatus(summary.status)} tone={statusTone(summary.status)} />
                    </div>
                    <p style={{ margin: '0 0 10px', fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.5 }}>
                      {localizeDomainDesc(id)}
                    </p>
                    {summary.latestSummary && (
                      <div className="vergil-subpanel" style={{ fontSize: '12px', color: 'var(--text-primary)', lineHeight: 1.45 }}>
                        {localizeRuntimeText(language, summary.latestSummary)}
                      </div>
                    )}
                  </div>

                  <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '8px', flexWrap: 'wrap' }}>
                    <span className="font-mono" style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>
                      {t('diagnostics.checksCount', { done: summary.completedCount, total: summary.totalCount })}
                      {summary.lastRunIso ? ` · ${formatTimestampDateTime(summary.lastRunIso, locale)}` : ''}
                    </span>
                    <button
                      type="button"
                      className="vergil-btn vergil-btn-secondary"
                      onClick={() => {
                        setDomainFilter(id);
                        setViewTab('custom');
                      }}
                    >
                      {t('diagnostics.openCustomForDomain')}
                    </button>
                  </div>
                </div>
              );
            })}
          </section>
        </div>
      )}

      {/* VIEW 2: CUSTOM CHECKS */}
      {viewTab === 'custom' && (
        <div style={{ display: 'flex', flexDirection: 'column', gap: '14px' }}>
          <section
            className="vergil-panel"
            style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap', padding: '12px 14px' }}
          >
            <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
              <button
                type="button"
                className={`vergil-tab ${domainFilter === 'All' ? 'active' : ''}`}
                onClick={() => setDomainFilter('All')}
              >
                {t('common.all')} ({catalog.length})
              </button>
              {DOMAIN_ORDER.map(({ id }) => (
                <button
                  key={id}
                  type="button"
                  className={`vergil-tab ${domainFilter === id ? 'active' : ''}`}
                  onClick={() => setDomainFilter(id)}
                >
                  {localizeDomain(id)}
                </button>
              ))}
            </div>

            <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
              <label style={{ display: 'inline-flex', alignItems: 'center', gap: '6px', fontSize: '12px', color: 'var(--text-secondary)' }}>
                <span>{t('diagnostics.volumeLabel')}:</span>
                <select
                  className="vergil-select"
                  value={selectedVolume}
                  disabled={isRunning}
                  onChange={(e) => setSelectedVolume(e.target.value)}
                >
                  {availableVolumes.map((v) => (
                    <option key={v.driveLetter} value={v.driveLetter}>
                      {v.driveLetter} ({v.label} · {v.fileSystem})
                    </option>
                  ))}
                </select>
              </label>
              <button
                type="button"
                className="vergil-btn vergil-btn-secondary"
                disabled={isRunning || standardCheckIds.length === 0}
                onClick={() => setSelectedIds(standardCheckIds)}
              >
                {t('diagnostics.selectAllStandard')}
              </button>
              <button
                type="button"
                className="vergil-btn vergil-btn-secondary"
                disabled={isRunning || selectedIds.length === 0}
                onClick={() => setSelectedIds([])}
              >
                {t('diagnostics.clearSelection')}
              </button>
            </div>
          </section>

          <section className="vergil-table-wrap">
            <table className="vergil-table">
              <thead>
                <tr>
                  <th style={{ width: '40px' }}>{t('security.winget.colSelect')}</th>
                  <th>{t('diagnostics.filterDomain')}</th>
                  <th>{t('common.details')}</th>
                  <th>{t('common.status')}</th>
                  <th>{t('diagnostics.latestSummary')}</th>
                </tr>
              </thead>
              <tbody>
                {visibleCatalog.map((rawDef) => {
                  const def = localizeDiagnosticCheckDef(language, rawDef);
                  const checked = selectedIds.includes(def.checkId);
                  const latest = latestByCheckId[def.checkId];
                  const isActiveNow = isRunning && progress?.activeCheckId === def.checkId;
                  const effectiveStatus: DiagnosticCheckStatus = isActiveNow
                    ? 'Running'
                    : latest?.status ?? 'NotRun';

                  return (
                    <tr
                      key={def.checkId}
                      className={checked ? 'vergil-row-selected' : undefined}
                      style={{ cursor: isRunning ? 'default' : 'pointer' }}
                      onClick={() => toggleCheck(def.checkId)}
                    >
                      <td onClick={(e) => e.stopPropagation()}>
                        <input
                          type="checkbox"
                          checked={checked}
                          disabled={isRunning}
                          aria-label={def.displayName}
                          onChange={() => toggleCheck(def.checkId)}
                        />
                      </td>
                      <td>
                        <StatusBadge label={localizeDomain(def.domain)} tone="neutral" />
                      </td>
                      <td>
                        <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
                          <span style={{ fontWeight: 600 }}>{def.displayName}</span>
                          {def.requiresElevation ? (
                            <StatusBadge label={t('common.adminRequired')} tone="warning" />
                          ) : (
                            <StatusBadge label={t('common.standardUser')} tone="normal" />
                          )}
                          {def.requiresElevation && <Lock size={12} color="#D29922" aria-hidden="true" />}
                        </div>
                        <div style={{ fontSize: '12px', color: 'var(--text-secondary)', marginTop: '3px' }}>
                          {def.description}
                        </div>
                      </td>
                      <td>
                        <StatusBadge label={localizeStatus(effectiveStatus)} tone={statusTone(effectiveStatus)} />
                      </td>
                      <td style={{ maxWidth: '340px', fontSize: '12px', color: 'var(--text-secondary)' }}>
                        {latest ? (
                          <div>
                            <div>{localizeRuntimeText(language, latest.summary)}</div>
                            <div className="font-mono" style={{ fontSize: '11px', color: 'var(--text-muted)', marginTop: '2px' }}>
                              {formatTimestampDateTime(latest.completedAtUtc, locale)} · {formatDuration(latest.durationMs, locale)}
                            </div>
                          </div>
                        ) : (
                          '—'
                        )}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </section>

          {/* Sticky Accessible Execution Bar (no scrolling back to top!) */}
          <div className="vergil-sticky-bar">
            <div style={{ fontSize: '12.5px', color: 'var(--text-secondary)' }}>
              {selectedIds.length > 0
                ? t('diagnostics.selectionBar', { count: selectedIds.length })
                : t('diagnostics.selectionNone')}
            </div>
            <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
              {isRunning ? (
                <button
                  type="button"
                  className="vergil-btn vergil-btn-secondary"
                  disabled={busyAction || progress?.cancellationRequested}
                  onClick={() => void handleCancelRun()}
                >
                  <Square size={12} />
                  <span>{t('diagnostics.cancelRun')}</span>
                </button>
              ) : (
                <button
                  type="button"
                  className="vergil-btn vergil-btn-primary"
                  disabled={!hostAvailable || selectedIds.length === 0 || busyAction}
                  onClick={() => void runChecks(selectedIds)}
                >
                  <Play size={13} />
                  <span>{t('diagnostics.runSelected', { count: selectedIds.length })}</span>
                </button>
              )}
            </div>
          </div>
        </div>
      )}

      {/* VIEW 3: HISTORY */}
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
            <h3 className="vergil-panel-title">{t('diagnostics.recentHistory')}</h3>
            <StatusBadge label={`${recentResults.length}`} tone={recentResults.length > 0 ? 'accent' : 'neutral'} />
          </div>
          <table className="vergil-table">
            <thead>
              <tr>
                <th>{t('diagnostics.filterDomain')}</th>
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
                    {t('diagnostics.recentHistoryEmpty')}
                  </td>
                </tr>
              ) : (
                recentResults.map((res, idx) => {
                  const rowKey = `${res.runGroupId}-${res.checkId}-${idx}`;
                  const expanded = expandedKey === rowKey;
                  const localizedCheckTitle = localizeDiagnosticCheckName(language, res.checkId, res.displayName);
                  const localizedSummary = localizeRuntimeText(language, res.summary);
                  const chkdskVolume = extractVolumeFromResult(res, selectedVolume);

                  // Determine manual follow-up navigation actions (NEVER auto-executes repairs or maintenance)
                  const maintenanceReviewTarget =
                    res.checkId === 'integrity:sfcVerifyOnly' && res.status === 'FindingsDetected'
                      ? 'maint:sfcScanNow'
                      : (res.checkId === 'integrity:dismCheckHealth' || res.checkId === 'integrity:dismScanHealth') &&
                          res.status === 'FindingsDetected'
                        ? 'maint:dismRestoreHealth'
                        : res.checkId === 'integrity:dismAnalyzeStore' && res.status === 'FindingsDetected'
                          ? 'maint:dismComponentCleanup'
                          : null;

                  const showVolumePropsAction =
                    res.checkId === 'storage:chkdskReadOnly' ||
                    (res.checkId === 'storage:capacityAndFs' && res.status === 'FindingsDetected');
                  const showEventViewerAction =
                    res.checkId === 'system:eventErrors' || res.checkId === 'power:powerEvents';
                  const showTaskManagerAction = res.checkId === 'system:startupApps';
                  const showWindowsUpdateAction =
                    res.checkId === 'system:pendingRestart' && res.status === 'FindingsDetected';

                  const hasFollowUpActions = Boolean(
                    maintenanceReviewTarget ||
                      showVolumePropsAction ||
                      showEventViewerAction ||
                      showTaskManagerAction ||
                      showWindowsUpdateAction
                  );

                  return (
                    <Fragment key={rowKey}>
                      <tr style={{ cursor: 'pointer' }} onClick={() => setExpandedKey(expanded ? null : rowKey)}>
                        <td>
                          <div style={{ fontWeight: 600 }}>{localizedCheckTitle}</div>
                          <div style={{ fontSize: '11px', color: 'var(--text-muted)' }}>
                            {localizeDomain(res.domain)} · {res.usedElevation ? t('common.elevated') : t('common.standardUser')}
                          </div>
                        </td>
                        <td>
                          <StatusBadge label={localizeStatus(res.status)} tone={statusTone(res.status)} />
                        </td>
                        <td style={{ maxWidth: '420px', fontSize: '12.5px', color: 'var(--text-secondary)' }}>
                          {localizedSummary}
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
                              </div>

                              {hasFollowUpActions && (
                                <div className="vergil-subpanel" style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '10px', flexWrap: 'wrap', padding: '8px 10px' }}>
                                  <span style={{ fontSize: '11.5px', fontWeight: 600, color: 'var(--text-secondary)' }}>
                                    {t('diagnostics.action.followUpLabel')}
                                  </span>
                                  <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
                                    {showVolumePropsAction && (
                                      <button
                                        type="button"
                                        className="vergil-btn vergil-btn-secondary"
                                        style={{ minHeight: '28px', fontSize: '12px' }}
                                        disabled={!hostAvailable || busyAction}
                                        onClick={() => void handleOpenNativeTool('volumeProperties', chkdskVolume)}
                                      >
                                        <ExternalLink size={12} />
                                        <span>{t('diagnostics.action.openVolumeProps', { volume: chkdskVolume })}</span>
                                      </button>
                                    )}
                                    {maintenanceReviewTarget && onOpenMaintenanceReview && (
                                      <button
                                        type="button"
                                        className="vergil-btn vergil-btn-secondary"
                                        style={{ minHeight: '28px', fontSize: '12px' }}
                                        onClick={() => onOpenMaintenanceReview(maintenanceReviewTarget)}
                                      >
                                        <Wrench size={12} />
                                        <span>{t('diagnostics.action.reviewInMaintenance')}</span>
                                      </button>
                                    )}
                                    {showEventViewerAction && (
                                      <button
                                        type="button"
                                        className="vergil-btn vergil-btn-secondary"
                                        style={{ minHeight: '28px', fontSize: '12px' }}
                                        disabled={!hostAvailable || busyAction}
                                        onClick={() => void handleOpenNativeTool('eventViewer')}
                                      >
                                        <ExternalLink size={12} />
                                        <span>{t('diagnostics.action.openEventViewer')}</span>
                                      </button>
                                    )}
                                    {showTaskManagerAction && (
                                      <button
                                        type="button"
                                        className="vergil-btn vergil-btn-secondary"
                                        style={{ minHeight: '28px', fontSize: '12px' }}
                                        disabled={!hostAvailable || busyAction}
                                        onClick={() => void handleOpenNativeTool('taskManagerStartup')}
                                      >
                                        <ExternalLink size={12} />
                                        <span>{t('diagnostics.action.openTaskManagerStartup')}</span>
                                      </button>
                                    )}
                                    {showWindowsUpdateAction && (
                                      <button
                                        type="button"
                                        className="vergil-btn vergil-btn-secondary"
                                        style={{ minHeight: '28px', fontSize: '12px' }}
                                        disabled={!hostAvailable || busyAction}
                                        onClick={() => void handleOpenNativeTool('windowsUpdate')}
                                      >
                                        <ExternalLink size={12} />
                                        <span>{t('diagnostics.action.openWindowsUpdate')}</span>
                                      </button>
                                    )}
                                  </div>
                                </div>
                              )}

                              {res.findings.length > 0 && (
                                <div>
                                  <div style={{ fontSize: '12px', fontWeight: 600, marginBottom: '6px' }}>
                                    {t('diagnostics.findingsTitle')}
                                  </div>
                                  <div style={{ display: 'flex', flexDirection: 'column', gap: '6px' }}>
                                    {res.findings.map((rawF, fIdx) => {
                                      const f = localizeDiagnosticFinding(language, rawF);
                                      return (
                                        <div key={fIdx} className="vergil-subpanel" style={{ padding: '8px 10px' }}>
                                          <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
                                            <StatusBadge label={localizeFindingSeverity(f.severity)} tone={findingSeverityTone(f.severity)} />
                                            <span style={{ fontWeight: 600, fontSize: '12.5px' }}>{f.title}</span>
                                          </div>
                                          <div style={{ fontSize: '12px', color: 'var(--text-secondary)', marginTop: '4px' }}>
                                            {f.detail}
                                          </div>
                                          {f.recommendation && (
                                            <div style={{ fontSize: '11.5px', color: 'var(--accent-primary)', marginTop: '4px' }}>
                                              {f.recommendation}
                                            </div>
                                          )}
                                        </div>
                                      );
                                    })}
                                  </div>
                                </div>
                              )}

                              {res.rawOutputExcerpt && (
                                <div>
                                  <div style={{ fontSize: '12px', fontWeight: 600, marginBottom: '6px' }}>
                                    {t('diagnostics.rawOutput')}
                                  </div>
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
      )}
    </div>
  );
}
