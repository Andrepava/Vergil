import type { ReactNode } from 'react';

interface PageHeaderProps {
  title: string;
  subtitle: string;
  rightSlot?: ReactNode;
}

export function PageHeader({ title, subtitle, rightSlot }: PageHeaderProps) {
  return (
    <header className="vergil-page-header">
      <div>
        <h1 className="vergil-page-title">{title}</h1>
        <p className="vergil-page-subtitle">{subtitle}</p>
      </div>
      {rightSlot && <div>{rightSlot}</div>}
    </header>
  );
}
