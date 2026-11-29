import type { ReactNode } from 'react';
import { AlertTriangle, CheckCircle2, Info, MinusCircle } from 'lucide-react';

export type BadgeTone = 'neutral' | 'accent' | 'warning' | 'normal';

interface StatusBadgeProps {
  label: string;
  tone?: BadgeTone;
  icon?: ReactNode;
}

export function StatusBadge({ label, tone = 'neutral', icon }: StatusBadgeProps) {
  const defaultIcon = (() => {
    switch (tone) {
      case 'normal':
        return <CheckCircle2 size={12} aria-hidden="true" />;
      case 'warning':
        return <AlertTriangle size={12} aria-hidden="true" />;
      case 'accent':
        return <Info size={12} aria-hidden="true" />;
      default:
        return <MinusCircle size={12} aria-hidden="true" />;
    }
  })();

  return (
    <span className={`vergil-badge ${tone}`}>
      {icon ?? defaultIcon}
      <span>{label}</span>
    </span>
  );
}
