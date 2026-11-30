import { useCallback, useEffect, useRef, useState } from 'react';
import type { ApplicationMetadata, NavigationSectionId } from './types/vergil';
import type {
  ActivityEventRecord,
  DefenderStatus,
  HistoryRange,
  HistorySamplePoint,
  MetricSessionStats,
  MonitoringMode,
  MonitoringModeStatus,
  ProcessTelemetry,
  TelemetrySnapshotEnvelope
} from './types/telemetry';
import {
  isWebViewHostAvailable,
  notifyHostNavigation,
  requestActivityEvents,
  requestDefenderStatus,
  requestHostMetadata,
  requestMonitoringModeStatus,
  requestProcessSnapshot,
  requestTelemetryHistory,
  requestTelemetrySnapshot,
  setMonitoringMode,
  subscribeTelemetrySnapshots
} from './services/hostBridge';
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
  milestoneStage: 'Hardware Engine & Live Monitoring',
  hostRuntime: 'Initializing...',
  isMonitoringImplemented: true,
  isDiagnosticsImplemented: false,
  isMaintenanceImplemented: false,
  isSecurityUpdatesImplemented: false,
  sections: [],
  subsystems: []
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
  const [metadata, setMetadata] = useState<ApplicationMetadata>(INITIAL_METADATA);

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

  // Single mount-time subscription for metadata, initial snapshot, and pushed 2-second snapshots
  useEffect(() => {
    void requestHostMetadata().then(setMetadata);

    if (!hostAvailable) {
      return;
    }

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

    const unsubscribe = subscribeTelemetrySnapshots((incoming) => {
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
        // Hard client-side cap matching backend 1-hour buffer (1800 samples)
        const bounded = next.length > 1800 ? next.slice(next.length - 1800) : next;
        setRangeStats(computeWindowStats(bounded));
        return bounded;
      });
    });

    return () => {
      unsubscribe();
    };
  }, [hostAvailable, loadHistoryRange, refreshRecentEvents]);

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

  // Fetch cached read-only process snapshot from the single monitoring service only when Processes tab is visible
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
    <AppShell
      activeSection={activeSection}
      onSelectSection={(section) => handleSelectSection(section)}
      metadata={metadata}
      monitoringState={snapshot?.serviceState ?? null}
      samplingIntervalMs={snapshot?.samplingIntervalMs}
      hostAvailable={hostAvailable}
    >
      {activeSection === 'dashboard' && (
        <DashboardPage
          onNavigate={handleSelectSection}
          snapshot={snapshot}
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
        />
      )}
      {activeSection === 'maintenance' && (
        <MaintenancePage
          hostAvailable={hostAvailable}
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
          onChangeMonitoringMode={handleChangeMonitoringMode}
          onStorageCleared={() => {
            void loadHistoryRange(selectedRangeRef.current);
            void refreshRecentEvents();
          }}
        />
      )}
    </AppShell>
  );
}

export default App;
