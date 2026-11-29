import { useState } from 'react';
import { Bell, Database, Globe, Info, Monitor, ShieldCheck } from 'lucide-react';
import type { ApplicationMetadata } from '../types/vergil';
import { PageHeader } from '../components/PageHeader';
import { StatusBadge } from '../components/StatusBadge';

type SettingsTabId = 'general' | 'monitoring' | 'notifications' | 'storage' | 'about';

interface SettingsPageProps {
  metadata: ApplicationMetadata;
}

const SETTINGS_TABS: { id: SettingsTabId; label: string; icon: typeof Globe }[] = [
  { id: 'general', label: 'General', icon: Globe },
  { id: 'monitoring', label: 'Monitoring', icon: Monitor },
  { id: 'notifications', label: 'Notifications', icon: Bell },
  { id: 'storage', label: 'Data & Storage', icon: Database },
  { id: 'about', label: 'About', icon: Info }
];

export function SettingsPage({ metadata }: SettingsPageProps) {
  const [activeTab, setActiveTab] = useState<SettingsTabId>('general');
  const [language, setLanguage] = useState<'en' | 'it'>('en');

  return (
    <>
      <PageHeader
        title="Settings"
        subtitle="Manage local application preferences, system integration, and interface behavior"
        rightSlot={<StatusBadge label="Persistence not implemented" tone="neutral" />}
      />

      <div>
        <div className="vergil-tabs" role="tablist" aria-label="Settings sections">
          {SETTINGS_TABS.map((tab) => {
            const Icon = tab.icon;
            const isActive = tab.id === activeTab;
            return (
              <button
                key={tab.id}
                type="button"
                role="tab"
                aria-selected={isActive}
                className={`vergil-tab ${isActive ? 'active' : ''}`}
                onClick={() => setActiveTab(tab.id)}
              >
                <Icon size={14} aria-hidden="true" />
                <span>{tab.label}</span>
              </button>
            );
          })}
        </div>
      </div>

      {activeTab === 'general' && (
        <>
          <section className="vergil-panel">
            <div className="vergil-panel-header">
              <div>
                <h2 className="vergil-panel-title">Appearance &amp; language</h2>
                <p style={{ margin: '2px 0 0', fontSize: '12px', color: 'var(--text-secondary)' }}>
                  Interface localization and theme configuration
                </p>
              </div>
              <StatusBadge label="Preview only" tone="neutral" />
            </div>

            <div className="vergil-row-item">
              <div>
                <div className="vergil-row-title">Application language</div>
                <div className="vergil-row-desc">
                  English is the default and fallback language; Italian translation is planned.
                </div>
              </div>
              <select
                className="vergil-select"
                aria-label="Application language"
                value={language}
                onChange={(e) => setLanguage(e.target.value as 'en' | 'it')}
              >
                <option value="en">English (Default)</option>
                <option value="it">Italiano (Planned)</option>
              </select>
            </div>

            <div className="vergil-row-item">
              <div>
                <div className="vergil-row-title">Theme</div>
                <div className="vergil-row-desc">Dark graphite interface is active by default.</div>
              </div>
              <StatusBadge label="Dark" tone="accent" />
            </div>
          </section>

          <section className="vergil-panel">
            <div className="vergil-panel-header">
              <div>
                <h2 className="vergil-panel-title">Startup &amp; background behavior</h2>
                <p style={{ margin: '2px 0 0', fontSize: '12px', color: 'var(--text-secondary)' }}>
                  Windows startup and system tray options (disabled until implemented)
                </p>
              </div>
              <StatusBadge label="Not implemented" tone="neutral" />
            </div>

            <div className="vergil-row-item">
              <div>
                <div className="vergil-row-title">Start with Windows</div>
                <div className="vergil-row-desc">Optional Windows startup registration (not registered in foundation build).</div>
              </div>
              <input type="checkbox" disabled aria-label="Start with Windows" />
            </div>

            <div className="vergil-row-item">
              <div>
                <div className="vergil-row-title">Minimize to system tray when closing the window</div>
                <div className="vergil-row-desc">Planned background monitoring behavior with an explicit tray exit action.</div>
              </div>
              <input type="checkbox" disabled aria-label="Minimize to system tray when closing the window" />
            </div>

            <div className="vergil-row-item">
              <div>
                <div className="vergil-row-title">Start minimized</div>
                <div className="vergil-row-desc">Open directly into the system notification area when enabled.</div>
              </div>
              <input type="checkbox" disabled aria-label="Start minimized" />
            </div>
          </section>
        </>
      )}

      {activeTab === 'monitoring' && (
        <section className="vergil-panel">
          <div className="vergil-panel-header">
            <h2 className="vergil-panel-title">Proposed monitoring intervals</h2>
            <StatusBadge label="Pending technical validation" tone="neutral" />
          </div>
          <div className="vergil-row-item">
            <div>
              <div className="vergil-row-title">Interface refresh interval</div>
              <div className="vergil-row-desc">Proposed default: 2 seconds (not active in foundation shell).</div>
            </div>
            <span className="font-mono" style={{ color: 'var(--text-secondary)' }}>2s</span>
          </div>
          <div className="vergil-row-item">
            <div>
              <div className="vergil-row-title">Historical sampling interval</div>
              <div className="vergil-row-desc">Proposed default: 30 seconds (not active in foundation shell).</div>
            </div>
            <span className="font-mono" style={{ color: 'var(--text-secondary)' }}>30s</span>
          </div>
        </section>
      )}

      {activeTab === 'notifications' && (
        <section className="vergil-panel">
          <div className="vergil-panel-header">
            <h2 className="vergil-panel-title">Thermal &amp; system alerts</h2>
            <StatusBadge label="Not implemented" tone="neutral" />
          </div>
          <div className="vergil-empty-state">
            Hardware-specific thermal alerting and notification history will be configured here after sensor monitoring is validated.
          </div>
        </section>
      )}

      {activeTab === 'storage' && (
        <section className="vergil-panel">
          <div className="vergil-panel-header">
            <h2 className="vergil-panel-title">Local data &amp; retention</h2>
            <StatusBadge label="Not implemented" tone="neutral" />
          </div>
          <div className="vergil-row-item">
            <div>
              <div className="vergil-row-title">Detailed retention (Proposed)</div>
              <div className="vergil-row-desc">7 days detailed samples / 90 days aggregated history stored locally in SQLite.</div>
            </div>
            <span className="font-mono" style={{ color: 'var(--text-secondary)' }}>7d / 90d</span>
          </div>
        </section>
      )}

      {activeTab === 'about' && (
        <section className="vergil-panel">
          <div className="vergil-panel-header">
            <div>
              <h2 className="vergil-panel-title">{metadata.productName}</h2>
              <p style={{ margin: '2px 0 0', fontSize: '12px', color: 'var(--text-secondary)' }}>
                {metadata.description}
              </p>
            </div>
            <StatusBadge label={metadata.milestoneStage} tone="accent" />
          </div>

          <div className="vergil-row-item">
            <span className="vergil-row-title">Host Runtime</span>
            <span className="font-mono" style={{ color: 'var(--text-secondary)' }}>{metadata.hostRuntime}</span>
          </div>

          <div style={{ marginTop: '12px' }}>
            <div className="vergil-metric-label" style={{ marginBottom: '8px' }}>Subsystem Foundation Status</div>
            {metadata.subsystems.length === 0 ? (
              <div className="vergil-empty-state">Running outside the WPF WebView2 host; subsystem metadata unavailable.</div>
            ) : (
              metadata.subsystems.map((sub) => (
                <div key={sub.subsystemKey} className="vergil-row-item">
                  <div>
                    <div className="vergil-row-title">{sub.displayName}</div>
                    <div className="vergil-row-desc">{sub.summary}</div>
                  </div>
                  <StatusBadge label={sub.state} tone="neutral" />
                </div>
              ))
            )}
          </div>
        </section>
      )}

      {/* Local-first footer notice */}
      <div
        className="vergil-panel"
        style={{ display: 'flex', alignItems: 'center', gap: '10px', padding: '12px 14px', fontSize: '12.5px' }}
      >
        <ShieldCheck size={16} color="#3FB950" />
        <span>Local-first architecture: preferences and telemetry are designed for local storage only, with no external telemetry or mandatory accounts.</span>
      </div>
    </>
  );
}
