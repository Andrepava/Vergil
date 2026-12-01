import { useEffect, useMemo, useState, type ReactNode } from 'react';
import {
  Activity,
  Bell,
  Check,
  CheckCheck,
  Cpu,
  LayoutGrid,
  ListChecks,
  Search,
  Settings,
  ShieldCheck,
  Trash2,
  Wrench,
  X
} from 'lucide-react';
import type { ApplicationMetadata, NavigationSectionId } from '../types/vergil';
import type {
  MonitoringServiceState,
  NotificationCenterSnapshot,
  NotificationSeverity
} from '../types/telemetry';
import { useI18n } from '../i18n/I18nContext';
import { VergilLogo } from './VergilLogo';
import { QuickJumpModal, type NavItemDefinition } from './QuickJumpModal';
import { StatusBadge, type BadgeTone } from './StatusBadge';

interface AppShellProps {
  activeSection: NavigationSectionId;
  onSelectSection: (section: NavigationSectionId) => void;
  metadata: ApplicationMetadata;
  monitoringState: MonitoringServiceState | null;
  samplingIntervalMs?: number;
  hostAvailable: boolean;
  notifications: NotificationCenterSnapshot;
  notificationsOpen: boolean;
  onSetNotificationsOpen: (open: boolean) => void;
  onMarkNotificationRead: (notificationId?: number) => void;
  onDismissNotification: (notificationId: number) => void;
  onClearAllNotifications: () => void;
  children: ReactNode;
}

function severityTone(severity: NotificationSeverity): BadgeTone {
  switch (severity) {
    case 'Critical':
    case 'Warning':
      return 'warning';
    case 'Info':
    default:
      return 'accent';
  }
}

export function AppShell({
  activeSection,
  onSelectSection,
  metadata,
  monitoringState,
  samplingIntervalMs,
  hostAvailable,
  notifications,
  notificationsOpen,
  onSetNotificationsOpen,
  onMarkNotificationRead,
  onDismissNotification,
  onClearAllNotifications,
  children
}: AppShellProps) {
  const { t, localizeNotification, formatDateTime } = useI18n();
  const [quickJumpOpen, setQuickJumpOpen] = useState(false);

  const navItems = useMemo<(NavItemDefinition & { icon: ReactNode })[]>(
    () => [
      {
        id: 'dashboard',
        label: t('nav.dashboard'),
        description: t('nav.dashboard.desc'),
        icon: <LayoutGrid size={16} />
      },
      {
        id: 'hardware',
        label: t('nav.hardware'),
        description: t('nav.hardware.desc'),
        icon: <Cpu size={16} />
      },
      {
        id: 'diagnostics',
        label: t('nav.diagnostics'),
        description: t('nav.diagnostics.desc'),
        icon: <Activity size={16} />
      },
      {
        id: 'maintenance',
        label: t('nav.maintenance'),
        description: t('nav.maintenance.desc'),
        icon: <Wrench size={16} />
      },
      {
        id: 'security',
        label: t('nav.security'),
        description: t('nav.security.desc'),
        icon: <ShieldCheck size={16} />
      },
      {
        id: 'activity',
        label: t('nav.activity'),
        description: t('nav.activity.desc'),
        icon: <ListChecks size={16} />
      },
      {
        id: 'settings',
        label: t('nav.settings'),
        description: t('nav.settings.desc'),
        icon: <Settings size={16} />
      }
    ],
    [t]
  );

  useEffect(() => {
    const handleKeyDown = (event: KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
        event.preventDefault();
        setQuickJumpOpen((prev) => !prev);
      } else if (event.key === 'Escape' && notificationsOpen) {
        onSetNotificationsOpen(false);
      }
    };

    window.addEventListener('keydown', handleKeyDown);
    return () => window.removeEventListener('keydown', handleKeyDown);
  }, [notificationsOpen, onSetNotificationsOpen]);

  const footerStatus = (() => {
    if (!hostAvailable) {
      return { dot: 'neutral', text: t('shell.status.previewMode') };
    }
    if (monitoringState === 'Running') {
      const intervalSec = samplingIntervalMs ? Math.max(1, Math.round(samplingIntervalMs / 1000)) : 2;
      return { dot: 'normal', text: t('shell.status.monitoringActive', { seconds: intervalSec }) };
    }
    if (monitoringState === 'Degraded') {
      return { dot: 'warning', text: t('shell.status.monitoringDegraded') };
    }
    if (monitoringState === 'Error') {
      return { dot: 'warning', text: t('shell.status.monitoringError') };
    }
    if (monitoringState === 'Stopped') {
      return { dot: 'neutral', text: t('shell.status.monitoringStopped') };
    }
    return { dot: 'neutral', text: t('shell.status.initializing') };
  })();

  const topBadge = (() => {
    if (!hostAvailable) {
      return <StatusBadge label={t('shell.status.previewMode')} tone="neutral" />;
    }
    if (monitoringState === 'Running') {
      const intervalSec = samplingIntervalMs ? Math.max(1, Math.round(samplingIntervalMs / 1000)) : 2;
      return <StatusBadge label={t('shell.status.monitoringActive', { seconds: intervalSec })} tone="normal" />;
    }
    if (monitoringState === 'Degraded') {
      return <StatusBadge label={t('shell.status.monitoringDegraded')} tone="warning" />;
    }
    return <StatusBadge label={t('shell.status.initializing')} tone="accent" />;
  })();

  const unreadCount = notifications.unreadCount;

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
            <span>{t('shell.quickJumpPlaceholder')}</span>
          </span>
          <kbd className="vergil-kbd">Ctrl K</kbd>
        </button>

        <div className="vergil-topbar-actions" style={{ position: 'relative' }}>
          <button
            type="button"
            className="vergil-icon-btn"
            aria-label={t('shell.notifications')}
            title={t('shell.notifications')}
            onClick={() => onSetNotificationsOpen(!notificationsOpen)}
            style={{ position: 'relative' }}
          >
            <Bell size={15} />
            {unreadCount > 0 && (
              <span
                style={{
                  position: 'absolute',
                  top: '-4px',
                  right: '-4px',
                  minWidth: '16px',
                  height: '16px',
                  padding: '0 4px',
                  borderRadius: '999px',
                  background: '#58A6FF',
                  color: '#0D1117',
                  fontSize: '10px',
                  fontWeight: 700,
                  display: 'inline-flex',
                  alignItems: 'center',
                  justifyContent: 'center',
                  lineHeight: 1
                }}
              >
                {unreadCount > 99 ? '99+' : unreadCount}
              </span>
            )}
          </button>

          {notificationsOpen && (
            <div
              className="vergil-panel"
              role="dialog"
              aria-label={t('shell.notifications')}
              style={{
                position: 'absolute',
                top: '38px',
                right: 0,
                width: '390px',
                maxHeight: '480px',
                display: 'flex',
                flexDirection: 'column',
                zIndex: 60,
                boxShadow: '0 18px 40px rgba(0,0,0,0.55)'
              }}
            >
              <div
                className="vergil-panel-header"
                style={{
                  marginBottom: '10px',
                  paddingBottom: '8px',
                  borderBottom: '1px solid var(--border-subtle)',
                  display: 'flex',
                  alignItems: 'center',
                  justifyContent: 'space-between',
                  gap: '8px'
                }}
              >
                <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                  <span className="vergil-panel-title">{t('shell.notifications')}</span>
                  {unreadCount > 0 && (
                    <StatusBadge
                      label={t('shell.notifications.unreadCount', { count: unreadCount })}
                      tone="accent"
                    />
                  )}
                </div>
                <div style={{ display: 'flex', alignItems: 'center', gap: '4px' }}>
                  {unreadCount > 0 && (
                    <button
                      type="button"
                      className="vergil-btn"
                      style={{ padding: '4px 8px', fontSize: '11px' }}
                      onClick={() => onMarkNotificationRead()}
                      title={t('shell.notifications.markAllRead')}
                    >
                      <CheckCheck size={12} />
                      <span>{t('shell.notifications.markAllRead')}</span>
                    </button>
                  )}
                  {notifications.items.length > 0 && (
                    <button
                      type="button"
                      className="vergil-btn"
                      style={{ padding: '4px 8px', fontSize: '11px' }}
                      onClick={onClearAllNotifications}
                      title={t('shell.notifications.clearAll')}
                    >
                      <Trash2 size={12} />
                      <span>{t('shell.notifications.clearAll')}</span>
                    </button>
                  )}
                  <button
                    type="button"
                    className="vergil-icon-btn"
                    aria-label={t('shell.close')}
                    onClick={() => onSetNotificationsOpen(false)}
                  >
                    <X size={13} />
                  </button>
                </div>
              </div>

              <div style={{ overflowY: 'auto', display: 'flex', flexDirection: 'column', gap: '8px', paddingRight: '2px' }}>
                {notifications.items.length === 0 ? (
                  <div style={{ padding: '14px 4px', textAlign: 'center' }}>
                    <div style={{ fontSize: '12.5px', fontWeight: 500, color: 'var(--text-primary)', marginBottom: '4px' }}>
                      {t('shell.notifications.empty')}
                    </div>
                    <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)', lineHeight: 1.45 }}>
                      {t('shell.notifications.emptyHint')}
                    </div>
                  </div>
                ) : (
                  notifications.items.map((item) => {
                    const localized = localizeNotification(item);
                    return (
                      <div
                        key={item.id}
                        style={{
                          padding: '10px 11px',
                          borderRadius: '8px',
                          border: `1px solid ${item.isRead ? 'var(--border-subtle)' : 'rgba(88, 166, 255, 0.35)'}`,
                          background: item.isRead ? 'rgba(22, 27, 34, 0.45)' : 'rgba(88, 166, 255, 0.06)',
                          display: 'flex',
                          flexDirection: 'column',
                          gap: '5px'
                        }}
                      >
                        <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '6px' }}>
                          <div style={{ display: 'flex', alignItems: 'center', gap: '6px', minWidth: 0 }}>
                            <StatusBadge
                              label={t(`sev.${item.severity}` as Parameters<typeof t>[0])}
                              tone={severityTone(item.severity)}
                            />
                            <span
                              style={{
                                fontSize: '12px',
                                fontWeight: item.isRead ? 500 : 600,
                                color: 'var(--text-primary)',
                                overflow: 'hidden',
                                textOverflow: 'ellipsis',
                                whiteSpace: 'nowrap'
                              }}
                              title={localized.title}
                            >
                              {localized.title}
                            </span>
                          </div>
                          <div style={{ display: 'flex', alignItems: 'center', gap: '2px', flexShrink: 0 }}>
                            {!item.isRead && (
                              <button
                                type="button"
                                className="vergil-icon-btn"
                                title={t('shell.notifications.markRead')}
                                aria-label={t('shell.notifications.markRead')}
                                onClick={() => onMarkNotificationRead(item.id)}
                                style={{ width: '22px', height: '22px' }}
                              >
                                <Check size={12} />
                              </button>
                            )}
                            <button
                              type="button"
                              className="vergil-icon-btn"
                              title={t('shell.notifications.dismiss')}
                              aria-label={t('shell.notifications.dismiss')}
                              onClick={() => onDismissNotification(item.id)}
                              style={{ width: '22px', height: '22px' }}
                            >
                              <X size={12} />
                            </button>
                          </div>
                        </div>
                        <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)', lineHeight: 1.45 }}>
                          {localized.message}
                        </div>
                        <div style={{ fontSize: '10.5px', color: 'var(--text-muted, #6E7681)' }}>
                          {formatDateTime(item.createdAtUtc)}
                        </div>
                      </div>
                    );
                  })
                )}
              </div>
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
                <span className="vergil-brand-subtitle">{t('app.subtitle')}</span>
              </div>
            </div>

            <nav className="vergil-nav" aria-label="Primary sections">
              {navItems.map((item) => {
                const isActive = item.id === activeSection;
                return (
                  <button
                    key={item.id}
                    type="button"
                    className={`vergil-nav-item ${isActive ? 'active' : ''}`}
                    aria-current={isActive ? 'page' : undefined}
                    onClick={() => {
                      onSetNotificationsOpen(false);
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
        items={navItems}
        onClose={() => setQuickJumpOpen(false)}
        onSelect={onSelectSection}
      />
    </div>
  );
}
