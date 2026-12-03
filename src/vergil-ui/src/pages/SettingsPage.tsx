import { useCallback, useEffect, useState } from 'react';
import {
  AlertTriangle,
  Bell,
  CheckCircle2,
  Database,
  Info,
  RefreshCw,
  Shield,
  SlidersHorizontal,
  Trash2
} from 'lucide-react';
import type { ApplicationMetadata } from '../types/vergil';
import type {
  AppLanguage,
  AppSettingsUpdateRequest,
  ClearDataResult,
  MonitoringIntervalSeconds,
  MonitoringMode,
  MonitoringModeStatus,
  NotificationSettings,
  SettingsStatePayload,
  StorageStatistics,
  UnitSystem
} from '../types/telemetry';
import { clearStorageData, requestStorageStatistics } from '../services/hostBridge';
import { useI18n } from '../i18n/I18nContext';
import { StatusBadge } from '../components/StatusBadge';
import { AccessibleModalDialog } from '../components/AccessibleModalDialog';

type SettingsTab = 'general' | 'monitoring' | 'notifications' | 'storage' | 'about';

interface SettingsPageProps {
  metadata: ApplicationMetadata;
  modeStatus: MonitoringModeStatus | null;
  modeBusy: boolean;
  hostAvailable: boolean;
  settingsState: SettingsStatePayload;
  settingsBusy: boolean;
  settingsError: string | null;
  onUpdateSettings: (patch: AppSettingsUpdateRequest) => Promise<boolean>;
  onChangeMonitoringMode: (mode: MonitoringMode, allowActiveGpuPolling: boolean) => void;
  onStorageCleared?: () => void;
}

export function SettingsPage({
  metadata,
  modeStatus,
  modeBusy,
  hostAvailable,
  settingsState,
  settingsBusy,
  settingsError,
  onUpdateSettings,
  onChangeMonitoringMode,
  onStorageCleared
}: SettingsPageProps) {
  const { t, formatBytesCompact, formatNumber, formatDateTime } = useI18n();
  const [activeTab, setActiveTab] = useState<SettingsTab>('general');
  const [allowGpuPolling, setAllowGpuPolling] = useState<boolean>(
    modeStatus?.activeGpuPollingOptIn ?? false
  );
  const [showAdvancedConfirm, setShowAdvancedConfirm] = useState(false);

  // Notification draft form
  const [notifDraft, setNotifDraft] = useState<NotificationSettings>(settingsState.settings.notifications);
  const [notifSavedBanner, setNotifSavedBanner] = useState(false);

  // Data & Storage state
  const [storageStats, setStorageStats] = useState<StorageStatistics | null>(null);
  const [storageLoading, setStorageLoading] = useState(false);
  const [pendingClearTarget, setPendingClearTarget] = useState<'telemetry' | 'activity' | null>(null);
  const [clearBusy, setClearBusy] = useState(false);
  const [clearFeedback, setClearFeedback] = useState<ClearDataResult | null>(null);

  useEffect(() => {
    setNotifDraft(settingsState.settings.notifications);
  }, [settingsState.settings.notifications]);

  useEffect(() => {
    if (modeStatus) {
      setAllowGpuPolling(modeStatus.activeGpuPollingOptIn);
    }
  }, [modeStatus]);

  const loadStorageStats = useCallback(async () => {
    if (!hostAvailable) return;
    setStorageLoading(true);
    try {
      const stats = await requestStorageStatistics();
      if (stats) {
        setStorageStats(stats);
      }
    } finally {
      setStorageLoading(false);
    }
  }, [hostAvailable]);

  useEffect(() => {
    if (activeTab === 'storage' && hostAvailable) {
      void loadStorageStats();
    }
  }, [activeTab, hostAvailable, loadStorageStats]);

  const handleConfirmClear = async () => {
    if (!pendingClearTarget || !hostAvailable) return;
    setClearBusy(true);
    setClearFeedback(null);
    try {
      const res = await clearStorageData(pendingClearTarget, true);
      if (res) {
        setClearFeedback(res);
      }
      await loadStorageStats();
      onStorageCleared?.();
    } finally {
      setClearBusy(false);
      setPendingClearTarget(null);
    }
  };

  const handleSaveNotifications = async () => {
    setNotifSavedBanner(false);
    const ok = await onUpdateSettings({ notifications: notifDraft });
    if (ok) {
      setNotifSavedBanner(true);
      window.setTimeout(() => setNotifSavedBanner(false), 2500);
    }
  };

  const { settings, startupStatus } = settingsState;
  const isAdvanced = modeStatus?.activeMode === 'Advanced';
  const filteredPrereqs = (modeStatus?.missingPrerequisites ?? []).filter(
    (msg) => !msg.toLowerCase().includes('pawnio')
  );

  const tabs: { id: SettingsTab; label: string }[] = [
    { id: 'general', label: t('settings.tab.general') },
    { id: 'monitoring', label: t('settings.tab.monitoring') },
    { id: 'notifications', label: t('settings.tab.notifications') },
    { id: 'storage', label: t('settings.tab.storage') },
    { id: 'about', label: t('settings.tab.about') }
  ];

  return (
    <div className="vergil-page">
      <div className="vergil-page-header">
        <div>
          <h1 className="vergil-page-title">{t('settings.title')}</h1>
          <p className="vergil-page-subtitle">{t('settings.subtitle')}</p>
        </div>
        {settingsBusy && <StatusBadge label={t('settings.saving')} tone="accent" />}
      </div>

      {settingsState.warningMessage && (
        <div
          className="vergil-panel"
          style={{
            borderColor: 'rgba(210, 153, 34, 0.45)',
            background: 'rgba(210, 153, 34, 0.08)',
            display: 'flex',
            alignItems: 'center',
            gap: '10px',
            fontSize: '12.5px'
          }}
        >
          <AlertTriangle size={16} color="#D29922" />
          <span>
            {settingsState.recoveredFromCorruption
              ? t('settings.recoveredBanner', { warning: settingsState.warningMessage })
              : settingsState.warningMessage}
          </span>
        </div>
      )}

      {settingsError && (
        <div
          className="vergil-panel"
          style={{
            borderColor: 'rgba(248, 81, 73, 0.45)',
            background: 'rgba(248, 81, 73, 0.08)',
            display: 'flex',
            alignItems: 'center',
            gap: '10px',
            fontSize: '12.5px'
          }}
        >
          <AlertTriangle size={16} color="#F85149" />
          <span>{settingsError}</span>
        </div>
      )}

      <div className="vergil-tabs" role="tablist" aria-label={t('settings.title')}>
        {tabs.map((tab) => (
          <button
            key={tab.id}
            type="button"
            role="tab"
            aria-selected={activeTab === tab.id}
            className={`vergil-tab ${activeTab === tab.id ? 'active' : ''}`}
            onClick={() => setActiveTab(tab.id)}
          >
            {tab.label}
          </button>
        ))}
      </div>

      {/* GENERAL TAB */}
      {activeTab === 'general' && (
        <div style={{ display: 'flex', flexDirection: 'column', gap: '16px' }}>
          <section className="vergil-panel">
            <div className="vergil-panel-header">
              <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                <SlidersHorizontal size={15} color="#58A6FF" />
                <span className="vergil-panel-title">{t('settings.general.localizationTitle')}</span>
              </div>
              <StatusBadge label={settings.language.toUpperCase()} tone="accent" />
            </div>
            <p style={{ margin: '0 0 14px', fontSize: '12.5px', color: 'var(--text-secondary)', lineHeight: 1.5 }}>
              {t('settings.general.localizationDesc')}
            </p>

            <div className="vergil-grid-2" style={{ gap: '14px' }}>
              <div className="vergil-subpanel">
                <label
                  htmlFor="vergil-language-select"
                  style={{ display: 'block', fontSize: '12.5px', fontWeight: 600, marginBottom: '6px' }}
                >
                  {t('settings.general.language')}
                </label>
                <select
                  id="vergil-language-select"
                  className="vergil-input"
                  style={{ width: '100%' }}
                  value={settings.language}
                  disabled={settingsBusy}
                  onChange={(e) => void onUpdateSettings({ language: e.target.value as AppLanguage })}
                >
                  <option value="en">English (Default)</option>
                  <option value="it">Italiano</option>
                </select>
                <p style={{ margin: '8px 0 0', fontSize: '11.5px', color: 'var(--text-secondary)', lineHeight: 1.45 }}>
                  {t('settings.general.languageHint')}
                </p>
              </div>

              <div className="vergil-subpanel">
                <label
                  htmlFor="vergil-units-select"
                  style={{ display: 'block', fontSize: '12.5px', fontWeight: 600, marginBottom: '6px' }}
                >
                  {t('settings.general.units')}
                </label>
                <select
                  id="vergil-units-select"
                  className="vergil-input"
                  style={{ width: '100%' }}
                  value={settings.unitSystem}
                  disabled={settingsBusy}
                  onChange={(e) => void onUpdateSettings({ unitSystem: e.target.value as UnitSystem })}
                >
                  <option value="binary">{t('settings.general.unitsBinary')}</option>
                  <option value="decimal">{t('settings.general.unitsDecimal')}</option>
                </select>
                <p style={{ margin: '8px 0 0', fontSize: '11.5px', color: 'var(--text-secondary)', lineHeight: 1.45 }}>
                  {t('settings.general.unitsHint')}
                </p>
              </div>
            </div>
          </section>

          <section className="vergil-panel">
            <div className="vergil-panel-header">
              <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                <Shield size={15} color="#58A6FF" />
                <span className="vergil-panel-title">{t('settings.general.desktopTitle')}</span>
              </div>
              <StatusBadge label={t('common.standardUser')} tone="normal" />
            </div>
            <p style={{ margin: '0 0 14px', fontSize: '12.5px', color: 'var(--text-secondary)', lineHeight: 1.5 }}>
              {t('settings.general.desktopDesc')}
            </p>

            <div style={{ display: 'flex', flexDirection: 'column', gap: '12px' }}>
              <label
                className="vergil-subpanel"
                style={{
                  display: 'flex',
                  alignItems: 'flex-start',
                  justifyContent: 'space-between',
                  gap: '12px',
                  cursor: startupStatus.isCurrentPathEligible || settings.startWithWindows ? 'pointer' : 'not-allowed',
                  opacity: startupStatus.isCurrentPathEligible || settings.startWithWindows ? 1 : 0.72
                }}
              >
                <div>
                  <div style={{ fontSize: '13px', fontWeight: 600 }}>{t('settings.general.startWithWindows')}</div>
                  <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)', marginTop: '3px', lineHeight: 1.45 }}>
                    {t('settings.general.startWithWindowsHint')}
                  </div>
                </div>
                <input
                  type="checkbox"
                  checked={settings.startWithWindows}
                  disabled={settingsBusy || (!startupStatus.isCurrentPathEligible && !settings.startWithWindows)}
                  onChange={(e) => void onUpdateSettings({ startWithWindows: e.target.checked })}
                  style={{ marginTop: '3px', width: '16px', height: '16px' }}
                />
              </label>

              {hostAvailable && (
                <div
                  style={{
                    fontSize: '11.5px',
                    padding: '8px 10px',
                    borderRadius: '6px',
                    background: startupStatus.isCurrentPathEligible
                      ? 'rgba(63, 185, 80, 0.08)'
                      : 'rgba(210, 153, 34, 0.08)',
                    border: `1px solid ${
                      startupStatus.isCurrentPathEligible
                        ? 'rgba(63, 185, 80, 0.3)'
                        : 'rgba(210, 153, 34, 0.35)'
                    }`,
                    color: 'var(--text-secondary)',
                    lineHeight: 1.45
                  }}
                >
                  {startupStatus.isCurrentPathEligible
                    ? t('settings.general.startupEligible', { path: startupStatus.currentExecutablePath })
                    : t('settings.general.startupIneligible', {
                        reason: startupStatus.ineligibleReason ?? startupStatus.currentExecutablePath
                      })}
                </div>
              )}

              <label
                className="vergil-subpanel"
                style={{ display: 'flex', alignItems: 'flex-start', justifyContent: 'space-between', gap: '12px', cursor: 'pointer' }}
              >
                <div>
                  <div style={{ fontSize: '13px', fontWeight: 600 }}>{t('settings.general.startMinimized')}</div>
                  <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)', marginTop: '3px', lineHeight: 1.45 }}>
                    {t('settings.general.startMinimizedHint')}
                  </div>
                </div>
                <input
                  type="checkbox"
                  checked={settings.startMinimized}
                  disabled={settingsBusy}
                  onChange={(e) => void onUpdateSettings({ startMinimized: e.target.checked })}
                  style={{ marginTop: '3px', width: '16px', height: '16px' }}
                />
              </label>

              <label
                className="vergil-subpanel"
                style={{ display: 'flex', alignItems: 'flex-start', justifyContent: 'space-between', gap: '12px', cursor: 'pointer' }}
              >
                <div>
                  <div style={{ fontSize: '13px', fontWeight: 600 }}>{t('settings.general.minimizeToTray')}</div>
                  <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)', marginTop: '3px', lineHeight: 1.45 }}>
                    {t('settings.general.minimizeToTrayHint')}
                  </div>
                </div>
                <input
                  type="checkbox"
                  checked={settings.minimizeToTrayOnClose}
                  disabled={settingsBusy}
                  onChange={(e) => void onUpdateSettings({ minimizeToTrayOnClose: e.target.checked })}
                  style={{ marginTop: '3px', width: '16px', height: '16px' }}
                />
              </label>

              <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)', display: 'flex', alignItems: 'center', gap: '6px' }}>
                <Info size={13} color="#58A6FF" />
                <span>{t('settings.general.startupNeverElevates')}</span>
              </div>
            </div>
          </section>
        </div>
      )}

      {/* MONITORING TAB */}
      {activeTab === 'monitoring' && (
        <div style={{ display: 'flex', flexDirection: 'column', gap: '16px' }}>
          <section className="vergil-panel">
            <div className="vergil-panel-header">
              <span className="vergil-panel-title">{t('settings.monitoring.intervalTitle')}</span>
              <StatusBadge label={`${settings.monitoringIntervalSeconds}s`} tone="accent" />
            </div>
            <p style={{ margin: '0 0 12px', fontSize: '12.5px', color: 'var(--text-secondary)', lineHeight: 1.5 }}>
              {t('settings.monitoring.intervalDesc')}
            </p>
            <div style={{ display: 'flex', alignItems: 'center', gap: '10px', flexWrap: 'wrap' }}>
              <label htmlFor="vergil-interval-select" style={{ fontSize: '12.5px', fontWeight: 600 }}>
                {t('settings.monitoring.intervalLabel')}:
              </label>
              <select
                id="vergil-interval-select"
                className="vergil-input"
                value={settings.monitoringIntervalSeconds}
                disabled={settingsBusy}
                onChange={(e) =>
                  void onUpdateSettings({
                    monitoringIntervalSeconds: Number(e.target.value) as MonitoringIntervalSeconds
                  })
                }
              >
                <option value={2}>{t('settings.monitoring.interval2s')}</option>
                <option value={5}>{t('settings.monitoring.interval5s')}</option>
                <option value={10}>{t('settings.monitoring.interval10s')}</option>
              </select>
            </div>
          </section>

          <section className="vergil-panel">
            <div className="vergil-panel-header">
              <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                <Shield size={15} color="#58A6FF" />
                <span className="vergil-panel-title">{t('settings.monitoring.modeTitle')}</span>
              </div>
              <StatusBadge
                label={isAdvanced ? t('common.advancedMode') : t('common.standardMode')}
                tone={isAdvanced ? 'accent' : 'normal'}
              />
            </div>

            <p style={{ margin: '0 0 14px', fontSize: '12.5px', color: 'var(--text-secondary)', lineHeight: 1.5 }}>
              {t('settings.monitoring.modeDesc')}
            </p>

            <div className="vergil-grid-2" style={{ gap: '12px', marginBottom: '14px' }}>
              <div
                className="vergil-subpanel"
                style={{ borderColor: !isAdvanced ? 'rgba(88, 166, 255, 0.45)' : undefined }}
              >
                <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', marginBottom: '6px' }}>
                  <span style={{ fontWeight: 600, fontSize: '13px' }}>{t('settings.monitoring.standardTitle')}</span>
                  {!isAdvanced && <StatusBadge label={t('common.enabled')} tone="normal" />}
                </div>
                <p style={{ margin: 0, fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.45 }}>
                  {t('settings.monitoring.standardDesc')}
                </p>
              </div>

              <div
                className="vergil-subpanel"
                style={{ borderColor: isAdvanced ? 'rgba(88, 166, 255, 0.45)' : undefined }}
              >
                <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', marginBottom: '6px' }}>
                  <span style={{ fontWeight: 600, fontSize: '13px' }}>{t('settings.monitoring.advancedTitle')}</span>
                  {isAdvanced && <StatusBadge label={t('common.elevated')} tone="accent" />}
                </div>
                <p style={{ margin: 0, fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.45 }}>
                  {t('settings.monitoring.advancedDesc')}
                </p>
              </div>
            </div>

            <label
              style={{
                display: 'flex',
                alignItems: 'flex-start',
                gap: '10px',
                marginBottom: '14px',
                fontSize: '12px',
                color: 'var(--text-secondary)',
                cursor: 'pointer'
              }}
            >
              <input
                type="checkbox"
                checked={allowGpuPolling}
                onChange={(e) => {
                  const next = e.target.checked;
                  setAllowGpuPolling(next);
                  if (isAdvanced) {
                    onChangeMonitoringMode('Advanced', next);
                  }
                }}
                style={{ marginTop: '2px' }}
              />
              <div>
                <div style={{ color: 'var(--text-primary)', fontWeight: 500 }}>
                  {t('settings.monitoring.activeGpuPolling')}
                </div>
                <div style={{ marginTop: '2px' }}>{t('settings.monitoring.activeGpuPollingHint')}</div>
              </div>
            </label>

            {modeStatus?.statusMessage && (
              <div
                style={{
                  fontSize: '12px',
                  color: 'var(--text-secondary)',
                  padding: '8px 10px',
                  borderRadius: '6px',
                  background: 'rgba(139, 148, 158, 0.08)',
                  marginBottom: '12px'
                }}
              >
                {modeStatus.statusMessage}
              </div>
            )}

            {filteredPrereqs.length > 0 && (
              <div
                style={{
                  fontSize: '12px',
                  padding: '10px',
                  borderRadius: '6px',
                  background: 'rgba(210, 153, 34, 0.08)',
                  border: '1px solid rgba(210, 153, 34, 0.35)',
                  marginBottom: '12px',
                  display: 'flex',
                  flexDirection: 'column',
                  gap: '4px'
                }}
              >
                {filteredPrereqs.map((item, idx) => (
                  <div key={idx} style={{ color: 'var(--text-secondary)' }}>
                    • {item}
                  </div>
                ))}
              </div>
            )}

            <div style={{ display: 'flex', gap: '10px', flexWrap: 'wrap' }}>
              {isAdvanced ? (
                <button
                  type="button"
                  className="vergil-btn"
                  disabled={!hostAvailable || modeBusy}
                  onClick={() => onChangeMonitoringMode('Standard', false)}
                >
                  {modeBusy ? t('settings.monitoring.switching') : t('settings.monitoring.switchStandard')}
                </button>
              ) : (
                <button
                  type="button"
                  className="vergil-btn vergil-btn-primary"
                  disabled={!hostAvailable || modeBusy}
                  onClick={() => setShowAdvancedConfirm(true)}
                >
                  {modeBusy ? t('settings.monitoring.switching') : t('settings.monitoring.enableAdvanced')}
                </button>
              )}
            </div>
          </section>

          <section className="vergil-panel">
            <div className="vergil-panel-header">
              <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                <Info size={15} color="#58A6FF" />
                <span className="vergil-panel-title">{t('settings.monitoring.sensorNoteTitle')}</span>
              </div>
            </div>
            <p style={{ margin: 0, fontSize: '12.5px', color: 'var(--text-secondary)', lineHeight: 1.55 }}>
              {t('settings.monitoring.sensorNoteBody')}
            </p>
          </section>
        </div>
      )}

      {/* NOTIFICATIONS TAB */}
      {activeTab === 'notifications' && (
        <section className="vergil-panel" style={{ display: 'flex', flexDirection: 'column', gap: '14px' }}>
          <div className="vergil-panel-header">
            <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
              <Bell size={15} color="#58A6FF" />
              <span className="vergil-panel-title">{t('settings.notifications.masterTitle')}</span>
            </div>
            <StatusBadge
              label={notifDraft.enabled ? t('common.enabled') : t('common.disabled')}
              tone={notifDraft.enabled ? 'normal' : 'neutral'}
            />
          </div>

          <p style={{ margin: 0, fontSize: '12.5px', color: 'var(--text-secondary)', lineHeight: 1.5 }}>
            {t('settings.notifications.masterDesc')}
          </p>

          <div
            style={{
              fontSize: '12px',
              padding: '10px 12px',
              borderRadius: '8px',
              background: 'rgba(88, 166, 255, 0.08)',
              border: '1px solid rgba(88, 166, 255, 0.28)',
              color: 'var(--text-secondary)',
              lineHeight: 1.5
            }}
          >
            {t('settings.notifications.disclaimer')}
          </div>

          <label
            className="vergil-subpanel"
            style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', cursor: 'pointer' }}
          >
            <span style={{ fontSize: '13px', fontWeight: 600 }}>{t('settings.notifications.enableAll')}</span>
            <input
              type="checkbox"
              checked={notifDraft.enabled}
              onChange={(e) => setNotifDraft({ ...notifDraft, enabled: e.target.checked })}
              style={{ width: '16px', height: '16px' }}
            />
          </label>

          <div
            style={{
              display: 'grid',
              gridTemplateColumns: 'repeat(auto-fit, minmax(280px, 1fr))',
              gap: '12px',
              opacity: notifDraft.enabled ? 1 : 0.55
            }}
          >
            <div className="vergil-subpanel" style={{ display: 'flex', flexDirection: 'column', gap: '8px' }}>
              <label style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', fontSize: '12.5px', fontWeight: 500 }}>
                <span>{t('settings.notifications.cpuTemp')}</span>
                <input
                  type="checkbox"
                  disabled={!notifDraft.enabled}
                  checked={notifDraft.cpuTempEnabled}
                  onChange={(e) => setNotifDraft({ ...notifDraft, cpuTempEnabled: e.target.checked })}
                />
              </label>
              <input
                type="number"
                className="vergil-input"
                min={55}
                max={105}
                disabled={!notifDraft.enabled || !notifDraft.cpuTempEnabled}
                value={notifDraft.cpuTempThresholdC}
                onChange={(e) =>
                  setNotifDraft({ ...notifDraft, cpuTempThresholdC: Number(e.target.value) || 85 })
                }
              />
            </div>

            <div className="vergil-subpanel" style={{ display: 'flex', flexDirection: 'column', gap: '8px' }}>
              <label style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', fontSize: '12.5px', fontWeight: 500 }}>
                <span>{t('settings.notifications.gpuTemp')}</span>
                <input
                  type="checkbox"
                  disabled={!notifDraft.enabled}
                  checked={notifDraft.gpuTempEnabled}
                  onChange={(e) => setNotifDraft({ ...notifDraft, gpuTempEnabled: e.target.checked })}
                />
              </label>
              <input
                type="number"
                className="vergil-input"
                min={55}
                max={105}
                disabled={!notifDraft.enabled || !notifDraft.gpuTempEnabled}
                value={notifDraft.gpuTempThresholdC}
                onChange={(e) =>
                  setNotifDraft({ ...notifDraft, gpuTempThresholdC: Number(e.target.value) || 85 })
                }
              />
            </div>

            <div className="vergil-subpanel" style={{ display: 'flex', flexDirection: 'column', gap: '8px' }}>
              <label style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', fontSize: '12.5px', fontWeight: 500 }}>
                <span>{t('settings.notifications.ssdTemp')}</span>
                <input
                  type="checkbox"
                  disabled={!notifDraft.enabled}
                  checked={notifDraft.ssdTempEnabled}
                  onChange={(e) => setNotifDraft({ ...notifDraft, ssdTempEnabled: e.target.checked })}
                />
              </label>
              <input
                type="number"
                className="vergil-input"
                min={45}
                max={85}
                disabled={!notifDraft.enabled || !notifDraft.ssdTempEnabled}
                value={notifDraft.ssdTempThresholdC}
                onChange={(e) =>
                  setNotifDraft({ ...notifDraft, ssdTempThresholdC: Number(e.target.value) || 60 })
                }
              />
            </div>

            <div className="vergil-subpanel" style={{ display: 'flex', flexDirection: 'column', gap: '8px' }}>
              <label style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', fontSize: '12.5px', fontWeight: 500 }}>
                <span>{t('settings.notifications.lowDisk')}</span>
                <input
                  type="checkbox"
                  disabled={!notifDraft.enabled}
                  checked={notifDraft.lowDiskSpaceEnabled}
                  onChange={(e) => setNotifDraft({ ...notifDraft, lowDiskSpaceEnabled: e.target.checked })}
                />
              </label>
              <input
                type="number"
                className="vergil-input"
                min={3}
                max={40}
                disabled={!notifDraft.enabled || !notifDraft.lowDiskSpaceEnabled}
                value={notifDraft.lowDiskSpaceThresholdPercent}
                onChange={(e) =>
                  setNotifDraft({ ...notifDraft, lowDiskSpaceThresholdPercent: Number(e.target.value) || 10 })
                }
              />
            </div>

            <div className="vergil-subpanel" style={{ display: 'flex', flexDirection: 'column', gap: '8px' }}>
              <label style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', fontSize: '12.5px', fontWeight: 500 }}>
                <span>{t('settings.notifications.lowBattery')}</span>
                <input
                  type="checkbox"
                  disabled={!notifDraft.enabled}
                  checked={notifDraft.lowBatteryEnabled}
                  onChange={(e) => setNotifDraft({ ...notifDraft, lowBatteryEnabled: e.target.checked })}
                />
              </label>
              <input
                type="number"
                className="vergil-input"
                min={5}
                max={50}
                disabled={!notifDraft.enabled || !notifDraft.lowBatteryEnabled}
                value={notifDraft.lowBatteryThresholdPercent}
                onChange={(e) =>
                  setNotifDraft({ ...notifDraft, lowBatteryThresholdPercent: Number(e.target.value) || 20 })
                }
              />
              <span style={{ fontSize: '11px', color: 'var(--text-secondary)' }}>
                {t('settings.notifications.lowBatteryHint')}
              </span>
            </div>

            <div className="vergil-subpanel" style={{ display: 'flex', flexDirection: 'column', gap: '8px' }}>
              <label htmlFor="vergil-cooldown-input" style={{ fontSize: '12.5px', fontWeight: 500 }}>
                {t('settings.notifications.cooldown')} (s)
              </label>
              <input
                id="vergil-cooldown-input"
                type="number"
                className="vergil-input"
                min={60}
                max={3600}
                step={30}
                disabled={!notifDraft.enabled}
                value={notifDraft.cooldownSeconds}
                onChange={(e) =>
                  setNotifDraft({ ...notifDraft, cooldownSeconds: Number(e.target.value) || 300 })
                }
              />
              <span style={{ fontSize: '11px', color: 'var(--text-secondary)' }}>
                {t('settings.notifications.cooldownHint')}
              </span>
            </div>
          </div>

          <div style={{ display: 'flex', flexDirection: 'column', gap: '8px', opacity: notifDraft.enabled ? 1 : 0.55 }}>
            <label className="vergil-subpanel" style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', cursor: 'pointer' }}>
              <span style={{ fontSize: '12.5px' }}>{t('settings.notifications.smartWarnings')}</span>
              <input
                type="checkbox"
                disabled={!notifDraft.enabled}
                checked={notifDraft.smartWarningsEnabled}
                onChange={(e) => setNotifDraft({ ...notifDraft, smartWarningsEnabled: e.target.checked })}
              />
            </label>
            <label className="vergil-subpanel" style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', cursor: 'pointer' }}>
              <span style={{ fontSize: '12.5px' }}>{t('settings.notifications.monitoringErrors')}</span>
              <input
                type="checkbox"
                disabled={!notifDraft.enabled}
                checked={notifDraft.monitoringErrorsEnabled}
                onChange={(e) => setNotifDraft({ ...notifDraft, monitoringErrorsEnabled: e.target.checked })}
              />
            </label>
            <label className="vergil-subpanel" style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', cursor: 'pointer' }}>
              <span style={{ fontSize: '12.5px' }}>{t('settings.notifications.operations')}</span>
              <input
                type="checkbox"
                disabled={!notifDraft.enabled}
                checked={notifDraft.operationCompletionsEnabled}
                onChange={(e) => setNotifDraft({ ...notifDraft, operationCompletionsEnabled: e.target.checked })}
              />
            </label>
          </div>

          <div style={{ display: 'flex', alignItems: 'center', gap: '12px' }}>
            <button
              type="button"
              className="vergil-btn vergil-btn-primary"
              disabled={settingsBusy}
              onClick={() => void handleSaveNotifications()}
            >
              {settingsBusy ? t('settings.saving') : t('settings.notifications.saveButton')}
            </button>
            {notifSavedBanner && (
              <span style={{ display: 'inline-flex', alignItems: 'center', gap: '5px', fontSize: '12px', color: '#3FB950' }}>
                <CheckCircle2 size={14} />
                {t('common.saved')}
              </span>
            )}
          </div>
        </section>
      )}

      {/* DATA & STORAGE TAB */}
      {activeTab === 'storage' && (
        <section className="vergil-panel" style={{ display: 'flex', flexDirection: 'column', gap: '14px' }}>
          <div className="vergil-panel-header">
            <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
              <Database size={15} color="#58A6FF" />
              <span className="vergil-panel-title">{t('settings.storage.title')}</span>
            </div>
            <button
              type="button"
              className="vergil-btn"
              disabled={!hostAvailable || storageLoading}
              onClick={() => void loadStorageStats()}
            >
              <RefreshCw size={13} />
              <span>{t('common.refresh')}</span>
            </button>
          </div>

          <p style={{ margin: 0, fontSize: '12.5px', color: 'var(--text-secondary)', lineHeight: 1.5 }}>
            {t('settings.storage.desc')}
          </p>

          {!hostAvailable ? (
            <div style={{ fontSize: '12.5px', color: 'var(--text-secondary)' }}>{t('common.desktopHostRequired')}</div>
          ) : storageStats ? (
            <>
              <div className="vergil-grid-4" style={{ gap: '10px' }}>
                <div className="vergil-subpanel">
                  <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>{t('settings.storage.health')}</div>
                  <div style={{ marginTop: '6px' }}>
                    <StatusBadge
                      label={storageStats.isHealthy ? t('settings.storage.healthy') : t('settings.storage.degraded')}
                      tone={storageStats.isHealthy ? 'normal' : 'warning'}
                    />
                  </div>
                </div>
                <div className="vergil-subpanel">
                  <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>{t('settings.storage.dbSize')}</div>
                  <div style={{ fontSize: '15px', fontWeight: 600, marginTop: '4px' }} className="font-mono tabular-nums">
                    {formatBytesCompact(storageStats.databaseSizeBytes)}
                  </div>
                </div>
                <div className="vergil-subpanel">
                  <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>{t('settings.storage.retention')}</div>
                  <div style={{ fontSize: '13px', fontWeight: 600, marginTop: '5px' }}>
                    {t('settings.storage.retentionValue', {
                      telemetryDays: storageStats.telemetryRetentionDays,
                      activityDays: storageStats.activityRetentionDays
                    })}
                  </div>
                </div>
                <div className="vergil-subpanel">
                  <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>{t('settings.storage.schema')}</div>
                  <div style={{ fontSize: '13px', fontWeight: 600, marginTop: '5px' }} className="font-mono">
                    v{storageStats.schemaVersion} · {storageStats.journalMode}
                  </div>
                </div>
              </div>

              <div className="vergil-grid-2" style={{ gap: '10px' }}>
                <div className="vergil-subpanel">
                  <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>{t('settings.storage.telemetrySamples')}</div>
                  <div style={{ fontSize: '15px', fontWeight: 600, marginTop: '4px' }} className="font-mono tabular-nums">
                    {formatNumber(storageStats.telemetrySampleCount, 0)}
                    <span style={{ fontSize: '11.5px', fontWeight: 400, color: 'var(--text-secondary)', marginLeft: '8px' }}>
                      ({formatNumber(storageStats.telemetryTickCount, 0)} {t('settings.storage.telemetryTicks')})
                    </span>
                  </div>
                  <div style={{ fontSize: '11px', color: 'var(--text-muted)', marginTop: '4px' }}>
                    {t('settings.storage.telemetrySpan')}:{' '}
                    {storageStats.oldestTelemetryUtc && storageStats.newestTelemetryUtc
                      ? `${formatDateTime(storageStats.oldestTelemetryUtc)} → ${formatDateTime(storageStats.newestTelemetryUtc)}`
                      : t('common.none')}
                  </div>
                </div>

                <div className="vergil-subpanel">
                  <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>{t('settings.storage.activityEvents')}</div>
                  <div style={{ fontSize: '15px', fontWeight: 600, marginTop: '4px' }} className="font-mono tabular-nums">
                    {formatNumber(storageStats.activityEventCount, 0)}
                  </div>
                  <div style={{ fontSize: '11px', color: 'var(--text-muted)', marginTop: '4px' }}>
                    {t('settings.storage.activitySpan')}:{' '}
                    {storageStats.oldestActivityUtc && storageStats.newestActivityUtc
                      ? `${formatDateTime(storageStats.oldestActivityUtc)} → ${formatDateTime(storageStats.newestActivityUtc)}`
                      : t('common.none')}
                  </div>
                </div>

                <div className="vergil-subpanel" style={{ gridColumn: '1 / -1' }}>
                  <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>{t('settings.storage.dbPath')}</div>
                  <div style={{ fontSize: '12px', fontFamily: 'var(--font-mono)', wordBreak: 'break-all', marginTop: '4px' }}>
                    {storageStats.databasePath}
                  </div>
                </div>
              </div>

              {clearFeedback && (
                <div
                  className={`vergil-notice ${clearFeedback.cleared ? '' : 'warning'}`}
                  role="status"
                >
                  <span>{clearFeedback.message}</span>
                </div>
              )}

              <div className="vergil-subpanel" style={{ display: 'flex', flexDirection: 'column', gap: '10px', borderColor: 'rgba(248, 81, 73, 0.35)' }}>
                <div style={{ display: 'flex', alignItems: 'center', gap: '8px', fontSize: '12px', color: '#FFA198' }}>
                  <AlertTriangle size={14} color="#F85149" />
                  <span>{t('settings.storage.destructiveWarning')}</span>
                </div>
                <div style={{ display: 'flex', gap: '10px', flexWrap: 'wrap' }}>
                  <button
                    type="button"
                    className="vergil-btn vergil-btn-danger"
                    disabled={clearBusy}
                    onClick={() => setPendingClearTarget('telemetry')}
                  >
                    <Trash2 size={13} />
                    <span>{t('settings.storage.clearTelemetry')}</span>
                  </button>
                  <button
                    type="button"
                    className="vergil-btn vergil-btn-danger"
                    disabled={clearBusy}
                    onClick={() => setPendingClearTarget('activity')}
                  >
                    <Trash2 size={13} />
                    <span>{t('settings.storage.clearActivity')}</span>
                  </button>
                </div>
              </div>
            </>
          ) : (
            <div style={{ fontSize: '12.5px', color: 'var(--text-secondary)' }}>{t('common.loading')}</div>
          )}
        </section>
      )}

      {/* ABOUT TAB */}
      {activeTab === 'about' && (
        <div style={{ display: 'flex', flexDirection: 'column', gap: '14px' }}>
          <section className="vergil-panel">
            <div className="vergil-panel-header">
              <span className="vergil-panel-title">{t('settings.about.title')}</span>
              <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
                <StatusBadge label="v0.1.0-alpha" tone="accent" />
                <StatusBadge label={t('settings.about.signingNotice')} tone="warning" />
              </div>
            </div>

            <div className="vergil-grid-2" style={{ gap: '10px', marginBottom: '14px' }}>
              <div className="vergil-subpanel">
                <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>{t('settings.about.version')}</div>
                <div style={{ fontSize: '14px', fontWeight: 600, marginTop: '3px' }} className="font-mono">0.1.0-alpha</div>
              </div>
              <div className="vergil-subpanel">
                <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>{t('settings.about.runtime')}</div>
                <div style={{ fontSize: '14px', fontWeight: 600, marginTop: '3px' }}>{metadata.hostRuntime}</div>
              </div>
              <div className="vergil-subpanel" style={{ gridColumn: '1 / -1' }}>
                <div style={{ fontSize: '11.5px', color: 'var(--text-secondary)' }}>{t('settings.about.stage')}</div>
                <div style={{ fontSize: '13.5px', fontWeight: 600, marginTop: '3px' }}>{metadata.milestoneStage}</div>
              </div>
            </div>

            <div style={{ display: 'flex', flexDirection: 'column', gap: '12px' }}>
              <div className="vergil-subpanel">
                <div style={{ fontSize: '12.5px', fontWeight: 600, marginBottom: '4px' }}>
                  {t('settings.about.architectureTitle')}
                </div>
                <p style={{ margin: 0, fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.55 }}>
                  {t('settings.about.architectureBody')}
                </p>
              </div>

              <div className="vergil-subpanel">
                <div style={{ fontSize: '12.5px', fontWeight: 600, marginBottom: '4px' }}>
                  {t('settings.about.stackTitle')}
                </div>
                <p style={{ margin: 0, fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.55 }}>
                  {t('settings.about.stackBody')}
                </p>
              </div>

              <div className="vergil-subpanel">
                <div style={{ fontSize: '12.5px', fontWeight: 600, marginBottom: '4px' }}>
                  {t('settings.about.vibeTitle')}
                </div>
                <p style={{ margin: 0, fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.55 }}>
                  {t('settings.about.vibeBody')}
                </p>
              </div>

              <div className="vergil-subpanel">
                <div style={{ fontSize: '12.5px', fontWeight: 600, marginBottom: '4px' }}>
                  {t('settings.about.noticesTitle')}
                </div>
                <p style={{ margin: 0, fontSize: '12px', color: 'var(--text-secondary)', lineHeight: 1.55 }}>
                  {t('settings.about.noticesBody')}
                </p>
              </div>
            </div>
          </section>
        </div>
      )}

      {/* Confirmation Modal: Enable Advanced Monitoring */}
      <AccessibleModalDialog
        isOpen={showAdvancedConfirm}
        onClose={() => setShowAdvancedConfirm(false)}
        labelledBy="vergil-modal-advanced-title"
        describedBy="vergil-modal-advanced-desc"
        dialogStyle={{ padding: '18px', maxWidth: '460px' }}
      >
        <h3 id="vergil-modal-advanced-title" style={{ margin: '0 0 8px', fontSize: '15px' }}>
          {t('settings.monitoring.confirmAdvancedTitle')}
        </h3>
        <p
          id="vergil-modal-advanced-desc"
          style={{ margin: '0 0 16px', fontSize: '12.5px', color: 'var(--text-secondary)', lineHeight: 1.5 }}
        >
          {t('settings.monitoring.confirmAdvancedBody')}
        </p>
        <div style={{ display: 'flex', justifyContent: 'flex-end', gap: '8px' }}>
          <button
            type="button"
            className="vergil-btn"
            data-modal-initial-focus="true"
            onClick={() => setShowAdvancedConfirm(false)}
          >
            {t('common.cancel')}
          </button>
          <button
            type="button"
            className="vergil-btn vergil-btn-primary"
            onClick={() => {
              setShowAdvancedConfirm(false);
              onChangeMonitoringMode('Advanced', allowGpuPolling);
            }}
          >
            {t('common.confirm')}
          </button>
        </div>
      </AccessibleModalDialog>

      {/* Confirmation Modal: Clear SQLite Data */}
      <AccessibleModalDialog
        isOpen={pendingClearTarget !== null}
        onClose={() => setPendingClearTarget(null)}
        disableDismiss={clearBusy}
        labelledBy="vergil-modal-clear-title"
        describedBy="vergil-modal-clear-desc"
        dialogStyle={{ padding: '18px', maxWidth: '440px' }}
      >
        <h3 id="vergil-modal-clear-title" style={{ margin: '0 0 8px', fontSize: '15px' }}>
          {pendingClearTarget === 'telemetry'
            ? t('settings.storage.clearTelemetry')
            : t('settings.storage.clearActivity')}
        </h3>
        <p
          id="vergil-modal-clear-desc"
          style={{ margin: '0 0 16px', fontSize: '12.5px', color: 'var(--text-secondary)', lineHeight: 1.5 }}
        >
          {pendingClearTarget === 'telemetry'
            ? t('settings.storage.confirmClearTelemetry')
            : t('settings.storage.confirmClearActivity')}
        </p>
        <div style={{ display: 'flex', justifyContent: 'flex-end', gap: '8px' }}>
          <button
            type="button"
            className="vergil-btn"
            data-modal-initial-focus="true"
            disabled={clearBusy}
            onClick={() => setPendingClearTarget(null)}
          >
            {t('common.cancel')}
          </button>
          <button
            type="button"
            className="vergil-btn vergil-btn-danger"
            data-modal-destructive="true"
            disabled={clearBusy}
            onClick={() => void handleConfirmClear()}
          >
            <Trash2 size={13} aria-hidden="true" />
            <span>{t('common.confirm')}</span>
          </button>
        </div>
      </AccessibleModalDialog>
    </div>
  );
}
