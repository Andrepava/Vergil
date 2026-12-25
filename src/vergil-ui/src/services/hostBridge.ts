import type {
  ApplicationMetadata,
  HostBridgeResponse,
  NavigationSectionId
} from '../types/vergil';
import type {
  ActivityExportResult,
  ActivityLogPageResult,
  ActivityLogQuery,
  AppSettingsUpdateRequest,
  BatteryReportExportResult,
  ClearDataResult,
  DefenderStatus,
  DiagnosticCancelResponse,
  DiagnosticRunStartResponse,
  DiagnosticsStateSnapshot,
  HistoryRange,
  MaintenanceExecuteResponse,
  MaintenancePreviewResponse,
  MaintenanceReconcileResponse,
  MaintenanceStateSnapshot,
  MonitoringMode,
  MonitoringModeStatus,
  NativeWindowsToolOpenResult,
  NativeWindowsToolTarget,
  NotificationCenterSnapshot,
  ProcessTelemetry,
  SecurityActionStartResponse,
  SecurityAndUpdatesStateSnapshot,
  SettingsStatePayload,
  SoftwareUpdateReconcileResponse,
  InterruptedUpdateRecoveryResponse,
  StorageStatistics,
  TelemetryHistoryResponse,
  TelemetrySnapshotEnvelope,
  WinGetDiscoveryResult,
  WinGetSelectedPackageRequest
} from '../types/telemetry';

interface WebView2Bridge {
  postMessage: (message: string) => void;
  addEventListener: (
    type: 'message',
    listener: (event: MessageEvent<string>) => void
  ) => void;
  removeEventListener: (
    type: 'message',
    listener: (event: MessageEvent<string>) => void
  ) => void;
}

declare global {
  interface Window {
    chrome?: {
      webview?: WebView2Bridge;
    };
  }
}

const FALLBACK_METADATA: ApplicationMetadata = {
  productName: 'VERGIL',
  description: 'Hardware Monitoring & System Management',
  milestoneStage: 'Hardware Engine & Live Monitoring',
  hostRuntime: 'Standalone Browser Preview (No Desktop Host)',
  isMonitoringImplemented: false,
  isDiagnosticsImplemented: false,
  isMaintenanceImplemented: false,
  isSecurityUpdatesImplemented: false,
  sections: [
    { section: 'Dashboard', routeKey: 'dashboard', title: 'Dashboard', implementationState: 'Unavailable' },
    { section: 'Hardware', routeKey: 'hardware', title: 'Hardware', implementationState: 'Unavailable' },
    { section: 'Diagnostics', routeKey: 'diagnostics', title: 'Diagnostics', implementationState: 'NotImplemented' },
    { section: 'Maintenance', routeKey: 'maintenance', title: 'Maintenance', implementationState: 'NotImplemented' },
    { section: 'SecurityAndUpdates', routeKey: 'security', title: 'Security & Updates', implementationState: 'NotImplemented' },
    { section: 'ActivityLog', routeKey: 'activity', title: 'Activity Log', implementationState: 'NotImplemented' },
    { section: 'Settings', routeKey: 'settings', title: 'Settings', implementationState: 'NotImplemented' }
  ],
  subsystems: []
};

type SnapshotListener = (snapshot: TelemetrySnapshotEnvelope) => void;
type NotificationListener = (snapshot: NotificationCenterSnapshot) => void;
type OpenNotificationsListener = () => void;

interface PendingRequest {
  resolve: (response: HostBridgeResponse) => void;
  timeoutId: number;
}

let listenerAttached = false;
let requestCounter = 0;
const snapshotListeners = new Set<SnapshotListener>();
const notificationListeners = new Set<NotificationListener>();
const openNotificationsListeners = new Set<OpenNotificationsListener>();
const pendingRequests = new Map<string, PendingRequest>();

function ensureDispatcherAttached(): void {
  if (listenerAttached) {
    return;
  }

  const webview = window.chrome?.webview;
  if (!webview) {
    return;
  }

  listenerAttached = true;
  webview.addEventListener('message', (event: MessageEvent<string>) => {
    let parsed: HostBridgeResponse & { requestId?: string | null };
    try {
      parsed = JSON.parse(event.data) as HostBridgeResponse & { requestId?: string | null };
    } catch {
      return;
    }

    if (parsed.action === 'telemetry:snapshot' && parsed.ok && parsed.payload) {
      const snapshot = parsed.payload as TelemetrySnapshotEnvelope;
      snapshotListeners.forEach((cb) => {
        try {
          cb(snapshot);
        } catch {
          // Isolate UI subscriber exceptions.
        }
      });
      return;
    }

    if (parsed.action === 'notifications:updated' && parsed.ok && parsed.payload) {
      const notifSnapshot = parsed.payload as NotificationCenterSnapshot;
      notificationListeners.forEach((cb) => {
        try {
          cb(notifSnapshot);
        } catch {
          // Isolate UI subscriber exceptions.
        }
      });
      return;
    }

    if (parsed.action === 'ui:openNotifications' && parsed.ok) {
      openNotificationsListeners.forEach((cb) => {
        try {
          cb();
        } catch {
          // Isolate UI subscriber exceptions.
        }
      });
      return;
    }

    if (parsed.requestId && pendingRequests.has(parsed.requestId)) {
      const pending = pendingRequests.get(parsed.requestId)!;
      pendingRequests.delete(parsed.requestId);
      window.clearTimeout(pending.timeoutId);
      pending.resolve(parsed);
    }
  });
}

function sendHostRequest<T>(
  payload: Record<string, unknown>,
  timeoutMs = 2500
): Promise<HostBridgeResponse<T> | null> {
  const webview = window.chrome?.webview;
  if (!webview) {
    return Promise.resolve(null);
  }

  ensureDispatcherAttached();
  const requestId = `req-${++requestCounter}`;

  return new Promise((resolve) => {
    const timeoutId = window.setTimeout(() => {
      pendingRequests.delete(requestId);
      resolve(null);
    }, timeoutMs);

    pendingRequests.set(requestId, {
      resolve: (resp) => resolve(resp as HostBridgeResponse<T>),
      timeoutId
    });

    webview.postMessage(JSON.stringify({ ...payload, requestId }));
  });
}

export function isWebViewHostAvailable(): boolean {
  return typeof window !== 'undefined' && Boolean(window.chrome?.webview);
}

export function subscribeTelemetrySnapshots(listener: SnapshotListener): () => void {
  ensureDispatcherAttached();
  snapshotListeners.add(listener);
  return () => {
    snapshotListeners.delete(listener);
  };
}

export function subscribeNotifications(listener: NotificationListener): () => void {
  ensureDispatcherAttached();
  notificationListeners.add(listener);
  return () => {
    notificationListeners.delete(listener);
  };
}

export function subscribeOpenNotificationsUi(listener: OpenNotificationsListener): () => void {
  ensureDispatcherAttached();
  openNotificationsListeners.add(listener);
  return () => {
    openNotificationsListeners.delete(listener);
  };
}

export async function requestHostMetadata(): Promise<ApplicationMetadata> {
  const resp = await sendHostRequest<ApplicationMetadata>({ action: 'app:getMetadata' }, 2000);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return FALLBACK_METADATA;
}

export async function requestTelemetrySnapshot(): Promise<TelemetrySnapshotEnvelope | null> {
  const resp = await sendHostRequest<TelemetrySnapshotEnvelope>({ action: 'telemetry:getSnapshot' }, 2500);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function requestTelemetryHistory(range: HistoryRange): Promise<TelemetryHistoryResponse | null> {
  const resp = await sendHostRequest<TelemetryHistoryResponse>(
    { action: 'telemetry:getHistory', range },
    2500
  );
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function requestProcessSnapshot(): Promise<ProcessTelemetry | null> {
  const resp = await sendHostRequest<ProcessTelemetry>({ action: 'telemetry:getProcesses' }, 2500);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function requestMonitoringModeStatus(): Promise<MonitoringModeStatus | null> {
  const resp = await sendHostRequest<MonitoringModeStatus>({ action: 'monitoring:getModeStatus' }, 2500);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function setMonitoringMode(
  mode: MonitoringMode,
  allowActiveGpuPolling: boolean
): Promise<MonitoringModeStatus | null> {
  const resp = await sendHostRequest<MonitoringModeStatus>(
    {
      action: 'monitoring:setMode',
      mode,
      allowActiveGpuPolling
    },
    15000
  );
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function requestDefenderStatus(): Promise<DefenderStatus | null> {
  const resp = await sendHostRequest<DefenderStatus>({ action: 'security:getDefenderStatus' }, 5000);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function requestActivityEvents(query: ActivityLogQuery): Promise<ActivityLogPageResult | null> {
  const payload: Record<string, string | number | boolean> = {
    action: 'activity:query',
    category: query.category ?? 'all',
    severity: query.severity ?? 'all',
    range: query.range ?? '24h',
    page: query.page ?? 1,
    pageSize: query.pageSize ?? 25
  };
  if (query.keyword && query.keyword.trim().length > 0) {
    payload.keyword = query.keyword.trim();
  }
  const resp = await sendHostRequest<ActivityLogPageResult>(payload, 4000);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function exportActivityEvents(
  format: 'csv' | 'txt' | 'html',
  query: ActivityLogQuery
): Promise<ActivityExportResult | null> {
  const payload: Record<string, string | number | boolean> = {
    action: 'activity:export',
    format,
    category: query.category ?? 'all',
    severity: query.severity ?? 'all',
    range: query.range ?? '24h'
  };
  if (query.keyword && query.keyword.trim().length > 0) {
    payload.keyword = query.keyword.trim();
  }
  // Allow generous timeout while user interacts with native Windows SaveFileDialog.
  const resp = await sendHostRequest<ActivityExportResult>(payload, 120000);
  if (resp?.payload) {
    return resp.payload;
  }
  return null;
}

export async function requestStorageStatistics(): Promise<StorageStatistics | null> {
  const resp = await sendHostRequest<StorageStatistics>({ action: 'storage:getStats' }, 4000);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function clearStorageData(
  target: 'telemetry' | 'activity',
  confirmed: boolean
): Promise<ClearDataResult | null> {
  const resp = await sendHostRequest<ClearDataResult>(
    {
      action: 'storage:clearData',
      target,
      confirmed
    },
    6000
  );
  if (resp?.payload) {
    return resp.payload;
  }
  return null;
}

export async function requestDiagnosticsState(): Promise<DiagnosticsStateSnapshot | null> {
  const resp = await sendHostRequest<DiagnosticsStateSnapshot>({ action: 'diagnostics:getState' }, 4000);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function startDiagnosticsRun(
  checkIds: string[],
  volumeLetter?: string
): Promise<DiagnosticRunStartResponse> {
  const payload: Record<string, string | number | boolean | string[]> = {
    action: 'diagnostics:startRun',
    checkIds
  };
  if (volumeLetter && volumeLetter.trim().length > 0) {
    payload.volumeLetter = volumeLetter.trim();
  }
  const resp = await sendHostRequest<DiagnosticRunStartResponse>(payload, 6000);
  if (resp?.payload) {
    return resp.payload;
  }
  return {
    started: false,
    message: resp?.error ?? 'Unable to reach desktop host to start diagnostic run.'
  };
}

export async function cancelDiagnosticsRun(): Promise<DiagnosticCancelResponse | null> {
  const resp = await sendHostRequest<DiagnosticCancelResponse>({ action: 'diagnostics:cancelRun' }, 5000);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function exportBatteryReport(): Promise<BatteryReportExportResult> {
  const resp = await sendHostRequest<BatteryReportExportResult>({ action: 'diagnostics:exportBatteryReport' }, 120000);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return {
    exported: false,
    canceled: false,
    message: resp?.error ?? 'Failed to export Windows Battery Report.'
  };
}

export async function requestMaintenanceState(): Promise<MaintenanceStateSnapshot | null> {
  const resp = await sendHostRequest<MaintenanceStateSnapshot>({ action: 'maintenance:getState' }, 4000);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function previewMaintenanceOperation(operationId: string): Promise<MaintenancePreviewResponse> {
  const resp = await sendHostRequest<MaintenancePreviewResponse>(
    { action: 'maintenance:preview', operationId },
    15000
  );
  if (resp?.payload) {
    return resp.payload;
  }
  return {
    ok: false,
    operationId,
    message: resp?.error ?? 'Unable to generate maintenance preview.'
  };
}

export async function executeMaintenanceOperation(
  operationId: string,
  confirmed: boolean,
  previewId?: string,
  selectedCandidateIds?: string[]
): Promise<MaintenanceExecuteResponse> {
  const payload: Record<string, string | number | boolean | string[]> = {
    action: 'maintenance:execute',
    operationId,
    confirmed
  };
  if (previewId) {
    payload.previewId = previewId;
  }
  if (selectedCandidateIds && selectedCandidateIds.length > 0) {
    payload.selectedCandidateIds = selectedCandidateIds;
  }
  const resp = await sendHostRequest<MaintenanceExecuteResponse>(payload, 8000);
  if (resp?.payload) {
    return resp.payload;
  }
  return {
    started: false,
    operationId,
    message: resp?.error ?? 'Unable to start maintenance operation.'
  };
}

export async function reconcileMaintenanceServicing(): Promise<MaintenanceReconcileResponse> {
  const resp = await sendHostRequest<MaintenanceReconcileResponse>(
    { action: 'maintenance:reconcile' },
    20000
  );
  if (resp?.payload) {
    return resp.payload;
  }
  return {
    attempted: false,
    remainingUnresolvedCount: 0,
    resolvedCount: 0,
    message: resp?.error ?? 'Unable to reconcile unresolved servicing operations.'
  };
}

export async function requestSecurityUpdatesState(): Promise<SecurityAndUpdatesStateSnapshot | null> {
  const resp = await sendHostRequest<SecurityAndUpdatesStateSnapshot>({ action: 'security:getState' }, 4000);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function startDefenderAction(
  operationId: 'defender:updateSignatures' | 'defender:quickScan',
  confirmed: boolean
): Promise<SecurityActionStartResponse> {
  const resp = await sendHostRequest<SecurityActionStartResponse>(
    {
      action: 'security:runDefenderAction',
      operationId,
      confirmed
    },
    10000
  );
  if (resp?.payload) {
    return resp.payload;
  }
  return {
    started: false,
    message: resp?.error ?? 'Unable to start Microsoft Defender action.'
  };
}

export async function discoverWinGetUpdates(): Promise<WinGetDiscoveryResult | null> {
  const resp = await sendHostRequest<WinGetDiscoveryResult>({ action: 'updates:discover' }, 50000);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function startWinGetUpdates(
  packages: WinGetSelectedPackageRequest[],
  confirmed: boolean
): Promise<SecurityActionStartResponse> {
  const resp = await sendHostRequest<SecurityActionStartResponse>(
    {
      action: 'updates:installSelected',
      packages,
      confirmed
    },
    10000
  );
  if (resp?.payload) {
    return resp.payload;
  }
  return {
    started: false,
    message: resp?.error ?? 'Unable to start WinGet package updates.'
  };
}

export async function reconcileSoftwareUpdates(operationInstanceId?: string): Promise<SoftwareUpdateReconcileResponse> {
  const resp = await sendHostRequest<SoftwareUpdateReconcileResponse>(
    { action: 'updates:reconcile', operationInstanceId },
    45000
  );
  if (resp?.payload) {
    return resp.payload;
  }
  return {
    attempted: false,
    remainingUnresolvedCount: null,
    resolvedCount: 0,
    message: resp?.error ?? 'Unable to reconcile unresolved WinGet updates.'
  };
}

export async function recoverInterruptedSoftwareUpdate(
  operationInstanceId: string,
  confirmed: boolean
): Promise<InterruptedUpdateRecoveryResponse> {
  const resp = await sendHostRequest<InterruptedUpdateRecoveryResponse>(
    {
      action: 'updates:recoverInterrupted',
      operationInstanceId,
      confirmed
    },
    120000
  );
  if (resp?.payload) {
    return resp.payload;
  }
  return {
    cleared: false,
    cancelledByUser: false,
    operationInstanceId,
    packageId: null,
    rebootEvidenceRequired: false,
    rebootEvidenceEstablished: false,
    message: resp?.error ?? 'Unable to clear interrupted WinGet update lock.'
  };
}

export async function requestSettings(): Promise<SettingsStatePayload | null> {
  const resp = await sendHostRequest<SettingsStatePayload>({ action: 'settings:get' }, 3000);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function updateSettings(
  settings: AppSettingsUpdateRequest
): Promise<{ ok: boolean; payload: SettingsStatePayload | null; error?: string | null }> {
  const resp = await sendHostRequest<SettingsStatePayload>(
    {
      action: 'settings:update',
      settings
    },
    4000
  );
  if (!resp) {
    return { ok: false, payload: null, error: 'Host bridge unavailable.' };
  }
  return {
    ok: resp.ok,
    payload: resp.payload ?? null,
    error: resp.error ?? null
  };
}

export async function requestNotifications(): Promise<NotificationCenterSnapshot | null> {
  const resp = await sendHostRequest<NotificationCenterSnapshot>({ action: 'notifications:get' }, 3000);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function markNotificationsRead(notificationId?: number): Promise<NotificationCenterSnapshot | null> {
  const payload: Record<string, unknown> = { action: 'notifications:markRead' };
  if (typeof notificationId === 'number') {
    payload.notificationId = notificationId;
  }
  const resp = await sendHostRequest<NotificationCenterSnapshot>(payload, 3000);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function dismissNotification(notificationId: number): Promise<NotificationCenterSnapshot | null> {
  const resp = await sendHostRequest<NotificationCenterSnapshot>(
    { action: 'notifications:dismiss', notificationId },
    3000
  );
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function clearAllNotifications(): Promise<NotificationCenterSnapshot | null> {
  const resp = await sendHostRequest<NotificationCenterSnapshot>({ action: 'notifications:clearAll' }, 3000);
  if (resp?.ok && resp.payload) {
    return resp.payload;
  }
  return null;
}

export async function openNativeWindowsTool(
  toolTarget: NativeWindowsToolTarget,
  volumeLetter?: string
): Promise<NativeWindowsToolOpenResult> {
  const payload: Record<string, unknown> = {
    action: 'system:openNativeTool',
    toolTarget
  };
  if (volumeLetter && volumeLetter.trim().length > 0) {
    payload.volumeLetter = volumeLetter.trim();
  }
  const resp = await sendHostRequest<NativeWindowsToolOpenResult>(payload, 5000);
  if (resp?.payload) {
    return resp.payload;
  }
  return {
    opened: false,
    toolTarget,
    volumeLetter: volumeLetter ?? null,
    usedFallback: false,
    message: resp?.error ?? 'Unable to open native Windows tool from the desktop host.'
  };
}

export function notifyHostNavigation(section: NavigationSectionId): void {
  const webview = window.chrome?.webview;
  if (!webview) {
    return;
  }

  webview.postMessage(
    JSON.stringify({
      action: 'app:navigationChanged',
      section
    })
  );
}
