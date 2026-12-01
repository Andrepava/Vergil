import { useCallback, useEffect, useRef, useState } from 'react';
import type { ApplicationMetadata, NavigationSectionId } from './types/vergil';
import type {
  ActivityEventRecord,
  AppSettings,
  AppSettingsUpdateRequest,
  DefenderStatus,
  HistoryRange,
  HistorySamplePoint,
  MetricSessionStats,
  MonitoringMode,
  MonitoringModeStatus,
  NotificationCenterSnapshot,
  ProcessTelemetry,
  SettingsStatePayload,
  TelemetrySnapshotEnvelope
} from './types/telemetry';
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

const RANGE_WINDOW_MS: Record<string, number> = {
  '5m': 5 * 60 * 1000,
  '15m': 15 * 60 * 1000,
  '1h': 60 * 60 * 1000
};

function computeWindowStats(points: HistorySamplePoint[]): Record<string, MetricSessionStats> {
  const calc = (key: string, unit: string, accessor: (p: HistorySamplePoint) => number | null): MetricSessionStats => {
    let current: number | null = null;
    let min = Infinity;
    let max = -Infinity;
    let sum = 0;
    let count = 0;

    for (const p of points) {
      const v = accessor(p);
      if (v !== null && Number.isFinite(v)) {
        current = v;
        if (v < min) min = v;
        if (v > max) max = v;
        sum += v;
        count++;
      } else {
        current = null;
      }
    }

    if (count === 0) {
      return { sensorKey: key, unit, current: null, min: null, avg: null, max: null, validSampleCount: 0 };
    }

    return {
      sensorKey: key,
      unit,
      current,
      min,
      avg: sum / count,
      max,
      validSampleCount: count
    };
  };

  return {
    'cpu:temperature': calc('cpu:temperature', '°C', (p) => p.cpuTemperature),
    'cpu:utilization': calc('cpu:utilization', '%', (p) => p.cpuUtilization),
    'gpu:primary:temperature': calc('gpu:primary:temperature', '°C', (p) => p.primaryGpuTemperature),
    'gpu:primary:utilization': calc('gpu:primary:utilization', '%', (p) => p.primaryGpuUtilization),
    'gpu:integrated:temperature': calc('gpu:integrated:temperature', '°C', (p) => p.integratedGpuTemperature ?? null),
    'gpu:integrated:utilization': calc('gpu:integrated:utilization', '%', (p) => p.integratedGpuUtilization ?? null),
    'gpu:dedicated:temperature': calc('gpu:dedicated:temperature', '°C', (p) => p.dedicatedGpuTemperature ?? null),
    'gpu:dedicated:utilization': calc('gpu:dedicated:utilization', '%', (p) => p.dedicatedGpuUtilization ?? null),
    'memory:utilization': calc('memory:utilization', '%', (p) => p.memoryUtilization)
  };
}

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
  const [selectedRange, setSelectedRange] = useState<HistoryRange>('15m');
  const [historyPoints, setHistoryPoints] = useState<HistorySamplePoint[]>([]);
  const [isRangeAvailable, setIsRangeAvailable] = useState<boolean>(true);
  const [rangeUnavailableReason, setRangeUnavailableReason] = useState<string | null>(null);
  const [rangeStats, setRangeStats] = useState<Record<string, MetricSessionStats>>({});
  const [historyIntegratedGpuName, setHistoryIntegratedGpuName] = useState<string | null>(null);
  const [historyDedicatedGpuName, setHistoryDedicatedGpuName] = useState<string | null>(null);
  const [recentEvents, setRecentEvents] = useState<ActivityEventRecord[]>([]);
  const [processes, setProcesses] = useState<ProcessTelemetry | null>(null);
  const [modeStatus, setModeStatus] = useState<MonitoringModeStatus | null>(null);
  const [modeBusy, setModeBusy] = useState(false);
  const [defenderStatus, setDefenderStatus] = useState<DefenderStatus | null>(null);
  const [defenderLoading, setDefenderLoading] = useState(false);

  const selectedRangeRef = useRef<HistoryRange>(selectedRange);
  selectedRangeRef.current = selectedRange;

  const refreshRecentEvents = useCallback(async () => {
    if (!hostAvailable) return;
    const res = await requestActivityEvents({ range: '90d', page: 1, pageSize: 5 });
    if (res) {
      setRecentEvents(res.items);
    }
  }, [hostAvailable]);

  const loadHistoryRange = useCallback(async (range: HistoryRange) => {
    const resp = await requestTelemetryHistory(range);
    if (!resp) {
      setIsRangeAvailable(true);
      setRangeUnavailableReason(null);
      return;
    }

    setIsRangeAvailable(resp.isAvailable);
    setRangeUnavailableReason(resp.unavailableReason);
    setHistoryPoints(resp.points);
    setRangeStats(resp.stats);
    setHistoryIntegratedGpuName(resp.integratedGpuName ?? null);
    setHistoryDedicatedGpuName(resp.dedicatedGpuName ?? null);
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

    void loadHistoryRange(selectedRangeRef.current);
    void refreshRecentEvents();

    const unsubTelemetry = subscribeTelemetrySnapshots((incoming) => {
      setSnapshot(incoming);

      const range = selectedRangeRef.current;
      const windowMs = RANGE_WINDOW_MS[range];
      if (!windowMs || !incoming.latestHistoryPoint) {
        return;
      }

      setHistoryPoints((prev) => {
        const point = incoming.latestHistoryPoint;
        if (prev.length > 0 && prev[prev.length - 1].timestamp === point.timestamp) {
          return prev;
        }
        const cutoffMs = new Date(point.timestamp).getTime() - windowMs;
        const next = [...prev, point].filter((p) => new Date(p.timestamp).getTime() >= cutoffMs);
        const bounded = next.length > 1800 ? next.slice(next.length - 1800) : next;
        setRangeStats(computeWindowStats(bounded));
        return bounded;
      });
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
      setSelectedRange(range);
      if (hostAvailable) {
        void loadHistoryRange(range);
      } else {
        setIsRangeAvailable(true);
        setRangeUnavailableReason(null);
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
            selectedRange={selectedRange}
            onSelectRange={handleSelectRange}
            historyPoints={historyPoints}
            isRangeAvailable={isRangeAvailable}
            rangeUnavailableReason={rangeUnavailableReason}
            rangeStats={rangeStats}
            historyIntegratedGpuName={historyIntegratedGpuName}
            historyDedicatedGpuName={historyDedicatedGpuName}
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
            selectedRange={selectedRange}
            onSelectRange={handleSelectRange}
            historyPoints={historyPoints}
            isRangeAvailable={isRangeAvailable}
            rangeUnavailableReason={rangeUnavailableReason}
            rangeStats={rangeStats}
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
              void loadHistoryRange(selectedRangeRef.current);
              void refreshRecentEvents();
            }}
          />
        )}
      </AppShell>
    </I18nProvider>
  );
}

export default App;
