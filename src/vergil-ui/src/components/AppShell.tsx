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
import type { MonitoringServiceState } from '../types/telemetry';
import { VergilLogo } from './VergilLogo';
import { QuickJumpModal, type NavItemDefinition } from './QuickJumpModal';
import { StatusBadge } from './StatusBadge';

export const NAV_ITEMS: (NavItemDefinition & { icon: ReactNode })[] = [
  {
    id: 'dashboard',
    label: 'Dashboard',
    description: 'System overview and live telemetry summary',
    icon: <LayoutGrid size={16} />
  },
  {
    id: 'hardware',
    label: 'Hardware',
    description: 'CPU, GPU, memory, storage, cooling, power, network, processes',
    icon: <Cpu size={16} />
  },
  {
    id: 'diagnostics',
    label: 'Diagnostics',
    description: 'Read-only system and storage checks (planned)',
    icon: <Activity size={16} />
  },
  {
    id: 'maintenance',
    label: 'Maintenance',
    description: 'Confirmed cleanup and Windows repair workflows (planned)',
    icon: <Wrench size={16} />
  },
  {
    id: 'security',
    label: 'Security & Updates',
    description: 'Microsoft Defender status and WinGet updates (planned)',
    icon: <ShieldCheck size={16} />
  },
  {
    id: 'activity',
    label: 'Activity Log',
    description: 'Operation history, alerts, and report exports (planned)',
    icon: <ListChecks size={16} />
  },
  {
    id: 'settings',
    label: 'Settings',
    description: 'Language, behavior, and application subsystem status',
    icon: <Settings size={16} />
  }
];

interface AppShellProps {
  activeSection: NavigationSectionId;
  onSelectSection: (section: NavigationSectionId) => void;
  metadata: ApplicationMetadata;
  monitoringState: MonitoringServiceState | null;
  samplingIntervalMs?: number;
  hostAvailable: boolean;
  children: ReactNode;
}

export function AppShell({
  activeSection,
  onSelectSection,
  metadata,
  monitoringState,
  samplingIntervalMs,
  hostAvailable,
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

  const footerStatus = (() => {
    if (!hostAvailable) {
      return { dot: 'neutral', text: 'Desktop host unavailable' };
    }
    if (monitoringState === 'Running') {
      const intervalSec = samplingIntervalMs ? `${(samplingIntervalMs / 1000).toFixed(0)}s` : '2s';
      return { dot: 'normal', text: `Monitoring active (${intervalSec})` };
    }
    if (monitoringState === 'Degraded') {
      return { dot: 'warning', text: 'Monitoring active (degraded)' };
    }
    if (monitoringState === 'Initializing' || monitoringState === null) {
      return { dot: 'neutral', text: 'Initializing sensors...' };
    }
    return { dot: 'neutral', text: `Monitoring ${monitoringState.toLowerCase()}` };
  })();

  const topBadge = (() => {
    if (!hostAvailable) {
      return <StatusBadge label="Preview Only" tone="neutral" />;
    }
    if (monitoringState === 'Running') {
      return <StatusBadge label="Live Monitoring" tone="normal" />;
    }
    if (monitoringState === 'Degraded') {
      return <StatusBadge label="Degraded" tone="warning" />;
    }
    return <StatusBadge label="Initializing" tone="accent" />;
  })();

  return (
    <div className="vergil-shell">
      {/* Top Utility Bar */}
      <header className="vergil-topbar">
        <div className="vergil-topbar-brand">
          <VergilLogo size={15} />
          <span>{metadata.productName}</span>
          {topBadge}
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
                No active hardware alerts. Hardware-specific thermal alerting and persistent notification history are scheduled for a later milestone.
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
            <span className={`vergil-status-dot ${footerStatus.dot}`} aria-hidden="true" />
            <span>{footerStatus.text}</span>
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
