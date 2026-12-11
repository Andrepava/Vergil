import type { HistoryRange, HistorySamplePoint, MetricSessionStats } from '../types/telemetry';
import { StatusBadge } from './StatusBadge';
import { useI18n } from '../i18n/I18nContext';
import { formatNumberLocale, formatTimestampDateTime, formatTimestampTime } from '../utils/formatters';

interface ChartSeries {
  key: string;
  label: string;
  color: string;
  accessor: (point: HistorySamplePoint) => number | null;
}

interface TemperatureHistoryChartProps {
  title?: string;
  selectedRange: HistoryRange;
  onSelectRange: (range: HistoryRange) => void;
  points: HistorySamplePoint[];
  isRangeAvailable: boolean;
  unavailableReason?: string | null;
  series: ChartSeries[];
  primaryStats?: MetricSessionStats | null;
  primaryStatsLabel?: string | null;
  unit?: string;
  emptyDataMessage?: string;
}

interface SeriesGeometry {
  paths: string[];
  isolatedPoints: { x: number; y: number }[];
  hasGaps: boolean;
}

const ALL_RANGES: HistoryRange[] = ['5m', '15m', '1h', '24h', '7d'];

export function TemperatureHistoryChart({
  title,
  selectedRange,
  onSelectRange,
  points,
  isRangeAvailable,
  unavailableReason,
  series,
  primaryStats,
  primaryStatsLabel,
  unit = '°C',
  emptyDataMessage
}: TemperatureHistoryChartProps) {
  const { t, locale } = useI18n();
  const resolvedTitle = title ?? t('chart.titleDefault');

  const width = 880;
  const height = 142;
  const padLeft = 48;
  const padRight = 14;
  const padTop = 12;
  const padBottom = 24;
  const plotW = width - padLeft - padRight;
  const plotH = height - padTop - padBottom;

  // Gather all finite values across visible series to scale Y-axis honestly (never hardcode fake ranges).
  const allValidValues: number[] = [];
  for (const s of series) {
    for (const p of points) {
      const v = s.accessor(p);
      if (v !== null && Number.isFinite(v)) {
        allValidValues.push(v);
      }
    }
  }

  const hasAnyValidPoints = allValidValues.length > 0;
  const validSampleCount = primaryStats?.validSampleCount ?? allValidValues.length;

  let minY = 0;
  let maxY = 100;

  if (hasAnyValidPoints) {
    const rawMin = Math.min(...allValidValues);
    const rawMax = Math.max(...allValidValues);
    if (unit === '%') {
      minY = 0;
      maxY = 100;
    } else {
      minY = Math.max(0, Math.floor((rawMin - 5) / 5) * 5);
      maxY = Math.ceil((rawMax + 5) / 5) * 5;
      if (maxY - minY < 15) {
        maxY = minY + 15;
      }
    }
  }

  const timestamps = points.map((p) => new Date(p.timestamp).getTime());
  const minT = timestamps.length > 0 ? timestamps[0] : 0;
  const maxT = timestamps.length > 1 ? timestamps[timestamps.length - 1] : minT + 1;
  const spanT = Math.max(1, maxT - minT);

  const mapX = (ts: number, idx: number): number => {
    if (points.length <= 1) {
      return padLeft + plotW / 2;
    }
    if (spanT <= 1) {
      return padLeft + (idx / (points.length - 1)) * plotW;
    }
    return padLeft + ((ts - minT) / spanT) * plotW;
  };

  const mapY = (val: number): number => {
    const ratio = (val - minY) / Math.max(1, maxY - minY);
    return padTop + plotH - Math.max(0, Math.min(1, ratio)) * plotH;
  };

  // Build segmented SVG paths preserving missing samples as visible gaps (never interpolating across nulls).
  const buildGeometry = (accessor: (p: HistorySamplePoint) => number | null): SeriesGeometry => {
    const paths: string[] = [];
    const isolatedPoints: { x: number; y: number }[] = [];
    let currentCoords: { x: number; y: number }[] = [];
    let sawValid = false;
    let sawNullAfterValid = false;
    let hasGaps = false;

    const flush = () => {
      if (currentCoords.length === 1) {
        isolatedPoints.push(currentCoords[0]);
      } else if (currentCoords.length > 1) {
        const d = currentCoords
          .map((pt, idx) => `${idx === 0 ? 'M' : 'L'}${pt.x.toFixed(1)},${pt.y.toFixed(1)}`)
          .join(' ');
        paths.push(d);
      }
      currentCoords = [];
    };

    for (let i = 0; i < points.length; i++) {
      const val = accessor(points[i]);
      if (val !== null && Number.isFinite(val)) {
        if (sawNullAfterValid) {
          hasGaps = true;
        }
        sawValid = true;
        currentCoords.push({
          x: mapX(timestamps[i], i),
          y: mapY(val)
        });
      } else {
        if (sawValid) {
          sawNullAfterValid = true;
        }
        if (currentCoords.length > 0) {
          flush();
        }
      }
    }

    flush();
    return { paths, isolatedPoints, hasGaps };
  };

  const computedSeries = series.map((s) => ({
    series: s,
    geometry: buildGeometry(s.accessor)
  }));
  const anyGaps = computedSeries.some((cs) => cs.geometry.hasGaps);

  const yTicks = [minY, minY + (maxY - minY) / 2, maxY];

  const formatStat = (val: number | null | undefined): string => {
    if (val === null || val === undefined || !Number.isFinite(val)) {
      return '--';
    }
    return `${formatNumberLocale(val, 1, locale)}${unit}`;
  };

  return (
    <section className="vergil-panel">
      <div className="vergil-panel-header" style={{ flexWrap: 'wrap' }}>
        <div style={{ display: 'flex', alignItems: 'center', gap: '10px', flexWrap: 'wrap' }}>
          <h2 className="vergil-panel-title">{resolvedTitle}</h2>
          {isRangeAvailable ? (
            <StatusBadge
              label={
                hasAnyValidPoints
                  ? t(primaryStats ? 'common.samplesCount' : 'chart.plottedValues', { count: formatNumberLocale(validSampleCount, 0, locale) })
                  : t('common.unavailable')
              }
              tone={hasAnyValidPoints ? 'normal' : 'neutral'}
            />
          ) : (
            <StatusBadge label={t('common.requiresSqlite')} tone="neutral" />
          )}
        </div>

        <div className="vergil-tabs" role="tablist" aria-label={resolvedTitle}>
          {ALL_RANGES.map((range) => {
            const isPersistentRange = range === '24h' || range === '7d';
            return (
              <button
                key={range}
                type="button"
                role="tab"
                aria-selected={selectedRange === range}
                className={`vergil-tab ${selectedRange === range ? 'active' : ''}`}
                style={{
                  padding: '3px 9px',
                  fontSize: '12px'
                }}
                onClick={() => onSelectRange(range)}
                title={
                  isPersistentRange
                    ? t('chart.rangePersisted', { range })
                    : t('chart.rangeSession', { range })
                }
              >
                {range}
              </button>
            );
          })}
        </div>
      </div>

      {/* Summary Stats Row — explicitly bound to its respective sensor series */}
      {isRangeAvailable && hasAnyValidPoints && primaryStats && (
        <div className="vergil-stats-strip">
          {(primaryStatsLabel || primaryStats.hardwareName) && (
            <div className="vergil-stat-item">
              <span className="vergil-stat-label">{t('common.series')}</span>
              <span className="vergil-stat-value" style={{ fontSize: '12px' }}>
                {primaryStatsLabel ?? primaryStats.hardwareName}
              </span>
            </div>
          )}
          <div className="vergil-stat-item">
            <span className="vergil-stat-label">{t('common.current')}</span>
            <span className="vergil-stat-value tabular-nums">{formatStat(primaryStats.current)}</span>
          </div>
          {primaryStats.current === null &&
            primaryStats.lastKnownValue !== null &&
            primaryStats.lastKnownValue !== undefined &&
            primaryStats.lastKnownTimestampUtc && (
              <div className="vergil-stat-item">
                <span className="vergil-stat-label">{t('chart.lastKnown')}</span>
                <span className="vergil-stat-value tabular-nums" style={{ fontSize: '12px' }}>
                  {formatStat(primaryStats.lastKnownValue)} (
                  {selectedRange === '24h' || selectedRange === '7d'
                    ? formatTimestampDateTime(primaryStats.lastKnownTimestampUtc, locale)
                    : formatTimestampTime(primaryStats.lastKnownTimestampUtc, locale)}
                  )
                </span>
              </div>
            )}
          <div className="vergil-stat-item">
            <span className="vergil-stat-label">{t('common.min')}</span>
            <span className="vergil-stat-value tabular-nums">{formatStat(primaryStats.min)}</span>
          </div>
          <div className="vergil-stat-item">
            <span className="vergil-stat-label">{t('common.avg')}</span>
            <span className="vergil-stat-value tabular-nums">{formatStat(primaryStats.avg)}</span>
          </div>
          <div className="vergil-stat-item">
            <span className="vergil-stat-label">{t('common.max')}</span>
            <span className="vergil-stat-value tabular-nums">{formatStat(primaryStats.max)}</span>
          </div>

          <div style={{ marginLeft: 'auto', display: 'flex', alignItems: 'center', gap: '14px', flexWrap: 'wrap' }}>
            {series.map((s) => (
              <span key={s.key} style={{ display: 'inline-flex', alignItems: 'center', gap: '6px', fontSize: '11.5px', color: 'var(--text-secondary)' }}>
                <span style={{ width: '10px', height: '3px', borderRadius: '2px', backgroundColor: s.color, display: 'inline-block' }} />
                <span>{s.label}</span>
              </span>
            ))}
          </div>
        </div>
      )}

      {!isRangeAvailable ? (
        <div className="vergil-empty-state" style={{ padding: '20px 16px' }}>
          {unavailableReason ?? t('chart.unavailableRange', { range: selectedRange })}
        </div>
      ) : !hasAnyValidPoints ? (
        <div className="vergil-empty-state" style={{ padding: '20px 16px' }}>
          {emptyDataMessage ?? t('chart.emptyDefault')}
        </div>
      ) : (
        <div style={{ width: '100%', overflowX: 'hidden' }}>
          <svg
            viewBox={`0 0 ${width} ${height}`}
            style={{ width: '100%', height: 'auto', maxHeight: '155px', display: 'block' }}
            role="img"
            aria-label={`${resolvedTitle} (${selectedRange})`}
          >
            {yTicks.map((tick, idx) => {
              const y = mapY(tick);
              return (
                <g key={idx}>
                  <line
                    x1={padLeft}
                    y1={y}
                    x2={width - padRight}
                    y2={y}
                    stroke="#21262D"
                    strokeWidth="1"
                  />
                  <text
                    x={padLeft - 8}
                    y={y + 4}
                    textAnchor="end"
                    fill="#8B949E"
                    fontSize="10.5"
                    fontFamily="var(--font-mono)"
                  >
                    {formatNumberLocale(Math.round(tick), 0, locale)}
                    {unit}
                  </text>
                </g>
              );
            })}

            {computedSeries.map(({ series: s, geometry }) => (
              <g key={s.key}>
                {geometry.paths.map((d, segIdx) => (
                  <path
                    key={segIdx}
                    d={d}
                    fill="none"
                    stroke={s.color}
                    strokeWidth="2"
                    strokeLinecap="round"
                    strokeLinejoin="round"
                  />
                ))}
                {geometry.isolatedPoints.map((pt, ptIdx) => (
                  <circle key={ptIdx} cx={pt.x} cy={pt.y} r="3" fill={s.color} />
                ))}
              </g>
            ))}

            {points.length > 0 && (
              <>
                <text
                  x={padLeft}
                  y={height - 6}
                  textAnchor="start"
                  fill="#8B949E"
                  fontSize="10.5"
                  fontFamily="var(--font-mono)"
                >
                  {selectedRange === '24h' || selectedRange === '7d'
                    ? formatTimestampDateTime(points[0].timestamp, locale)
                    : formatTimestampTime(points[0].timestamp, locale)}
                </text>
                {points.length > 1 && (
                  <text
                    x={width - padRight}
                    y={height - 6}
                    textAnchor="end"
                    fill="#8B949E"
                    fontSize="10.5"
                    fontFamily="var(--font-mono)"
                  >
                    {selectedRange === '24h' || selectedRange === '7d'
                      ? formatTimestampDateTime(points[points.length - 1].timestamp, locale)
                      : formatTimestampTime(points[points.length - 1].timestamp, locale)}
                  </text>
                )}
              </>
            )}
          </svg>
          {anyGaps && (
            <div style={{ fontSize: '11px', color: 'var(--text-muted)', marginTop: '4px' }}>
              {t('chart.gapsNotice')}
            </div>
          )}
        </div>
      )}
    </section>
  );
}
