export type NavigationSectionId =
  | 'dashboard'
  | 'hardware'
  | 'diagnostics'
  | 'maintenance'
  | 'security'
  | 'activity'
  | 'settings';

export type FeatureImplementationState =
  | 'NotImplemented'
  | 'Unavailable'
  | 'Unsupported'
  | 'Available';

export interface SectionDescriptor {
  section: string;
  routeKey: NavigationSectionId;
  title: string;
  implementationState: FeatureImplementationState;
}

export interface SubsystemCapability {
  subsystemKey: string;
  displayName: string;
  state: FeatureImplementationState;
  summary: string;
}

export interface ApplicationMetadata {
  productName: string;
  description: string;
  milestoneStage: string;
  hostRuntime: string;
  isMonitoringImplemented: boolean;
  isDiagnosticsImplemented: boolean;
  isMaintenanceImplemented: boolean;
  isSecurityUpdatesImplemented: boolean;
  sections: SectionDescriptor[];
  subsystems: SubsystemCapability[];
}

export interface HostBridgeResponse<T = unknown> {
  action: string;
  ok: boolean;
  payload?: T;
  error?: string;
}
