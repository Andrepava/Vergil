import { useCallback, useEffect, useState } from 'react';
import { ChevronDown, ChevronRight, Download, RefreshCw, Search } from 'lucide-react';
import type { ActivityEventRecord, ActivityLogPageResult } from '../types/telemetry';
import { exportActivityEvents, requestActivityEvents } from '../services/hostBridge';
import { PageHeader } from '../components/PageHeader';
import { StatusBadge, type BadgeTone } from '../components/StatusBadge';
import { useI18n } from '../i18n/I18nContext';
import { localizeActivityCategory, localizeActivityEvent } from '../i18n/eventLocalizer';
import { formatNumberLocale, formatTimestampDateTime } from '../utils/formatters';

interface ActivityPageProps {
  hostAvailable: boolean;
}

const PAGE_SIZE = 25;

function severityTone(sev: ActivityEventRecord['severity']): BadgeTone {
  if (sev === 'Critical' || sev === 'Warning') return 'warning';
  return 'accent';
}

function resultTone(res: ActivityEventRecord['result']): BadgeTone {
  if (res === 'Success') return 'normal';
  if (res === 'Failed' || res === 'Denied' || res === 'Warning') return 'warning';
  return 'neutral';
}

export function ActivityPage({ hostAvailable }: ActivityPageProps) {
  const { t, language, locale } = useI18n();
  const [keyword, setKeyword] = useState('');
  const [category, setCategory] = useState('all');
  const [severity, setSeverity] = useState('all');
  const [range, setRange] = useState('7d');
  const [page, setPage] = useState(1);

  const [data, setData] = useState<ActivityLogPageResult | null>(null);
  const [loading, setLoading] = useState(false);
  const [expandedId, setExpandedId] = useState<number | null>(null);
  const [exportBusy, setExportBusy] = useState(false);
  const [exportNotice, setExportNotice] = useState<{ text: string; isError?: boolean } | null>(null);

  const loadEvents = useCallback(async () => {
    if (!hostAvailable) return;
    setLoading(true);
    try {
      const result = await requestActivityEvents({
        keyword,
        category,
        severity,
        range,
        page,
        pageSize: PAGE_SIZE
      });
      if (result) {
        setData(result);
      }
    } finally {
      setLoading(false);
    }
  }, [hostAvailable, keyword, category, severity, range, page]);

  useEffect(() => {
    const timer = window.setTimeout(() => {
      void loadEvents();
    }, 150);
    return () => window.clearTimeout(timer);
  }, [loadEvents]);

  const resetFilters = () => {
    setKeyword('');
    setCategory('all');
    setSeverity('all');
    setRange('7d');
    setPage(1);
    setExportNotice(null);
  };

  const handleExport = async (format: 'csv' | 'txt' | 'html') => {
    if (!hostAvailable || exportBusy) return;
    setExportBusy(true);
    setExportNotice(null);
    try {
      const res = await exportActivityEvents(format, { keyword, category, severity, range });
      if (!res) {
        setExportNotice({ text: t('activity.exportHostError', { format: format.toUpperCase() }), isError: true });
      } else if (res.canceled) {
        setExportNotice({ text: t('activity.exportCanceled') });
      } else if (res.exported) {
        setExportNotice({ text: res.message, isError: Boolean(res.isTruncated) });
        void loadEvents();
      } else {
        setExportNotice({ text: res.message, isError: true });
      }
    } finally {
      setExportBusy(false);
    }
  };

  const items = data?.items ?? [];
  const totalCount = data?.totalCount ?? 0;
  const currentPage = data?.page ?? page;
  const totalPages = data?.totalPages ?? 1;

  return (
    <>
      <PageHeader
        title={t('activity.title')}
        subtitle={t('activity.subtitle')}
        rightSlot={
          <div style={{ display: 'flex', alignItems: 'center', gap: '6px', flexWrap: 'wrap' }}>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              disabled={!hostAvailable || loading}
              onClick={() => void loadEvents()}
              title={t('common.refresh')}
            >
              <RefreshCw size={13} />
              <span>{t('common.refresh')}</span>
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              disabled={!hostAvailable || exportBusy}
              onClick={() => void handleExport('csv')}
            >
              <Download size={13} />
              <span>CSV</span>
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              disabled={!hostAvailable || exportBusy}
              onClick={() => void handleExport('txt')}
            >
              <Download size={13} />
              <span>TXT</span>
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              disabled={!hostAvailable || exportBusy}
              onClick={() => void handleExport('html')}
            >
              <Download size={13} />
              <span>HTML</span>
            </button>
          </div>
        }
      />

      {exportNotice && (
        <div className={`vergil-notice ${exportNotice.isError ? 'warning' : ''}`} role="status">
          <span>{exportNotice.text}</span>
        </div>
      )}

      {/* Filter Bar */}
      <section
        className="vergil-panel"
        style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', justifyContent: 'space-between', gap: '10px', padding: '12px 14px' }}
      >
        <div style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: '8px', flex: 1 }}>
          <div style={{ position: 'relative', minWidth: '220px', flex: 1 }}>
            <Search
              size={14}
              color="#8B949E"
              style={{ position: 'absolute', left: '10px', top: '9px', pointerEvents: 'none' }}
              aria-hidden="true"
            />
            <input
              type="text"
              className="vergil-input"
              style={{ width: '100%', paddingLeft: '30px' }}
              placeholder={t('activity.searchPlaceholder')}
              value={keyword}
              onChange={(e) => {
                setKeyword(e.target.value);
                setPage(1);
              }}
            />
          </div>

          <select
            className="vergil-select"
            aria-label={t('activity.colCategory')}
            value={category}
            onChange={(e) => {
              setCategory(e.target.value);
              setPage(1);
            }}
          >
            <option value="all">{t('activity.categoryAll')}</option>
            <option value="system">{t('activity.cat.system')}</option>
            <option value="monitoring">{t('activity.cat.monitoring')}</option>
            <option value="security">{t('activity.cat.security')}</option>
            <option value="diagnostics">{t('activity.cat.diagnostics')}</option>
            <option value="maintenance">{t('activity.cat.maintenance')}</option>
            <option value="persistence">{t('activity.cat.persistence')}</option>
          </select>

          <select
            className="vergil-select"
            aria-label={t('activity.colSeverity')}
            value={severity}
            onChange={(e) => {
              setSeverity(e.target.value);
              setPage(1);
            }}
          >
            <option value="all">{t('activity.severityAll')}</option>
            <option value="info">{t('sev.Info')}</option>
            <option value="warning">{t('sev.Warning')}</option>
            <option value="critical">{t('sev.Critical')}</option>
          </select>

          <select
            className="vergil-select"
            aria-label={t('activity.colTime')}
            value={range}
            onChange={(e) => {
              setRange(e.target.value);
              setPage(1);
            }}
          >
            <option value="24h">{t('activity.range.24h')}</option>
            <option value="7d">{t('activity.range.7d')}</option>
            <option value="90d">{t('activity.range.90d')}</option>
            <option value="all">{t('activity.range.all')}</option>
          </select>
        </div>

        <div style={{ display: 'flex', alignItems: 'center', gap: '10px' }}>
          <span className="tabular-nums" style={{ fontSize: '12px', color: 'var(--text-secondary)' }}>
            {t('activity.totalEvents', { count: formatNumberLocale(totalCount, 0, locale) })}
          </span>
          <button
            type="button"
            className="vergil-btn vergil-btn-secondary"
            style={{ height: '28px', fontSize: '12px' }}
            onClick={resetFilters}
          >
            {t('activity.resetFilters')}
          </button>
        </div>
      </section>

      {/* Chronological Activity Table */}
      <section className="vergil-table-wrap">
        <table className="vergil-table">
          <thead>
            <tr>
              <th>{t('activity.colTime')}</th>
              <th>{t('activity.colCategory')}</th>
              <th>{t('activity.colEvent')}</th>
              <th>{t('activity.colSeverity')}</th>
              <th>{t('activity.colResult')}</th>
              <th>{t('common.details')}</th>
            </tr>
          </thead>
          <tbody>
            {!hostAvailable ? (
              <tr>
                <td colSpan={6} style={{ textAlign: 'center', color: 'var(--text-secondary)', padding: '32px 14px' }}>
                  {t('dashboard.noHostActivity')}
                </td>
              </tr>
            ) : items.length === 0 ? (
              <tr>
                <td colSpan={6} style={{ textAlign: 'center', color: 'var(--text-secondary)', padding: '32px 14px' }}>
                  {loading ? t('common.loading') : t('activity.noEvents')}
                </td>
              </tr>
            ) : (
              items.map((ev) => {
                const isExpanded = expandedId === ev.id;
                const localized = localizeActivityEvent(language, ev);
                const sevKey = `sev.${ev.severity}` as Parameters<typeof t>[0];
                const resKey = `res.${ev.result}` as Parameters<typeof t>[0];
                return (
                  <tr key={ev.id}>
                    <td className="font-mono tabular-nums" style={{ whiteSpace: 'nowrap', fontSize: '12px', color: 'var(--text-secondary)' }}>
                      {formatTimestampDateTime(ev.timestampUtc, locale)}
                    </td>
                    <td>
                      <StatusBadge label={localizeActivityCategory(language, ev.category)} tone="neutral" />
                    </td>
                    <td>
                      <div style={{ fontWeight: 600, fontSize: '12.5px', color: 'var(--text-primary)' }}>
                        {localized.title}
                      </div>
                      <div style={{ fontSize: '12px', color: 'var(--text-secondary)', marginTop: '2px' }}>
                        {localized.description}
                      </div>
                      {isExpanded && (
                        <div className="font-mono" style={{ fontSize: '11px', color: 'var(--text-muted)', marginTop: '6px' }}>
                          {t('activity.technicalDetails')}: {ev.eventType}
                          {ev.details ? ` · ${ev.details}` : ''}
                        </div>
                      )}
                    </td>
                    <td>
                      <StatusBadge label={t(sevKey)} tone={severityTone(ev.severity)} />
                    </td>
                    <td>
                      <StatusBadge label={t(resKey)} tone={resultTone(ev.result)} />
                    </td>
                    <td>
                      <button
                        type="button"
                        className="vergil-btn vergil-btn-secondary"
                        style={{ height: '24px', padding: '0 8px', fontSize: '11px' }}
                        onClick={() => setExpandedId(isExpanded ? null : ev.id)}
                      >
                        {isExpanded ? <ChevronDown size={12} /> : <ChevronRight size={12} />}
                        <span>{isExpanded ? t('common.collapse') : t('common.details')}</span>
                      </button>
                    </td>
                  </tr>
                );
              })
            )}
          </tbody>
        </table>

        <div
          style={{
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'space-between',
            padding: '10px 14px',
            borderTop: '1px solid var(--border-subtle)',
            fontSize: '12px',
            color: 'var(--text-secondary)',
            flexWrap: 'wrap',
            gap: '8px'
          }}
        >
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <span>{t('settings.storage.title')}:</span>
            <StatusBadge
              label={
                !hostAvailable
                  ? t('shell.status.previewMode')
                  : data?.isStorageAvailable
                    ? t('settings.storage.healthy')
                    : t('common.unavailable')
              }
              tone={data?.isStorageAvailable ? 'normal' : 'neutral'}
            />
            {data?.storageError && <span style={{ color: '#D29922' }}>{data.storageError}</span>}
          </div>
          <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <span className="tabular-nums">
              {t('activity.pageOf', { page: currentPage, totalPages })}
            </span>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ height: '26px', fontSize: '11.5px' }}
              disabled={currentPage <= 1 || loading}
              onClick={() => setPage((p) => Math.max(1, p - 1))}
            >
              {t('activity.prevPage')}
            </button>
            <button
              type="button"
              className="vergil-btn vergil-btn-secondary"
              style={{ height: '26px', fontSize: '11.5px' }}
              disabled={currentPage >= totalPages || loading}
              onClick={() => setPage((p) => Math.min(totalPages, p + 1))}
            >
              {t('activity.nextPage')}
            </button>
          </div>
        </div>
      </section>
    </>
  );
}
