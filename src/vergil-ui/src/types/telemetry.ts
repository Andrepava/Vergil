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
  identityConflict?: boolean;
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
  pnpDeviceId?: string | null;
  pciBusId?: string | null;
  pciVendorId?: number | null;
  pciDeviceId?: number | null;
  pciSubsystemId?: number | null;
  hasVerifiedIdentity?: boolean;
  persistentHardwareId?: string | null;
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
  presenceUnknown?: boolean;
  deviceId: string | null;
  name: string | null;
  chemistry: string | null;
  designCapacityMWh: number | null;
  isRelativeCapacity?: boolean;
  batteryCount?: number;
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
  pnpDeviceId?: string | null;
  pciBusId?: string | null;
  adapterUuid?: string | null;
  criticalTemperatureC?: number | null;
  criticalTemperatureSource?: string | null;
  hasVerifiedPersistentIdentity?: boolean;
  persistentHardwareId?: string | null;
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

export interface NvmeHealthTelemetry {
  criticalWarning: number | null;
  criticalWarningAvailability: MetricAvailabilityState;
  availableSparePercent: number | null;
  availableSpareAvailability: MetricAvailabilityState;
  availableSpareThresholdPercent: number | null;
  availableSpareThresholdAvailability: MetricAvailabilityState;
  percentageUsed: number | null;
  percentageUsedAvailability: MetricAvailabilityState;
  mediaErrors: number | null;
  mediaErrorsAvailability: MetricAvailabilityState;
  dataSource: string;
  isPartialCoverage?: boolean;
  coverageNote?: string | null;
  mediaErrorsIsApproximate?: boolean;
}

export interface PhysicalDriveTelemetry {
  deviceId: string;
  driveIndex: number;
  model: string;
  mediaType: string;
  temperature: TelemetryMetric;
  health: TelemetryMetric;
  healthSummary: string;
  windowsHealthStatus?: string | null;
  isNvme?: boolean;
  smartAvailability: MetricAvailabilityState;
  smartAvailabilityReason?: string | null;
  operatingHours: TelemetryMetric;
  readRate: TelemetryMetric;
  writeRate: TelemetryMetric;
  totalDataRead: TelemetryMetric;
  totalDataWritten: TelemetryMetric;
  smartAttributes: SmartAttributeTelemetry[];
  nvmeHealth?: NvmeHealthTelemetry | null;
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
  targetSpeed?: TelemetryMetric | null;
}

export interface CoolingTelemetry {
  fans: CoolingSensorTelemetry[];
  thermalSensors: CoolingSensorTelemetry[];
  limitationNote?: string | null;
}

export interface BatteryDeviceTelemetry {
  deviceId: string;
  name: string;
  chemistry: string | null;
  isRelativeCapacity: boolean;
  capacityUnit: string;
  chargeState: string;
  chargePercent: TelemetryMetric;
  designCapacity: TelemetryMetric;
  fullChargeCapacity: TelemetryMetric;
  batteryWear: TelemetryMetric;
  chargeCycles: TelemetryMetric;
  powerRate: TelemetryMetric;
  observationFailed?: boolean;
  observationFailureReason?: string | null;
}

export interface BatteryTelemetry {
  hasBattery: boolean;
  presenceUnknown?: boolean;
  acAdapterStatus: string;
  chargeState: string;
  chargePercent: TelemetryMetric;
  designCapacity: TelemetryMetric;
  fullChargeCapacity: TelemetryMetric;
  batteryWear: TelemetryMetric;
  chargeCycles: TelemetryMetric;
  estimatedRemainingTime: TelemetryMetric;
  powerRate: TelemetryMetric;
  isRelativeCapacity?: boolean;
  measurementLimitationNote?: string | null;
  devices?: BatteryDeviceTelemetry[] | null;
  detectedBatteryCount?: number;
  observedBatteryCount?: number;
  hasIncompleteBatteryCoverage?: boolean;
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
  hardwareId?: string | null;
  isLegacyRoleAggregate?: boolean;
  lastKnownValue?: number | null;
  lastKnownTimestampUtc?: string | null;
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
  gpuTemperaturesByDeviceId?: Record<string, number | null> | null;
  gpuUtilizationsByDeviceId?: Record<string, number | null> | null;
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
  gpuNamesByDeviceId?: Record<string, string> | null;
  hasLegacyRoleGpuHistory?: boolean;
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
  | 'Unavailable'
  | 'UnknownOrContradictory';

export type SecurityProductIdentityKind = 'MicrosoftDefender' | 'ThirdPartyAntivirus' | 'Unknown';
export type SecurityProductProtectionStatus = 'Enabled' | 'Disabled' | 'Unknown';
export type SecurityProductDefinitionStatus = 'UpToDate' | 'OutOfDate' | 'Unknown';

export interface RegisteredAntivirusProduct {
  displayName: string;
  isEnabled: boolean | null;
  isUpToDate: boolean | null;
  isWindowsDefender: boolean;
  identityKind?: SecurityProductIdentityKind | null;
  instanceGuid?: string | null;
  signedProductExePath?: string | null;
  signedReportingExePath?: string | null;
  protectionStatus?: SecurityProductProtectionStatus | null;
  definitionStatus?: SecurityProductDefinitionStatus | null;
  rawProductState?: number | null;
  productStateParseError?: string | null;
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
  securityCenterQuerySucceeded?: boolean;
  defenderProviderQuerySucceeded?: boolean;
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
  failed?: boolean;
  isTruncated?: boolean;
  totalMatchingCount?: number;
  appliedLimit?: number;
  error?: string | null;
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
  droppedTelemetryBatchCount?: number;
  droppedTelemetrySampleCount?: number;
  failedWriteCount?: number;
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

export type MaintenanceCategory = 'Cleanup' | 'WindowsMaintenance' | 'SystemRepair';

export type MaintenanceOperationStatus =
  | 'NotRun'
  | 'PreviewReady'
  | 'Running'
  | 'Completed'
  | 'PartiallyCompleted'
  | 'Failed'
  | 'Cancelled'
  | 'Skipped'
  | 'Unavailable'
  | 'Inconclusive'
  | 'PendingReconciliation'
  | 'ConfirmedNotStarted'
  | 'DelegatedToNativeInterface';

export interface MaintenanceOperationDefinition {
  operationId: string;
  category: MaintenanceCategory;
  displayName: string;
  purpose: string;
  consequences: string;
  expectedDuration: string;
  requiresElevation: boolean;
  isServicingOperation: boolean;
  supportsPreview: boolean;
  isIrreversible: boolean;
  usesWindowsUpdate: boolean;
  mayRequireRestart: boolean;
  exactCommandOrScope: string;
  delegatesToNativeInterface?: boolean;
  directExecutionWithheld?: boolean;
  nativeToolTarget?: string | null;
}

export interface TempFileCandidate {
  candidateId: string;
  directoryLabel: string;
  relativeName: string;
  canonicalPath: string;
  sizeBytes: number;
  lastWriteUtc: string;
  volumeSerial: number;
  fileIndex: number;
  eligibilityClass?: string;
  defaultSelected?: boolean;
}

export interface TempCleanupPreview {
  previewId: string;
  createdAtUtc: string;
  scannedRoots: string[];
  eligibleFileCount: number;
  estimatedRecoverableBytes: number;
  excludedActiveOrRecentCount: number;
  excludedLockedCount: number;
  excludedReparseOrHardLinkCount: number;
  excludedProtectedCount: number;
  sampleCandidates: TempFileCandidate[];
  notes: string[];
  excludedUnclassifiedOrPersonalCount?: number;
  isTruncated?: boolean;
  previewCandidateLimit?: number;
  omittedEligibleCount?: number;
  directDeletionWithheld?: boolean;
  observedFileCount?: number;
  observedTotalBytes?: number;
}

export interface RecycleBinPreview {
  previewId: string;
  createdAtUtc: string;
  itemCount: number;
  estimatedRecoverableBytes: number;
  isAvailable: boolean;
  unavailableReason?: string | null;
  isSnapshotEstimate?: boolean;
  directPurgeWithheld?: boolean;
  snapshotDisclaimer?: string | null;
}

export interface MaintenanceRecommendation {
  operationId: string;
  title: string;
  reason: string;
  sourceDiagnosticCheckId: string;
  sourceCompletedAtUtc: string;
}

export interface MaintenanceExecutionResult {
  id: number;
  operationId: string;
  category: MaintenanceCategory;
  displayName: string;
  status: MaintenanceOperationStatus;
  startedAtUtc: string;
  completedAtUtc: string;
  durationMs: number;
  usedElevation: boolean;
  exitCode?: number | null;
  deletedFileCount: number;
  deletedBytes: number;
  skippedCount: number;
  failedCount: number;
  restartRecommended: boolean;
  dataSource: string;
  summary: string;
  details: string[];
  rawOutputExcerpt?: string | null;
  deletionMetricsAvailable?: boolean;
}

export interface MaintenanceProgress {
  isRunning: boolean;
  activeOperationId?: string | null;
  activeOperationName?: string | null;
  isServicingOperation: boolean;
  progressPercent?: number | null;
  statusMessage?: string | null;
  startedAtUtc?: string | null;
}

export interface DetachedServicingReconciliationRecord {
  operationId: string;
  privilegedOperation: string;
  jobId?: string | null;
  startedAtUtc: string;
  detachedProcessId?: number | null;
  captureFilePath?: string | null;
  reason: string;
  requestId?: string | null;
  startupIndeterminate?: boolean;
  reconciliationState?: string;
}

export interface MaintenanceStateSnapshot {
  catalog: MaintenanceOperationDefinition[];
  progress: MaintenanceProgress;
  latestTempPreview?: TempCleanupPreview | null;
  latestRecycleBinPreview?: RecycleBinPreview | null;
  recommendations: MaintenanceRecommendation[];
  latestByOperationId: Record<string, MaintenanceExecutionResult>;
  recentResults: MaintenanceExecutionResult[];
  unresolvedServicingOperations?: DetachedServicingReconciliationRecord[];
}

export interface MaintenanceReconcileResponse {
  attempted: boolean;
  remainingUnresolvedCount: number;
  resolvedCount: number;
  message: string;
}

export interface MaintenancePreviewResponse {
  ok: boolean;
  operationId: string;
  message: string;
  tempPreview?: TempCleanupPreview | null;
  recycleBinPreview?: RecycleBinPreview | null;
}

export interface MaintenanceExecuteResponse {
  started: boolean;
  operationId: string;
  message: string;
}

export type SecurityOperationKind =
  | 'DefenderSignatureUpdate'
  | 'DefenderQuickScan'
  | 'WinGetPackageUpdate';

export type SecurityOperationStatus =
  | 'NotRun'
  | 'Running'
  | 'Completed'
  | 'PartiallyCompleted'
  | 'RestartRequired'
  | 'Skipped'
  | 'Failed'
  | 'Unavailable'
  | 'Inconclusive'
  | 'PendingReconciliation';

export interface WinGetCapabilityInfo {
  isAvailable: boolean;
  version?: string | null;
  executablePath?: string | null;
  configuredSources: string[];
  unavailableReason?: string | null;
  packageFullName?: string | null;
  trustVerificationSummary?: string | null;
  revocationCheckedOnline?: boolean;
  directExecutionWithheld?: boolean;
  directExecutionWithheldReason?: string | null;
}

export type WinGetOutcomeReason = 'NoInstaller' | 'Integrity' | 'NotApplicable' | 'InUse'
  | 'Pinned' | 'Cancelled' | 'Busy' | 'Agreements' | 'DifferentVersion' | 'ReportedSuccess' | 'HistoryUnavailable';

export interface WinGetAvailableUpdate {
  selectionReason?: WinGetOutcomeReason | null;
  selectable?: boolean;
  retryOperationId?: string | null;
  name: string;
  packageId: string;
  installedVersion: string;
  availableVersion: string;
  source: string;
  isAmbiguous: boolean;
  ambiguityReason?: string | null;
}

export interface WinGetDiscoveryResult {
  discoveredAtUtc: string;
  succeeded: boolean;
  capability: WinGetCapabilityInfo;
  updates: WinGetAvailableUpdate[];
  unknownVersionCount: number;
  pinnedOrFilteredCount: number;
  summary: string;
  errorMessage?: string | null;
}

export interface WinGetSelectedPackageRequest {
  retryOperationId?: string;
  packageId: string;
  source: string;
  targetVersion: string;
}

export interface SecurityOperationProgress {
  batchSummary?: Record<string, string> | null;
  isRunning: boolean;
  activeKind?: SecurityOperationKind | null;
  activeLabel?: string | null;
  completedCount: number;
  totalCount: number;
  progressPercent?: number | null;
  statusMessage?: string | null;
  startedAtUtc?: string | null;
}

export interface SecurityOperationResult {
  winGetReason?: WinGetOutcomeReason | null;
  restartDisposition?: 'None' | 'Deferred' | 'Initiated' | 'Prerequisite';
  id: number;
  operationKind: SecurityOperationKind;
  targetId: string;
  displayName: string;
  status: SecurityOperationStatus;
  startedAtUtc: string;
  completedAtUtc: string;
  durationMs: number;
  usedElevation: boolean;
  exitCode?: number | null;
  installedVersionBefore?: string | null;
  targetVersion?: string | null;
  installedVersionAfter?: string | null;
  restartRequired: boolean;
  dataSource: string;
  summary: string;
  details: string[];
  rawOutputExcerpt?: string | null;
  reconciliationState?: string | null;
}

export type UpdateRecoveryReason = 'InstallerActive' | 'InspectionUnavailable' | 'RebootRequired'
  | 'BacklogUnavailable' | 'BatchRunning' | 'NativeUnavailable' | 'PersistenceFailed';

export interface DurableSoftwareUpdateOperationRecord {
  recoveryReason?: UpdateRecoveryReason | null;
  processTreeObservationIncomplete?: boolean;
  descendantEvidenceCorrupted?: boolean;
  operationInstanceId: string;
  batchId: string;
  packageId: string;
  packageName: string;
  source: string;
  installedVersionBefore?: string | null;
  targetVersion: string;
  observedInstalledVersionAfter?: string | null;
  createdAtUtc: string;
  dispatchedAtUtc?: string | null;
  updatedAtUtc: string;
  processId?: number | null;
  reconciliationState: string;
  isResolved: boolean;
  reason?: string | null;
  bootId?: number | null;
  recoveryTimestampUtc?: string | null;
  rebootEvidenceRequired?: boolean;
  rebootEvidenceEstablished?: boolean;
  recoveryEligible?: boolean;
  recoveryBlockedReason?: string | null;
}

export interface SoftwareUpdateReconcileResponse {
  targetVersionVerified?: boolean | null;
  attempted: boolean;
  remainingUnresolvedCount: number | null;
  resolvedCount: number;
  message: string;
}

export interface InterruptedUpdateRecoveryResponse {
  recoveryReason?: UpdateRecoveryReason | null;
  auditWriteFailed?: boolean;
  cleared: boolean;
  cancelledByUser: boolean;
  operationInstanceId: string;
  packageId?: string | null;
  rebootEvidenceRequired: boolean;
  rebootEvidenceEstablished: boolean;
  message: string;
}

export interface DefenderActionAvailability {
  canUpdateSignatures: boolean;
  canRunQuickScan: boolean;
  disabledReason?: string | null;
  elevatedFallbackAvailable?: boolean;
  elevatedFallbackUnavailableReason?: string | null;
}

export interface WinGetRestartNotice {
  operationInstanceId: string;
  packageId: string;
  targetVersion: string;
  disposition: 'None' | 'Deferred' | 'Prerequisite' | 'Initiated';
  rebootVerified: boolean;
}

export interface SecurityAndUpdatesStateSnapshot {
  winGetRestartNotices?: WinGetRestartNotice[];
  defenderStatus?: DefenderStatus | null;
  defenderAvailability: DefenderActionAvailability;
  winGetCapability: WinGetCapabilityInfo;
  latestWinGetDiscovery?: WinGetDiscoveryResult | null;
  progress: SecurityOperationProgress;
  recentResults: SecurityOperationResult[];
  winGetBacklogReadError?: string | null;
  unresolvedWinGetOperations?: DurableSoftwareUpdateOperationRecord[];
}

export interface SecurityActionStartResponse {
  started: boolean;
  message: string;
}

// -----------------------------------------------------------------------------
// Task 009: Persistent Settings & Local Notifications
// -----------------------------------------------------------------------------

export type AppLanguage = 'en' | 'it';
export type UnitSystem = 'binary' | 'decimal';
export type MonitoringIntervalSeconds = 2 | 5 | 10;

export interface NotificationSettings {
  enabled: boolean;
  cpuTempEnabled: boolean;
  cpuTempThresholdC: number;
  gpuTempEnabled: boolean;
  gpuTempThresholdC: number;
  ssdTempEnabled: boolean;
  ssdTempThresholdC: number;
  smartWarningsEnabled: boolean;
  lowDiskSpaceEnabled: boolean;
  lowDiskSpaceThresholdPercent: number;
  lowBatteryEnabled: boolean;
  lowBatteryThresholdPercent: number;
  monitoringErrorsEnabled: boolean;
  operationCompletionsEnabled: boolean;
  cooldownSeconds: number;
}

export interface AppSettings {
  schemaVersion: number;
  language: AppLanguage;
  unitSystem: UnitSystem;
  monitoringIntervalSeconds: MonitoringIntervalSeconds;
  startWithWindows: boolean;
  startMinimized: boolean;
  minimizeToTrayOnClose: boolean;
  notifications: NotificationSettings;
}

export interface AppSettingsUpdateRequest {
  language?: AppLanguage;
  unitSystem?: UnitSystem;
  monitoringIntervalSeconds?: MonitoringIntervalSeconds;
  startWithWindows?: boolean;
  startMinimized?: boolean;
  minimizeToTrayOnClose?: boolean;
  notifications?: NotificationSettings;
}

export interface StartupRegistrationStatus {
  isRegistered: boolean | null;
  isCurrentPathEligible: boolean;
  currentExecutablePath: string;
  ineligibleReason?: string | null;
  entryOwnership?: 'NotPresent' | 'OwnedByCurrentVergil' | 'UnrelatedEntry' | 'Unreadable';
  registeredStartMinimized?: boolean | null;
  hasUnrelatedEntry?: boolean;
  hasStateDiscrepancy?: boolean;
  discrepancyMessage?: string | null;
  registryReadError?: string | null;
}

export interface SettingsStatePayload {
  settings: AppSettings;
  startupStatus: StartupRegistrationStatus;
  recoveredFromCorruption: boolean;
  warningMessage?: string | null;
}

export type NotificationCategory = 'Thermal' | 'Storage' | 'Battery' | 'Monitoring' | 'Operation';
export type NotificationSeverity = 'Info' | 'Warning' | 'Critical';

export interface AppNotification {
  id: number;
  notificationKey: string;
  titleKey: string;
  messageKey: string;
  parameters: Record<string, string>;
  category: NotificationCategory;
  severity: NotificationSeverity;
  title: string;
  message: string;
  createdAtUtc: string;
  isRead: boolean;
  isDismissed: boolean;
}

export interface NotificationCenterSnapshot {
  unreadCount: number;
  items: AppNotification[];
}

export type NativeWindowsToolTarget =
  | 'volumeProperties'
  | 'eventViewer'
  | 'taskManagerStartup'
  | 'windowsUpdate'
  | 'recycleBin'
  | 'windowsSecurity'
  | 'storageSettings'
  | 'microsoftStoreUpdates';

export interface NativeWindowsToolOpenResult {
  opened: boolean;
  toolTarget: string;
  volumeLetter?: string | null;
  usedFallback: boolean;
  message: string;
  followUpInstructions?: string | null;
}
