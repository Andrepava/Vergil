import { useEffect, useState, type ReactNode } from 'react';
import {
  Activity,
  Bell,
  Cpu,
  LayoutGrid,
  ListChecks,
  Search,
  Settings,
  ShieldCheck,
  Wrench
} from 'lucide-react';
import type { ApplicationMetadata, NavigationSectionId } from '../types/vergil';
import { VergilLogo } from './VergilLogo';
import { QuickJumpModal, type NavItemDefinition } from './QuickJumpModal';
import { StatusBadge } from './StatusBadge';

export const NAV_ITEMS: (NavItemDefinition & { icon: ReactNode })[] = [
  {
    id: 'dashboard',
    label: 'Dashboard',
    description: 'System overview and status summary',
    icon: <LayoutGrid size={16} />
  },
  {
    id: 'hardware',
    label: 'Hardware',
    description: 'CPU, GPU, memory, storage, cooling, network, processes',
    icon: <Cpu size={16} />
  },
  {
    id: 'diagnostics',
    label: 'Diagnostics',
    description: 'Read-only system and storage checks',
    icon: <Activity size={16} />
  },
  {
    id: 'maintenance',
    label: 'Maintenance',
    description: 'Confirmed cleanup and Windows repair workflows',
    icon: <Wrench size={16} />
  },
  {
    id: 'security',
    label: 'Security & Updates',
    description: 'Microsoft Defender status and WinGet updates',
    icon: <ShieldCheck size={16} />
  },
  {
    id: 'activity',
    label: 'Activity Log',
    description: 'Operation history, alerts, and report exports',
    icon: <ListChecks size={16} />
  },
  {
    id: 'settings',
    label: 'Settings',
    description: 'Language, behavior, and application foundation info',
    icon: <Settings size={16} />
  }
];

interface AppShellProps {
  activeSection: NavigationSectionId;
  onSelectSection: (section: NavigationSectionId) => void;
  metadata: ApplicationMetadata;
  children: ReactNode;
}

export function AppShell({
  activeSection,
  onSelectSection,
  metadata,
  children
}: AppShellProps) {
  const [quickJumpOpen, setQuickJumpOpen] = useState(false);
  const [notificationsOpen, setNotificationsOpen] = useState(false);

  useEffect(() => {
    const handleKeyDown = (event: KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
        event.preventDefault();
        setQuickJumpOpen((prev) => !prev);
      }
    };

    window.addEventListener('keydown', handleKeyDown);
    return () => window.removeEventListener('keydown', handleKeyDown);
  }, []);

  return (
    <div className="vergil-shell">
      {/* Top Utility Bar (Native window frame handles minimize/maximize/close/resize) */}
      <header className="vergil-topbar">
        <div className="vergil-topbar-brand">
          <VergilLogo size={15} />
          <span>{metadata.productName}</span>
          <StatusBadge label="Foundation Shell" tone="accent" />
        </div>

        <button
          type="button"
          className="vergil-search-trigger"
          onClick={() => setQuickJumpOpen(true)}
        >
          <span className="vergil-search-trigger-left">
            <Search size={14} aria-hidden="true" />
            <span>Search or jump to...</span>
          </span>
          <kbd className="vergil-kbd">Ctrl K</kbd>
        </button>

        <div className="vergil-topbar-actions" style={{ position: 'relative' }}>
          <button
            type="button"
            className="vergil-icon-btn"
            aria-label="Notifications"
            title="Notifications"
            onClick={() => setNotificationsOpen((prev) => !prev)}
          >
            <Bell size={15} />
          </button>

          {notificationsOpen && (
            <div
              className="vergil-panel"
              style={{
                position: 'absolute',
                top: '38px',
                right: 0,
                width: '300px',
                zIndex: 60,
                boxShadow: '0 16px 32px rgba(0,0,0,0.45)'
              }}
            >
              <div className="vergil-panel-header" style={{ marginBottom: '8px' }}>
                <span className="vergil-panel-title">Notifications</span>
                <StatusBadge label="Empty" tone="neutral" />
              </div>
              <p style={{ margin: 0, fontSize: '12px', color: 'var(--text-secondary)' }}>
                No hardware warnings or notifications. Monitoring and alerting are not implemented in this foundation build.
              </p>
            </div>
          )}
        </div>
      </header>

      <div className="vergil-body">
        {/* Persistent Navigation Sidebar */}
        <aside className="vergil-sidebar">
          <div>
            <div className="vergil-brand-block">
              <div className="vergil-logo-box">
                <VergilLogo size={20} />
              </div>
              <div className="vergil-brand-text">
                <span className="vergil-brand-title">{metadata.productName}</span>
                <span className="vergil-brand-subtitle">{metadata.description}</span>
              </div>
            </div>

            <nav className="vergil-nav" aria-label="Primary sections">
              {NAV_ITEMS.map((item) => {
                const isActive = item.id === activeSection;
                return (
                  <button
                    key={item.id}
                    type="button"
                    className={`vergil-nav-item ${isActive ? 'active' : ''}`}
                    aria-current={isActive ? 'page' : undefined}
                    onClick={() => {
                      setNotificationsOpen(false);
                      onSelectSection(item.id);
                    }}
                  >
                    <span className="vergil-nav-icon" style={{ display: 'inline-flex' }}>
                      {item.icon}
                    </span>
                    <span>{item.label}</span>
                    {isActive && <span className="vergil-nav-dot" aria-hidden="true" />}
                  </button>
                );
              })}
            </nav>
          </div>

          <div className="vergil-sidebar-footer">
            <span className="vergil-status-dot neutral" aria-hidden="true" />
            <span>Monitoring not active</span>
          </div>
        </aside>

        {/* Main Content Viewport */}
        <main className="vergil-main">
          <div className="vergil-container">{children}</div>
        </main>
      </div>

      <QuickJumpModal
        isOpen={quickJumpOpen}
        items={NAV_ITEMS}
        onClose={() => setQuickJumpOpen(false)}
        onSelect={onSelectSection}
      />
    </div>
  );
}
