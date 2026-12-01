import type { ReactNode } from 'react';
import type { TelemetryMetric } from '../types/telemetry';
import { StatusBadge, type BadgeTone } from './StatusBadge';
import { useI18n } from '../i18n/I18nContext';
import {
  availabilityLabel,
  availabilityTone,
  convertMetricForDisplay,
  formatNumberLocale,
  shortDataSource
} from '../utils/formatters';

interface TelemetryMetricCardProps {
  label: string;
  subtitle?: string;
  icon?: ReactNode;
  metric?: TelemetryMetric | null;
  decimals?: number;
  customValue?: string;
  customUnit?: string;
  customBadgeLabel?: string;
  customBadgeTone?: BadgeTone;
  footerText?: string;
  tooltipText?: string;
  progressPercent?: number | null;
  onClick?: () => void;
}

export function TelemetryMetricCard({
  label,
  subtitle,
  icon,
  metric,
  decimals = 1,
  customValue,
  customUnit,
  customBadgeLabel,
  customBadgeTone,
  footerText,
  tooltipText,
  progressPercent,
  onClick
}: TelemetryMetricCardProps) {
  const { t, language, unitSystem, locale } = useI18n();
  const isMetricValid = Boolean(
    metric && metric.availability === 'Available' && metric.value !== null && Number.isFinite(metric.value)
  );
  const converted =
    isMetricValid && metric && metric.value !== null
      ? convertMetricForDisplay(metric.value, metric.unit, unitSystem)
      : null;

  const displayValue = customValue ?? (converted ? formatNumberLocale(converted.value, decimals, locale) : '--');
  const displayUnit = customUnit ?? (converted && converted.unit ? converted.unit : undefined);

  const badgeLabel = customBadgeLabel ?? (metric ? availabilityLabel(metric.availability, language) : t('common.unavailable'));
  const badgeTone = customBadgeTone ?? (metric ? availabilityTone(metric.availability) : 'neutral');
  const showBadge = Boolean(customBadgeLabel) || (metric !== undefined && metric !== null && metric.availability !== 'Available');

  const resolvedTooltip =
    tooltipText ??
    (metric
      ? metric.reason
        ? `${metric.dataSource} — ${metric.reason}`
        : `${t('common.source')}: ${metric.dataSource}`
      : undefined);

  const cardStyle = onClick ? { cursor: 'pointer' } : undefined;
  const resolvedFooter = footerText ?? (metric ? shortDataSource(metric.dataSource) : '');

  return (
    <div
      className={`vergil-metric-card ${onClick ? 'vergil-metric-card-clickable' : ''}`}
      style={cardStyle}
      onClick={onClick}
      role={onClick ? 'button' : undefined}
      tabIndex={onClick ? 0 : undefined}
      onKeyDown={
        onClick
          ? (e) => {
              if (e.key === 'Enter' || e.key === ' ') {
                e.preventDefault();
                onClick();
              }
            }
          : undefined
      }
      title={resolvedTooltip}
    >
      <div className="vergil-metric-card-top">
        <div style={{ minWidth: 0 }}>
          <div className="vergil-metric-label">{label}</div>
          {subtitle && (
            <div className="vergil-metric-sub" title={subtitle}>
              {subtitle}
            </div>
          )}
        </div>
        {icon && <span style={{ color: 'var(--text-secondary)', flexShrink: 0 }}>{icon}</span>}
      </div>

      <div>
        <div className="vergil-metric-value tabular-nums">
          <span>{displayValue}</span>
          {displayUnit && <span className="vergil-metric-unit">{displayUnit}</span>}
        </div>

        {typeof progressPercent === 'number' && Number.isFinite(progressPercent) && (
          <div className="vergil-progress-track" aria-hidden="true">
            <div
              className="vergil-progress-fill"
              style={{ width: `${Math.max(0, Math.min(100, progressPercent))}%` }}
            />
          </div>
        )}
      </div>

      <div className="vergil-metric-card-footer">
        {showBadge ? (
          <>
            <StatusBadge label={badgeLabel} tone={badgeTone} />
            {footerText && (
              <span className="vergil-metric-footer-text tabular-nums" title={resolvedTooltip ?? footerText}>
                {footerText}
              </span>
            )}
          </>
        ) : (
          <span className="vergil-metric-footer-text tabular-nums" title={resolvedTooltip ?? resolvedFooter}>
            {resolvedFooter}
          </span>
        )}
      </div>
    </div>
  );
}
