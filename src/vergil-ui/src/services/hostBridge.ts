import type {
  ApplicationMetadata,
  HostBridgeResponse,
  NavigationSectionId
} from '../types/vergil';
import type {
  DefenderStatus,
  HistoryRange,
  MonitoringMode,
  MonitoringModeStatus,
  ProcessTelemetry,
  TelemetryHistoryResponse,
  TelemetrySnapshotEnvelope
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

interface PendingRequest {
  resolve: (response: HostBridgeResponse) => void;
  timeoutId: number;
}

let listenerAttached = false;
let requestCounter = 0;
const snapshotListeners = new Set<SnapshotListener>();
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

    if (parsed.requestId && pendingRequests.has(parsed.requestId)) {
      const pending = pendingRequests.get(parsed.requestId)!;
      pendingRequests.delete(parsed.requestId);
      window.clearTimeout(pending.timeoutId);
      pending.resolve(parsed);
    }
  });
}

function sendHostRequest<T>(
  payload: Record<string, string | boolean>,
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
