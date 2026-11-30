export type MetricAvailabilityState =
  | 'Available'
  | 'Unsupported'
  | 'AccessDenied'
  | 'TemporarilyUnavailable'
  | 'Stale'
  | 'Error';

export type MonitoringServiceState =
  | 'Initializing'
  | 'Running'
  | 'Degraded'
  | 'Stopped'
  | 'Error';

export type GpuAdapterKind = 'Unknown' | 'Integrated' | 'Dedicated';

export type HistoryRange = '5m' | '15m' | '1h' | '24h' | '7d';

export interface TelemetryMetric {
  deviceId: string;
  sensorId: string;
  metricType: string;
  value: number | null;
  unit: string;
  timestamp: string;
  dataSource: string;
  availability: MetricAvailabilityState;
  reason?: string | null;
}

export interface CpuCoreMapping {
  physicalCoreIndex: number;
  logicalProcessorIndices: number[];
}

export interface CpuInventory {
  deviceId: string;
  name: string;
  manufacturer: string;
  architecture: string;
  physicalCoreCount: number;
  logicalProcessorCount: number;
  baseClockMHz: number | null;
  l1CacheKB: number | null;
  l2CacheKB: number | null;
  l3CacheKB: number | null;
  socketDesignation: string | null;
  virtualizationSupported: boolean | null;
  coreTopology: CpuCoreMapping[];
}

export interface MemoryModuleInfo {
  deviceLocator: string;
  bankLabel: string | null;
  manufacturer: string | null;
  capacityBytes: number;
  memoryType: string;
  configuredSpeed: number | null;
  speedUnit: string;
  formFactor: string | null;
}

export interface MemoryInventory {
  deviceId: string;
  totalPhysicalBytes: number;
  installedPhysicalBytes: number | null;
  totalSlotCount: number | null;
  modules: MemoryModuleInfo[];
  modulesLimitationNote?: string | null;
}

export interface GpuDeviceInfo {
  deviceId: string;
  name: string;
  vendor: string;
  adapterKind: GpuAdapterKind;
  luid: string | null;
  dedicatedVramBytes: number | null;
  sharedSystemMemoryBytes: number | null;
  driverVersion: string | null;
  driverDate: string | null;
  passiveMonitoringOnly: boolean;
  monitoringLimitationNote?: string | null;
}

export interface PhysicalDriveInfo {
  deviceId: string;
  driveIndex: number;
  model: string;
  mediaType: string;
  interfaceType: string;
  sizeBytes: number | null;
  busType: string | null;
}

export interface LogicalVolumeInfo {
  volumeId: string;
  driveLetter: string;
  label: string;
  fileSystem: string;
  driveType: string;
  totalBytes: number;
  physicalDriveIndex: number | null;
}

export interface StorageInventory {
  physicalDrives: PhysicalDriveInfo[];
  logicalVolumes: LogicalVolumeInfo[];
}

export interface BatteryInventory {
  hasBattery: boolean;
  deviceId: string | null;
  name: string | null;
  chemistry: string | null;
  designCapacityMWh: number | null;
}

export interface NetworkAdapterInfo {
  deviceId: string;
  name: string;
  description: string;
  interfaceType: string;
  isVirtual: boolean;
  linkSpeedMbps: number | null;
}

export interface OsInventory {
  osName: string;
  osVersion: string;
  architecture: string;
  bootTimeUtc: string | null;
}

export interface HardwareInventory {
  discoveredAtUtc: string;
  os: OsInventory;
  cpu: CpuInventory;
  memory: MemoryInventory;
  gpus: GpuDeviceInfo[];
  storage: StorageInventory;
  battery: BatteryInventory;
  networkAdapters: NetworkAdapterInfo[];
  isHybridGpuSystem: boolean;
  discoveryNotes: string[];
}

export interface CpuCoreTelemetry {
  physicalCoreIndex: number;
  logicalProcessorIndices: number[];
  utilization: TelemetryMetric;
  frequency: TelemetryMetric;
}

export interface CpuLogicalTelemetry {
  logicalProcessorIndex: number;
  physicalCoreIndex: number;
  utilization: TelemetryMetric;
  frequency: TelemetryMetric;
}

export interface CpuTelemetry {
  deviceId: string;
  overallUtilization: TelemetryMetric;
  temperature: TelemetryMetric;
  primaryTemperatureSource: string | null;
  averageFrequency: TelemetryMetric;
  packagePower: TelemetryMetric;
  thermalThrottling: TelemetryMetric;
  isThermalThrottling: boolean | null;
  physicalCores: CpuCoreTelemetry[];
  logicalProcessors: CpuLogicalTelemetry[];
}

export interface MemoryTelemetry {
  deviceId: string;
  totalMemory: TelemetryMetric;
  usedMemory: TelemetryMetric;
  availableMemory: TelemetryMetric;
  utilization: TelemetryMetric;
}

export interface GpuTelemetry {
  deviceId: string;
  name: string;
  adapterKind: GpuAdapterKind;
  passiveMonitoringOnly: boolean;
  monitoringLimitationNote?: string | null;
  utilization: TelemetryMetric;
  temperature: TelemetryMetric;
  hotspotTemperature: TelemetryMetric;
  coreFrequency: TelemetryMetric;
  memoryFrequency: TelemetryMetric;
  dedicatedVramUsed: TelemetryMetric;
  dedicatedVramTotal: TelemetryMetric;
  sharedMemoryUsed: TelemetryMetric;
  power: TelemetryMetric;
  fanSpeed: TelemetryMetric;
}

export interface SmartAttributeTelemetry {
  id: string;
  name: string;
  value: number | null;
  unit: string;
  dataSource: string;
  availability: MetricAvailabilityState;
  reason?: string | null;
}

export interface PhysicalDriveTelemetry {
  deviceId: string;
  driveIndex: number;
  model: string;
  mediaType: string;
  temperature: TelemetryMetric;
  health: TelemetryMetric;
  healthSummary: string;
  smartAvailability: MetricAvailabilityState;
  smartAvailabilityReason?: string | null;
  operatingHours: TelemetryMetric;
  readRate: TelemetryMetric;
  writeRate: TelemetryMetric;
  totalDataRead: TelemetryMetric;
  totalDataWritten: TelemetryMetric;
  smartAttributes: SmartAttributeTelemetry[];
}

export interface LogicalVolumeTelemetry {
  volumeId: string;
  driveLetter: string;
  label: string;
  fileSystem: string;
  physicalDriveIndex: number | null;
  totalCapacity: TelemetryMetric;
  usedSpace: TelemetryMetric;
  availableSpace: TelemetryMetric;
  utilization: TelemetryMetric;
}

export interface StorageTelemetry {
  physicalDrives: PhysicalDriveTelemetry[];
  logicalVolumes: LogicalVolumeTelemetry[];
}

export interface CoolingSensorTelemetry {
  name: string;
  deviceName: string;
  metric: TelemetryMetric;
}

export interface CoolingTelemetry {
  fans: CoolingSensorTelemetry[];
  thermalSensors: CoolingSensorTelemetry[];
  limitationNote?: string | null;
}

export interface BatteryTelemetry {
  hasBattery: boolean;
  acAdapterStatus: string;
  chargeState: string;
  chargePercent: TelemetryMetric;
  designCapacity: TelemetryMetric;
  fullChargeCapacity: TelemetryMetric;
  batteryWear: TelemetryMetric;
  chargeCycles: TelemetryMetric;
  estimatedRemainingTime: TelemetryMetric;
  powerRate: TelemetryMetric;
}

export interface NetworkInterfaceTelemetry {
  deviceId: string;
  name: string;
  description: string;
  interfaceType: string;
  isVirtual: boolean;
  hasDefaultRoute: boolean;
  connectionStatus: string;
  isActive: boolean;
  linkSpeedMbps: number | null;
  uploadRate: TelemetryMetric;
  downloadRate: TelemetryMetric;
  sessionSent: TelemetryMetric;
  sessionReceived: TelemetryMetric;
}

export interface NetworkTelemetry {
  primaryAdapterId: string | null;
  interfaces: NetworkInterfaceTelemetry[];
}

export interface ProcessSample {
  processId: number;
  name: string;
  cpuPercent: number | null;
  cpuAvailability: MetricAvailabilityState;
  workingSetBytes: number | null;
  memoryAvailability: MetricAvailabilityState;
  note?: string | null;
}

export interface ProcessTelemetry {
  capturedAtUtc: string;
  totalProcessCount: number;
  inaccessibleProcessCount: number;
  processes: ProcessSample[];
}

export interface MetricSessionStats {
  sensorKey: string;
  unit: string;
  current: number | null;
  min: number | null;
  avg: number | null;
  max: number | null;
  validSampleCount: number;
  hardwareName?: string | null;
}

export interface HistorySamplePoint {
  timestamp: string;
  cpuTemperature: number | null;
  cpuUtilization: number | null;
  primaryGpuTemperature: number | null;
  primaryGpuUtilization: number | null;
  memoryUtilization: number | null;
  integratedGpuTemperature?: number | null;
  integratedGpuUtilization?: number | null;
  dedicatedGpuTemperature?: number | null;
  dedicatedGpuUtilization?: number | null;
}

export interface TelemetryHistoryResponse {
  range: string;
  isAvailable: boolean;
  unavailableReason: string | null;
  sessionStartedUtc: string;
  windowStartUtc: string | null;
  windowEndUtc: string | null;
  points: HistorySamplePoint[];
  stats: Record<string, MetricSessionStats>;
  integratedGpuName?: string | null;
  dedicatedGpuName?: string | null;
  primaryGpuName?: string | null;
  isPersisted?: boolean;
}

export interface TelemetrySnapshotEnvelope {
  capturedAtUtc: string;
  sampleSequence: number;
  samplingDurationMs: number;
  samplingIntervalMs: number;
  serviceState: MonitoringServiceState;
  systemUptimeSeconds: number | null;
  sensorErrorCount: number;
  inventory: HardwareInventory;
  cpu: CpuTelemetry;
  memory: MemoryTelemetry;
  gpus: GpuTelemetry[];
  storage: StorageTelemetry;
  cooling: CoolingTelemetry;
  battery: BatteryTelemetry;
  network: NetworkTelemetry;
  totalProcessCount: number;
  inaccessibleProcessCount: number;
  sessionStartedUtc: string;
  historySampleCount: number;
  sessionStats: Record<string, MetricSessionStats>;
  latestHistoryPoint: HistorySamplePoint;
}

export type MonitoringMode = 'Standard' | 'Advanced';

export type ElevationState =
  | 'Inactive'
  | 'PendingUac'
  | 'Connected'
  | 'DeniedByUser'
  | 'BlockedUntrustedLocation'
  | 'Unavailable'
  | 'Error';

export interface MonitoringModeStatus {
  activeMode: MonitoringMode;
  requestedMode: MonitoringMode;
  activeGpuPollingOptIn: boolean;
  elevationState: ElevationState;
  isElevatedHelperRunning: boolean;
  isTrustedDeploymentLocation: boolean;
  isPawnIoInstalled: boolean;
  pawnIoVersion: string | null;
  statusMessage: string;
  missingPrerequisites: string[];
  trustedLocationGuidance?: string | null;
}

export type DefenderProtectionState =
  | 'Active'
  | 'Passive'
  | 'ReplacedByThirdParty'
  | 'Disabled'
  | 'Unavailable';

export interface RegisteredAntivirusProduct {
  displayName: string;
  isEnabled: boolean;
  isUpToDate: boolean;
  isWindowsDefender: boolean;
}

export interface DefenderStatus {
  capturedAtUtc: string;
  protectionState: DefenderProtectionState;
  summary: string;
  runningMode: string | null;
  serviceEnabled: boolean | null;
  antivirusEnabled: boolean | null;
  realTimeProtectionEnabled: boolean | null;
  behaviorMonitorEnabled: boolean | null;
  tamperProtected: boolean | null;
  signatureVersion: string | null;
  signatureLastUpdatedUtc: string | null;
  lastQuickScanUtc: string | null;
  lastFullScanUtc: string | null;
  registeredProducts: RegisteredAntivirusProduct[];
  dataSource: string;
  usedElevatedAccess: boolean;
  unavailableReason?: string | null;
}

export type ActivityCategory =
  | 'System'
  | 'Monitoring'
  | 'Diagnostics'
  | 'Maintenance'
  | 'Security'
  | 'Persistence';

export type ActivitySeverity = 'Info' | 'Warning' | 'Critical';

export type ActivityResult = 'Success' | 'Denied' | 'Failed' | 'Warning' | 'Info';

export interface ActivityEventRecord {
  id: number;
  timestampUtc: string;
  category: ActivityCategory;
  severity: ActivitySeverity;
  eventType: string;
  title: string;
  description: string;
  result: ActivityResult;
  details?: string | null;
}

export interface ActivityLogQuery {
  keyword?: string;
  category?: string;
  severity?: string;
  range?: string;
  page?: number;
  pageSize?: number;
}

export interface ActivityLogPageResult {
  items: ActivityEventRecord[];
  totalCount: number;
  page: number;
  pageSize: number;
  totalPages: number;
  isStorageAvailable: boolean;
  storageError?: string | null;
}

export interface ActivityExportResult {
  exported: boolean;
  canceled: boolean;
  format: string;
  filePath?: string | null;
  exportedCount: number;
  message: string;
}

export interface StorageStatistics {
  databasePath: string;
  databaseSizeBytes: number;
  schemaVersion: number;
  journalMode: string;
  isHealthy: boolean;
  lastError?: string | null;
  telemetrySampleCount: number;
  telemetryTickCount: number;
  activityEventCount: number;
  oldestTelemetryUtc?: string | null;
  newestTelemetryUtc?: string | null;
  oldestActivityUtc?: string | null;
  newestActivityUtc?: string | null;
  telemetryRetentionDays: number;
  activityRetentionDays: number;
}

export interface ClearDataResult {
  target: string;
  cleared: boolean;
  deletedRecords: number;
  message: string;
}

export type DiagnosticDomain = 'System' | 'Storage' | 'Integrity' | 'Power';

export type DiagnosticCheckSpeed = 'Quick' | 'Comprehensive';

export type DiagnosticCheckStatus =
  | 'NotRun'
  | 'Running'
  | 'Passed'
  | 'FindingsDetected'
  | 'Failed'
  | 'Cancelled'
  | 'Unavailable'
  | 'Inconclusive';

export interface DiagnosticCheckDefinition {
  checkId: string;
  domain: DiagnosticDomain;
  displayName: string;
  description: string;
  speed: DiagnosticCheckSpeed;
  requiresElevation: boolean;
  requiresVolumeSelection: boolean;
  isServicingOperation: boolean;
  caveatNote?: string | null;
}

export interface DiagnosticFinding {
  title: string;
  detail: string;
  severity: string;
  recommendation?: string | null;
}

export interface DiagnosticCheckResult {
  id: number;
  runGroupId: string;
  checkId: string;
  domain: DiagnosticDomain;
  displayName: string;
  status: DiagnosticCheckStatus;
  startedAtUtc: string;
  completedAtUtc: string;
  durationMs: number;
  usedElevation: boolean;
  exitCode?: number | null;
  dataSource: string;
  summary: string;
  findings: DiagnosticFinding[];
  rawOutputExcerpt?: string | null;
  reportFilePath?: string | null;
}

export interface DiagnosticRunProgress {
  isRunning: boolean;
  activeRunGroupId?: string | null;
  activeCheckId?: string | null;
  activeCheckName?: string | null;
  activeCheckIsServicing: boolean;
  cancellationRequested: boolean;
  completedCount: number;
  totalCount: number;
  statusMessage?: string | null;
  startedAtUtc?: string | null;
}

export interface DiagnosticsStateSnapshot {
  catalog: DiagnosticCheckDefinition[];
  progress: DiagnosticRunProgress;
  latestByCheckId: Record<string, DiagnosticCheckResult>;
  recentResults: DiagnosticCheckResult[];
}

export interface DiagnosticRunStartResponse {
  started: boolean;
  runGroupId?: string | null;
  message: string;
}

export interface DiagnosticCancelResponse {
  accepted: boolean;
  deferredForServicing: boolean;
  message: string;
}

export interface BatteryReportExportResult {
  exported: boolean;
  canceled: boolean;
  filePath?: string | null;
  message: string;
}
