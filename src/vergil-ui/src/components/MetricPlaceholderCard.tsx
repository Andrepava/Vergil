import type { ReactNode } from 'react';
import { StatusBadge } from './StatusBadge';

interface MetricPlaceholderCardProps {
  label: string;
  subtitle: string;
  icon?: ReactNode;
  unit?: string;
  statusLabel?: string;
  footerText?: string;
}

/**
 * Displays an unavailable or not-yet-implemented metric honestly without substituting zero.
 */
export function MetricPlaceholderCard({
  label,
  subtitle,
  icon,
  unit,
  statusLabel = 'Not implemented',
  footerText
}: MetricPlaceholderCardProps) {
  return (
    <div className="vergil-metric-card">
      <div className="vergil-metric-card-top">
        <div>
          <div className="vergil-metric-label">{label}</div>
          <div className="vergil-metric-sub">{subtitle}</div>
        </div>
        {icon && (
          <div
            style={{
              padding: '5px',
              borderRadius: 'var(--radius-md)',
              backgroundColor: 'var(--bg-panel-hover)',
              color: 'var(--accent-primary)',
              display: 'inline-flex'
            }}
          >
            {icon}
          </div>
        )}
      </div>

      <div>
        <div className="vergil-metric-value tabular-nums">
          --
          {unit && <span className="vergil-metric-unit">{unit}</span>}
        </div>
        <div style={{ marginTop: '8px', display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '8px' }}>
          <StatusBadge label={statusLabel} tone="neutral" />
          {footerText && (
            <span style={{ fontSize: '11px', color: 'var(--text-secondary)' }}>{footerText}</span>
          )}
        </div>
      </div>
    </div>
  );
}
