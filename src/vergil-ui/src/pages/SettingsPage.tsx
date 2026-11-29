import { useEffect, useState } from 'react';
import { Bell, Database, Globe, Info, Monitor, ShieldAlert, ShieldCheck } from 'lucide-react';
import type { ApplicationMetadata } from '../types/vergil';
import type { MonitoringMode, MonitoringModeStatus } from '../types/telemetry';
import { PageHeader } from '../components/PageHeader';
import { StatusBadge } from '../components/StatusBadge';

type SettingsTabId = 'general' | 'monitoring' | 'notifications' | 'storage' | 'about';

interface SettingsPageProps {
  metadata: ApplicationMetadata;
  modeStatus: MonitoringModeStatus | null;
  modeBusy: boolean;
  hostAvailable: boolean;
  onChangeMonitoringMode: (mode: MonitoringMode, allowActiveGpuPolling: boolean) => Promise<void>;
}

const SETTINGS_TABS: { id: SettingsTabId; label: string; icon: typeof Globe }[] = [
  { id: 'monitoring', label: 'Monitoring', icon: Monitor },
  { id: 'general', label: 'General', icon: Globe },
  { id: 'notifications', label: 'Notifications', icon: Bell },
  { id: 'storage', label: 'Data & Storage', icon: Database },
  { id: 'about', label: 'About', icon: Info }
];

export function SettingsPage({
  metadata,
  modeStatus,
  modeBusy,
  hostAvailable,
  onChangeMonitoringMode
}: SettingsPageProps) {
  const [activeTab, setActiveTab] = useState<SettingsTabId>('monitoring');
  const [language, setLanguage] = useState<'en' | 'it'>('en');
  const [gpuOptIn, setGpuOptIn] = useState<boolean>(modeStatus?.activeGpuPollingOptIn ?? false);

  useEffect(() => {
    if (modeStatus) {
      setGpuOptIn(modeStatus.activeGpuPollingOptIn);
    }
  }, [modeStatus]);

  const activeMode = modeStatus?.activeMode ?? 'Standard';

  return (
    <>
      <PageHeader
        title="Settings"
        subtitle="Configure monitoring privilege mode, local preferences, and runtime information"
        rightSlot={
          <StatusBadge
            label={`Monitoring: ${activeMode}`}
            tone={activeMode === 'Advanced' ? 'normal' : 'accent'}
          />
        }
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

      {activeTab === 'monitoring' && (
        <>
          <section className="vergil-panel">
            <div className="vergil-panel-header" style={{ flexWrap: 'wrap' }}>
              <div>
                <h2 className="vergil-panel-title">Monitoring Mode &amp; Controlled Elevation</h2>
                <p style={{ margin: '2px 0 0', fontSize: '12px', color: 'var(--text-secondary)' }}>
                  WPF and WebView2 always run as standard user. Advanced Monitoring elevates exclusively through native Vergil.Launcher.
                </p>
              </div>
              <StatusBadge
                label={activeMode === 'Advanced' ? 'Advanced Active' : 'Standard (Default)'}
                tone={activeMode === 'Advanced' ? 'normal' : 'accent'}
              />
            </div>

            <div className="vergil-row-item">
              <div style={{ maxWidth: '640px' }}>
                <div className="vergil-row-title">Standard Monitoring (Default)</div>
                <div className="vergil-row-desc">
                  Strictly standard-user Windows APIs (CPU utilization/frequency, memory, passive DXGI/PDH GPU, storage I/O &amp; OS health, battery, network, read-only processes). No UAC prompt and no low-level drivers.
                </div>
              </div>
              <button
                type="button"
                className={`vergil-btn ${activeMode === 'Standard' ? 'vergil-btn-primary' : 'vergil-btn-secondary'}`}
                disabled={!hostAvailable || modeBusy || activeMode === 'Standard'}
                onClick={() => void onChangeMonitoringMode('Standard', false)}
              >
                {activeMode === 'Standard' ? 'Active' : 'Switch to Standard'}
              </button>
            </div>

            <div className="vergil-row-item">
              <div style={{ maxWidth: '640px' }}>
                <div className="vergil-row-title">Advanced Monitoring (UAC Elevated Helper)</div>
                <div className="vergil-row-desc">
                  Elevates via native Vergil.Launcher to start isolated Vergil.Elevated with a clean allowlisted environment over authenticated local IPC for SSD SMART/temperature (Windows Storage WMI + NVMe IOCTL), Defender status, and opt-in official GPU vendor telemetry (NVIDIA NVML / AMD ADL2).
                </div>
              </div>
              <button
                type="button"
                className={`vergil-btn ${activeMode === 'Advanced' ? 'vergil-btn-primary' : 'vergil-btn-secondary'}`}
                disabled={!hostAvailable || modeBusy}
                onClick={() => void onChangeMonitoringMode('Advanced', gpuOptIn)}
              >
                {modeBusy
                  ? 'Updating...'
                  : activeMode === 'Advanced'
                    ? 'Apply Options'
                    : 'Enable Advanced (UAC)'}
              </button>
            </div>

            <div className="vergil-row-item">
              <div style={{ maxWidth: '640px' }}>
                <div className="vergil-row-title">Opt-in: Allow Active GPU Vendor Polling (Advanced Mode)</div>
                <div className="vergil-row-desc">
                  Enables vendor GPU telemetry (temperature, clocks, power, fan) inside Vergil.Elevated. Disclosure: on hybrid multi-GPU laptops, active GPU queries may wake an inactive dedicated GPU even with D3 power-state checks.
                </div>
              </div>
              <input
                type="checkbox"
                checked={gpuOptIn}
                disabled={!hostAvailable || modeBusy}
                onChange={(e) => setGpuOptIn(e.target.checked)}
                aria-label="Allow active GPU vendor polling in Advanced Mode"
              />
            </div>

            {modeStatus && (
              <div
                className={`vergil-notice ${
                  modeStatus.elevationState === 'DeniedByUser' ||
                  modeStatus.elevationState === 'BlockedUntrustedLocation' ||
                  modeStatus.elevationState === 'Error'
                    ? 'warning'
                    : ''
                }`}
                style={{ marginTop: '12px', flexDirection: 'column', alignItems: 'flex-start', gap: '8px' }}
                role="status"
              >
                <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
                  <ShieldAlert size={15} color="#D29922" />
                  <strong style={{ fontSize: '12.5px' }}>{modeStatus.statusMessage}</strong>
                </div>
                <div style={{ display: 'flex', gap: '8px', flexWrap: 'wrap' }}>
                  <StatusBadge
                    label={`Trusted path: ${modeStatus.isTrustedDeploymentLocation ? 'Verified' : 'Not deployed'}`}
                    tone={modeStatus.isTrustedDeploymentLocation ? 'normal' : 'warning'}
                  />
                  <StatusBadge
                    label={
                      modeStatus.isPawnIoInstalled
                        ? `PawnIO: ${modeStatus.pawnIoVersion ?? 'Installed'}`
                        : 'PawnIO: Not installed'
                    }
                    tone={modeStatus.isPawnIoInstalled ? 'normal' : 'neutral'}
                  />
                  <StatusBadge
                    label={`Elevation: ${modeStatus.elevationState}`}
                    tone={modeStatus.elevationState === 'Connected' ? 'normal' : 'neutral'}
                  />
                </div>
                {modeStatus.missingPrerequisites.length > 0 && (
                  <ul style={{ margin: '2px 0 0', paddingLeft: '18px', fontSize: '12px', color: 'var(--text-secondary)' }}>
                    {modeStatus.missingPrerequisites.map((item, idx) => (
                      <li key={idx}>{item}</li>
                    ))}
                  </ul>
                )}
              </div>
            )}
          </section>

          <section className="vergil-panel">
            <div className="vergil-panel-header">
              <h2 className="vergil-panel-title">Sampling intervals</h2>
              <StatusBadge label="Active" tone="normal" />
            </div>
            <div className="vergil-row-item">
              <div>
                <div className="vergil-row-title">Live telemetry sampling interval</div>
                <div className="vergil-row-desc">Centralized non-overlapping sampling cadence for Dashboard and Hardware views.</div>
              </div>
              <span className="font-mono" style={{ color: 'var(--text-secondary)' }}>2s</span>
            </div>
          </section>
        </>
      )}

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
                <div className="vergil-row-desc">Optional Windows startup registration.</div>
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
          </section>
        </>
      )}

      {activeTab === 'notifications' && (
        <section className="vergil-panel">
          <div className="vergil-panel-header">
            <h2 className="vergil-panel-title">Thermal &amp; system alerts</h2>
            <StatusBadge label="Not implemented" tone="neutral" />
          </div>
          <div className="vergil-empty-state">
            Hardware-specific thermal alerting and notification history will be configured here after sensor persistence is implemented.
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
              <div className="vergil-row-title">Detailed retention (Planned)</div>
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
            <div className="vergil-metric-label" style={{ marginBottom: '8px' }}>Subsystem Status</div>
            {metadata.subsystems.length === 0 ? (
              <div className="vergil-empty-state">Running outside the WPF WebView2 host; subsystem metadata unavailable.</div>
            ) : (
              metadata.subsystems.map((sub) => (
                <div key={sub.subsystemKey} className="vergil-row-item">
                  <div>
                    <div className="vergil-row-title">{sub.displayName}</div>
                    <div className="vergil-row-desc">{sub.summary}</div>
                  </div>
                  <StatusBadge label={sub.state} tone={sub.state === 'Available' ? 'normal' : 'neutral'} />
                </div>
              ))
            )}
          </div>
        </section>
      )}

      <div
        className="vergil-panel"
        style={{ display: 'flex', alignItems: 'center', gap: '10px', padding: '12px 14px', fontSize: '12.5px' }}
      >
        <ShieldCheck size={16} color="#3FB950" />
        <span>Local-first architecture: zero external telemetry, standard-user UI host, and opt-in controlled elevation only.</span>
      </div>
    </>
  );
}
