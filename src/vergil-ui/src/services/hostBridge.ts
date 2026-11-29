import type {
  ApplicationMetadata,
  HostBridgeResponse,
  NavigationSectionId
} from '../types/vergil';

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
  milestoneStage: 'Application Foundation',
  hostRuntime: 'Standalone Browser Preview',
  isMonitoringImplemented: false,
  isDiagnosticsImplemented: false,
  isMaintenanceImplemented: false,
  isSecurityUpdatesImplemented: false,
  sections: [
    { section: 'Dashboard', routeKey: 'dashboard', title: 'Dashboard', implementationState: 'NotImplemented' },
    { section: 'Hardware', routeKey: 'hardware', title: 'Hardware', implementationState: 'NotImplemented' },
    { section: 'Diagnostics', routeKey: 'diagnostics', title: 'Diagnostics', implementationState: 'NotImplemented' },
    { section: 'Maintenance', routeKey: 'maintenance', title: 'Maintenance', implementationState: 'NotImplemented' },
    { section: 'SecurityAndUpdates', routeKey: 'security', title: 'Security & Updates', implementationState: 'NotImplemented' },
    { section: 'ActivityLog', routeKey: 'activity', title: 'Activity Log', implementationState: 'NotImplemented' },
    { section: 'Settings', routeKey: 'settings', title: 'Settings', implementationState: 'NotImplemented' }
  ],
  subsystems: []
};

export function isWebViewHostAvailable(): boolean {
  return typeof window !== 'undefined' && Boolean(window.chrome?.webview);
}

export function requestHostMetadata(): Promise<ApplicationMetadata> {
  const webview = window.chrome?.webview;
  if (!webview) {
    return Promise.resolve(FALLBACK_METADATA);
  }

  return new Promise((resolve) => {
    const timeoutId = window.setTimeout(() => {
      webview.removeEventListener('message', handleMessage);
      resolve(FALLBACK_METADATA);
    }, 1500);

    const handleMessage = (event: MessageEvent<string>) => {
      try {
        const parsed = JSON.parse(event.data) as HostBridgeResponse<ApplicationMetadata>;
        if (parsed.action === 'app:getMetadata' && parsed.ok && parsed.payload) {
          window.clearTimeout(timeoutId);
          webview.removeEventListener('message', handleMessage);
          resolve(parsed.payload);
        }
      } catch {
        // Ignore malformed host responses cleanly.
      }
    };

    webview.addEventListener('message', handleMessage);
    webview.postMessage(JSON.stringify({ action: 'app:getMetadata' }));
  });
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
