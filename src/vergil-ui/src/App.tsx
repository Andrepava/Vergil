import { useCallback, useEffect, useRef, useState } from 'react';
import type { ApplicationMetadata, NavigationSectionId } from './types/vergil';
import type {
  ActivityEventRecord,
  AppSettings,
  AppSettingsUpdateRequest,
  DefenderStatus,
  HistoryRange,
  MonitoringMode,
  MonitoringModeStatus,
  NotificationCenterSnapshot,
  ProcessTelemetry,
  SettingsStatePayload,
  TelemetrySnapshotEnvelope
} from './types/telemetry';
import {
  createHistoryRequestCoordinator,
  createInitialHistoryState,
  type HistoryViewState
} from './utils/historyRequestController';
import {
  clearAllNotifications,
  dismissNotification,
  isWebViewHostAvailable,
  markNotificationsRead,
  notifyHostNavigation,
  requestActivityEvents,
  requestDefenderStatus,
  requestHostMetadata,
  requestMonitoringModeStatus,
  requestNotifications,
  requestProcessSnapshot,
  requestSettings,
  requestTelemetryHistory,
  requestTelemetrySnapshot,
  setMonitoringMode,
  subscribeNotifications,
  subscribeOpenNotificationsUi,
  subscribeTelemetrySnapshots,
  updateSettings
} from './services/hostBridge';
import { I18nProvider } from './i18n/I18nContext';
import { AppShell } from './components/AppShell';
import { DashboardPage } from './pages/DashboardPage';
import { HardwarePage, type HardwareTabId } from './pages/HardwarePage';
import { DiagnosticsPage } from './pages/DiagnosticsPage';
import { MaintenancePage } from './pages/MaintenancePage';
import { SecurityPage } from './pages/SecurityPage';
import { ActivityPage } from './pages/ActivityPage';
import { SettingsPage } from './pages/SettingsPage';

const INITIAL_METADATA: ApplicationMetadata = {
  productName: 'VERGIL',
  description: 'Hardware Monitoring & System Management',
  milestoneStage: 'Settings, Notifications & System Integration',
  hostRuntime: 'Initializing...',
  isMonitoringImplemented: true,
  isDiagnosticsImplemented: true,
  isMaintenanceImplemented: true,
  isSecurityUpdatesImplemented: true,
  sections: [],
  subsystems: []
};

const DEFAULT_SETTINGS: AppSettings = {
  schemaVersion: 1,
  language: 'en',
  unitSystem: 'binary',
  monitoringIntervalSeconds: 2,
  startWithWindows: false,
  startMinimized: false,
  minimizeToTrayOnClose: false,
  notifications: {
    enabled: true,
    cpuTempEnabled: true,
    cpuTempThresholdC: 85,
    gpuTempEnabled: true,
    gpuTempThresholdC: 85,
    ssdTempEnabled: true,
    ssdTempThresholdC: 60,
    smartWarningsEnabled: true,
    lowDiskSpaceEnabled: true,
    lowDiskSpaceThresholdPercent: 10,
    lowBatteryEnabled: true,
    lowBatteryThresholdPercent: 20,
    monitoringErrorsEnabled: true,
    operationCompletionsEnabled: true,
    cooldownSeconds: 300
  }
};

const DEFAULT_SETTINGS_STATE: SettingsStatePayload = {
  settings: DEFAULT_SETTINGS,
  startupStatus: {
    isRegistered: false,
    isCurrentPathEligible: false,
    currentExecutablePath: '',
    ineligibleReason: null
  },
  recoveredFromCorruption: false,
  warningMessage: null
};

const EMPTY_NOTIFICATIONS: NotificationCenterSnapshot = {
  unreadCount: 0,
  items: []
};

export function App() {
  const hostAvailable = isWebViewHostAvailable();

  const [activeSection, setActiveSection] = useState<NavigationSectionId>('dashboard');
  const [hardwareTab, setHardwareTab] = useState<HardwareTabId>('cpu');
  const [focusedMaintenanceOpId, setFocusedMaintenanceOpId] = useState<string | null>(null);
  const [metadata, setMetadata] = useState<ApplicationMetadata>(INITIAL_METADATA);

  // Persistent settings & local notifications state
  const [settingsState, setSettingsState] = useState<SettingsStatePayload>(DEFAULT_SETTINGS_STATE);
  const [settingsBusy, setSettingsBusy] = useState(false);
  const [settingsError, setSettingsError] = useState<string | null>(null);
  const [notifications, setNotifications] = useState<NotificationCenterSnapshot>(EMPTY_NOTIFICATIONS);
  const [notificationsOpen, setNotificationsOpen] = useState(false);

  // Single shared telemetry state across all views (zero duplicate polling)
  const [snapshot, setSnapshot] = useState<TelemetrySnapshotEnvelope | null>(null);
  const [historyState, setHistoryState] = useState<HistoryViewState>(() => createInitialHistoryState('15m'));
  const [recentEvents, setRecentEvents] = useState<ActivityEventRecord[]>([]);
  const [processes, setProcesses] = useState<ProcessTelemetry | null>(null);
  const [modeStatus, setModeStatus] = useState<MonitoringModeStatus | null>(null);
  const [modeBusy, setModeBusy] = useState(false);
  const [defenderStatus, setDefenderStatus] = useState<DefenderStatus | null>(null);
  const [defenderLoading, setDefenderLoading] = useState(false);

  const historyCoordinatorRef = useRef<ReturnType<typeof createHistoryRequestCoordinator> | null>(null);
  if (!historyCoordinatorRef.current) {
    historyCoordinatorRef.current = createHistoryRequestCoordinator(
      (range) => requestTelemetryHistory(range),
      (next) => setHistoryState(next),
      '15m'
    );
  }

  const refreshRecentEvents = useCallback(async () => {
    if (!hostAvailable) return;
    const res = await requestActivityEvents({ range: '90d', page: 1, pageSize: 5 });
    if (res) {
      setRecentEvents(res.items);
    }
  }, [hostAvailable]);

  const loadHistoryRange = useCallback(async (range: HistoryRange) => {
    await historyCoordinatorRef.current!.requestRange(range);
  }, []);

  // Single mount-time subscription for metadata, settings, notifications, and live snapshots
  useEffect(() => {
    void requestHostMetadata().then(setMetadata);

    if (!hostAvailable) {
      return;
    }

    void requestSettings().then((loaded) => {
      if (loaded) {
        setSettingsState(loaded);
      }
    });

    void requestNotifications().then((loaded) => {
      if (loaded) {
        setNotifications(loaded);
      }
    });

    void requestTelemetrySnapshot().then((initial) => {
      if (initial) {
        setSnapshot(initial);
      }
    });

    void requestMonitoringModeStatus().then((status) => {
      if (status) {
        setModeStatus(status);
      }
    });

    void loadHistoryRange(historyCoordinatorRef.current!.getState().selectedRange);
    void refreshRecentEvents();

    const unsubTelemetry = subscribeTelemetrySnapshots((incoming) => {
      setSnapshot(incoming);
      const liveGpuNames: Record<string, string> = {};
      for (const g of incoming.gpus ?? []) {
        if (g.deviceId && g.name) {
          liveGpuNames[g.deviceId] = g.name;
        }
      }
      historyCoordinatorRef.current?.ingestLiveSample(incoming.latestHistoryPoint, liveGpuNames);
    });

    const unsubNotifications = subscribeNotifications((incoming) => {
      setNotifications(incoming);
    });

    const unsubOpenNotifications = subscribeOpenNotificationsUi(() => {
      setNotificationsOpen(true);
    });

    return () => {
      unsubTelemetry();
      unsubNotifications();
      unsubOpenNotifications();
    };
  }, [hostAvailable, loadHistoryRange, refreshRecentEvents]);

  const handleUpdateSettings = useCallback(
    async (patch: AppSettingsUpdateRequest) => {
      setSettingsError(null);
      if (!hostAvailable) {
        setSettingsState((prev) => ({
          ...prev,
          settings: {
            ...prev.settings,
            ...patch,
            notifications: patch.notifications ?? prev.settings.notifications
          }
        }));
        return true;
      }

      setSettingsBusy(true);
      try {
        const res = await updateSettings(patch);
        if (res.payload) {
          setSettingsState(res.payload);
        }
        if (!res.ok) {
          setSettingsError(res.error ?? 'Failed to update settings.');
          return false;
        }
        return true;
      } finally {
        setSettingsBusy(false);
      }
    },
    [hostAvailable]
  );

  const handleMarkNotificationRead = useCallback(
    async (notificationId?: number) => {
      if (!hostAvailable) {
        setNotifications((prev) => {
          const items = prev.items.map((n) =>
            notificationId === undefined || n.id === notificationId ? { ...n, isRead: true } : n
          );
          return {
            unreadCount: items.filter((n) => !n.isRead && !n.isDismissed).length,
            items
          };
        });
        return;
      }

      const updated = await markNotificationsRead(notificationId);
      if (updated) {
        setNotifications(updated);
      }
    },
    [hostAvailable]
  );

  const handleDismissNotification = useCallback(
    async (notificationId: number) => {
      if (!hostAvailable) {
        setNotifications((prev) => {
          const items = prev.items.filter((n) => n.id !== notificationId);
          return {
            unreadCount: items.filter((n) => !n.isRead && !n.isDismissed).length,
            items
          };
        });
        return;
      }

      const updated = await dismissNotification(notificationId);
      if (updated) {
        setNotifications(updated);
      }
    },
    [hostAvailable]
  );

  const handleClearNotifications = useCallback(async () => {
    if (!hostAvailable) {
      setNotifications(EMPTY_NOTIFICATIONS);
      return;
    }

    const updated = await clearAllNotifications();
    if (updated) {
      setNotifications(updated);
    }
  }, [hostAvailable]);

  const handleSelectRange = useCallback(
    (range: HistoryRange) => {
      if (hostAvailable) {
        void loadHistoryRange(range);
      } else {
        historyCoordinatorRef.current?.resetNoHost(range);
      }
    },
    [hostAvailable, loadHistoryRange]
  );

  const sampleSequence = snapshot?.sampleSequence ?? 0;
  useEffect(() => {
    if (!hostAvailable || activeSection !== 'hardware' || hardwareTab !== 'processes') {
      return;
    }

    let cancelled = false;
    void requestProcessSnapshot().then((result) => {
      if (!cancelled && result) {
        setProcesses(result);
      }
    });

    return () => {
      cancelled = true;
    };
  }, [hostAvailable, activeSection, hardwareTab, sampleSequence]);

  const refreshDefenderStatus = useCallback(async () => {
    if (!hostAvailable) return;
    setDefenderLoading(true);
    try {
      const result = await requestDefenderStatus();
      if (result) {
        setDefenderStatus(result);
      }
    } finally {
      setDefenderLoading(false);
    }
  }, [hostAvailable]);

  useEffect(() => {
    if (hostAvailable && activeSection === 'security') {
      void refreshDefenderStatus();
    }
  }, [hostAvailable, activeSection, refreshDefenderStatus]);

  const handleChangeMonitoringMode = useCallback(
    async (mode: MonitoringMode, allowActiveGpuPolling: boolean) => {
      if (!hostAvailable) return;
      setModeBusy(true);
      try {
        const updated = await setMonitoringMode(mode, allowActiveGpuPolling);
        if (updated) {
          setModeStatus(updated);
          void refreshRecentEvents();
        }
      } finally {
        setModeBusy(false);
      }
    },
    [hostAvailable, refreshRecentEvents]
  );

  const handleSelectSection = (section: NavigationSectionId, targetHardwareTab?: string) => {
    setActiveSection(section);
    if (section === 'hardware' && targetHardwareTab) {
      setHardwareTab(targetHardwareTab as HardwareTabId);
    }
    if (section === 'dashboard') {
      void refreshRecentEvents();
    }
    notifyHostNavigation(section);
  };

  return (
    <I18nProvider
      language={settingsState.settings.language}
      unitSystem={settingsState.settings.unitSystem}
    >
      <AppShell
        activeSection={activeSection}
        onSelectSection={(section) => handleSelectSection(section)}
        metadata={metadata}
        monitoringState={snapshot?.serviceState ?? null}
        samplingIntervalMs={snapshot?.samplingIntervalMs ?? settingsState.settings.monitoringIntervalSeconds * 1000}
        hostAvailable={hostAvailable}
        notifications={notifications}
        notificationsOpen={notificationsOpen}
        onSetNotificationsOpen={setNotificationsOpen}
        onMarkNotificationRead={(id) => void handleMarkNotificationRead(id)}
        onDismissNotification={(id) => void handleDismissNotification(id)}
        onClearAllNotifications={() => void handleClearNotifications()}
      >
        {activeSection === 'dashboard' && (
          <DashboardPage
            onNavigate={handleSelectSection}
            snapshot={snapshot}
            modeStatus={modeStatus}
            hostAvailable={hostAvailable}
            selectedRange={historyState.selectedRange}
            onSelectRange={handleSelectRange}
            historyPoints={historyState.points}
            isRangeAvailable={historyState.isRangeAvailable}
            rangeUnavailableReason={historyState.errorMessage ?? historyState.unavailableReason}
            rangeStats={historyState.stats}
            historyIntegratedGpuName={historyState.integratedGpuName}
            historyDedicatedGpuName={historyState.dedicatedGpuName}
            recentEvents={recentEvents}
          />
        )}
        {activeSection === 'hardware' && (
          <HardwarePage
            activeTab={hardwareTab}
            onChangeTab={setHardwareTab}
            snapshot={snapshot}
            modeStatus={modeStatus}
            hostAvailable={hostAvailable}
            selectedRange={historyState.selectedRange}
            onSelectRange={handleSelectRange}
            historyPoints={historyState.points}
            isRangeAvailable={historyState.isRangeAvailable}
            rangeUnavailableReason={historyState.errorMessage ?? historyState.unavailableReason}
            rangeStats={historyState.stats}
            processes={processes}
          />
        )}
        {activeSection === 'diagnostics' && (
          <DiagnosticsPage
            snapshot={snapshot}
            hostAvailable={hostAvailable}
            onRunCompleted={() => void refreshRecentEvents()}
            onOpenMaintenanceReview={(operationId) => {
              setFocusedMaintenanceOpId(operationId);
              handleSelectSection('maintenance');
            }}
          />
        )}
        {activeSection === 'maintenance' && (
          <MaintenancePage
            hostAvailable={hostAvailable}
            initialFocusOperationId={focusedMaintenanceOpId}
            onConsumeFocusOperation={() => setFocusedMaintenanceOpId(null)}
            onOperationCompleted={() => void refreshRecentEvents()}
          />
        )}
        {activeSection === 'security' && (
          <SecurityPage
            defenderStatus={defenderStatus}
            defenderLoading={defenderLoading}
            hostAvailable={hostAvailable}
            onRefreshDefender={() => void refreshDefenderStatus()}
            onOperationCompleted={() => {
              void refreshDefenderStatus();
              void refreshRecentEvents();
            }}
          />
        )}
        {activeSection === 'activity' && <ActivityPage hostAvailable={hostAvailable} />}
        {activeSection === 'settings' && (
          <SettingsPage
            metadata={metadata}
            modeStatus={modeStatus}
            modeBusy={modeBusy}
            hostAvailable={hostAvailable}
            settingsState={settingsState}
            settingsBusy={settingsBusy}
            settingsError={settingsError}
            onUpdateSettings={handleUpdateSettings}
            onChangeMonitoringMode={handleChangeMonitoringMode}
            onStorageCleared={() => {
              void loadHistoryRange(historyCoordinatorRef.current!.getState().selectedRange);
              void refreshRecentEvents();
            }}
          />
        )}
      </AppShell>
    </I18nProvider>
  );
}

export default App;
