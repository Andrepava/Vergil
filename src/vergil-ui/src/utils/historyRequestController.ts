import type {
  GpuDeviceInfo,
  GpuTelemetry,
  HistoryRange,
  HistorySamplePoint,
  MetricSessionStats,
  TelemetryHistoryResponse
} from '../types/telemetry';

export type HistoryLoadStatus = 'idle' | 'loading' | 'available' | 'unavailable' | 'failed';

export interface HistoryViewState {
  selectedRange: HistoryRange;
  loadedRange: HistoryRange | null;
  activeRequestId: number;
  status: HistoryLoadStatus;
  isRangeAvailable: boolean;
  unavailableReason: string | null;
  errorMessage: string | null;
  points: HistorySamplePoint[];
  stats: Record<string, MetricSessionStats>;
  integratedGpuName: string | null;
  dedicatedGpuName: string | null;
  gpuNamesByDeviceId: Record<string, string>;
  hasLegacyRoleGpuHistory: boolean;
}

const SESSION_RANGE_WINDOW_MS: Partial<Record<HistoryRange, number>> = {
  '5m': 5 * 60 * 1000,
  '15m': 15 * 60 * 1000,
  '1h': 60 * 60 * 1000
};

export function getGpuAdapterSensorKey(deviceId: string, metricSuffix: 'temperature' | 'utilization'): string {
  return `gpu:adapter:${deviceId}:${metricSuffix}`;
}

export function isPersistedHistoryRange(range: HistoryRange): boolean {
  return range === '24h' || range === '7d';
}

export function isVerifiedPersistentGpuId(deviceId: string | null | undefined): boolean {
  if (!deviceId) return false;
  const lower = deviceId.trim().toLowerCase();
  return (
    (lower.startsWith('gpu:pnp:') && lower.length > 'gpu:pnp:'.length) ||
    (lower.startsWith('gpu:pci:') && lower.length > 'gpu:pci:'.length) ||
    (lower.startsWith('gpu:uuid:') && lower.length > 'gpu:uuid:'.length)
  );
}

/**
 * R1 (V-19 / 011D-R2): Resolves the canonical verified persistent GPU key assigned by the backend
 * without independently reconstructing incompatible persistent keys in the frontend.
 */
export function resolveGpuVerifiedPersistentId(
  gpu: GpuTelemetry,
  inv?: GpuDeviceInfo | null
): string | null {
  if (!inv || inv.deviceId !== gpu.deviceId || inv.identityConflict) return null;
  const discovered = inv.hasVerifiedIdentity ? inv.persistentHardwareId ?? inv.deviceId : null;
  const sampled = gpu.hasVerifiedPersistentIdentity ? gpu.persistentHardwareId ?? gpu.deviceId : null;
  if (discovered && sampled && discovered !== sampled) return null;
  const key = sampled ?? discovered;
  return isVerifiedPersistentGpuId(key) ? key!.trim().toLowerCase() : null;
}

/**
 * R2 (V-25 / 011D-R2): Strictly resolves statistics originating from the currently selected historical range.
 * Returns null whenever the range is unavailable/failed/loading, missing the sensor key, or has zero valid samples —
 * never silently falling back to sessionStats.
 */
export function resolveRangeMetricStats(
  rangeStats: Record<string, MetricSessionStats>,
  sensorKey: string | null | undefined,
  isRangeAvailable: boolean
): MetricSessionStats | null {
  if (!isRangeAvailable || !sensorKey) {
    return null;
  }
  const stat = rangeStats[sensorKey];
  if (!stat || stat.validSampleCount <= 0) {
    return null;
  }
  return stat;
}

/**
 * R1 + R2 (V-19 / V-25 / 011D-R2):
 * - Selects the GPU strictly by its stable session GpuTelemetry.deviceId.
 * - Uses stable session deviceId for session ranges (5m/15m/1h) and canonical verified persistentHardwareId
 *   for persisted ranges (24h/7d), keeping unverified adapters isolated from cross-session history.
 * - Resolves selected-range temperature and utilization statistics strictly from rangeStats (never silently
 *   falling back to sessionStats), while exposing explicit session statistics separately.
 */
export function resolveSelectedGpuBinding(
  gpus: GpuTelemetry[],
  invList: GpuDeviceInfo[],
  selectedDeviceId: string | null,
  historyPoints: HistorySamplePoint[],
  rangeStats: Record<string, MetricSessionStats>,
  selectedRange: HistoryRange = '15m',
  isRangeAvailable = true,
  sessionStats?: Record<string, MetricSessionStats>
) {
  const matches = gpus.filter(gpu => {
    const inv = invList.find(item => item.deviceId === gpu.deviceId);
    return selectedDeviceId !== null && (isVerifiedPersistentGpuId(selectedDeviceId)
      ? resolveGpuVerifiedPersistentId(gpu, inv) === selectedDeviceId
      : gpu.deviceId === selectedDeviceId);
  });
  if (matches.length !== 1) return null;
  const gpu = matches[0];
  const inventories = invList.filter(item => item.deviceId === gpu.deviceId);
  if (inventories.length !== 1) return null;
  const inv = inventories[0];
  const verifiedPersistentId = resolveGpuVerifiedPersistentId(gpu, inv);
  const hasVerifiedPersistentIdentity = verifiedPersistentId !== null;
  const persistedRange = isPersistedHistoryRange(selectedRange);
  const historyDeviceId = persistedRange ? verifiedPersistentId : gpu.deviceId;

  const adapterTempStatKey = getGpuAdapterSensorKey(historyDeviceId ?? gpu.deviceId, 'temperature');
  const adapterUtilStatKey = getGpuAdapterSensorKey(historyDeviceId ?? gpu.deviceId, 'utilization');

  const adapterTempAccessor = (p: HistorySamplePoint): number | null => {
    if (!isRangeAvailable || !historyDeviceId) return null;
    return p.gpuTemperaturesByDeviceId?.[historyDeviceId] ?? null;
  };
  const adapterUtilAccessor = (p: HistorySamplePoint): number | null => {
    if (!isRangeAvailable || !historyDeviceId) return null;
    return p.gpuUtilizationsByDeviceId?.[historyDeviceId] ?? null;
  };

  const hasAdapterTempData =
    isRangeAvailable && historyDeviceId !== null && historyPoints.some((p) => adapterTempAccessor(p) !== null);
  const hasAdapterUtilData =
    isRangeAvailable && historyDeviceId !== null && historyPoints.some((p) => adapterUtilAccessor(p) !== null);

  const adapterTempStats = historyDeviceId
    ? resolveRangeMetricStats(rangeStats, adapterTempStatKey, isRangeAvailable)
    : null;
  const adapterUtilStats = historyDeviceId
    ? resolveRangeMetricStats(rangeStats, adapterUtilStatKey, isRangeAvailable)
    : null;

  const sessionTempStatKey = getGpuAdapterSensorKey(gpu.deviceId, 'temperature');
  const sessionUtilStatKey = getGpuAdapterSensorKey(gpu.deviceId, 'utilization');
  const sessionTempStats = sessionStats
    ? resolveRangeMetricStats(sessionStats, sessionTempStatKey, true)
    : null;
  const sessionUtilStats = sessionStats
    ? resolveRangeMetricStats(sessionStats, sessionUtilStatKey, true)
    : null;

  return {
    gpu,
    inv,
    historyDeviceId,
    verifiedPersistentId,
    adapterTempStatKey,
    adapterUtilStatKey,
    adapterTempAccessor,
    adapterUtilAccessor,
    hasAdapterTempData,
    hasAdapterUtilData,
    adapterTempStats,
    adapterUtilStats,
    sessionTempStats,
    sessionUtilStats,
    hasVerifiedPersistentIdentity
  };
}

export function createInitialHistoryState(initialRange: HistoryRange = '15m'): HistoryViewState {
  return {
    selectedRange: initialRange,
    loadedRange: null,
    activeRequestId: 0,
    status: 'idle',
    isRangeAvailable: false,
    unavailableReason: null,
    errorMessage: null,
    points: [],
    stats: {},
    integratedGpuName: null,
    dedicatedGpuName: null,
    gpuNamesByDeviceId: {},
    hasLegacyRoleGpuHistory: false
  };
}

/**
 * V-25: Computes window statistics matching backend TelemetryHistoryTracker / SqlitePersistenceStore semantics.
 * Current reflects strictly the latest sampling tick in the window (null when latest tick has no valid value),
 * while Min/Avg/Max/ValidSampleCount and LastKnownValue + LastKnownTimestampUtc preserve earlier valid samples.
 */
export function computeWindowStats(
  points: HistorySamplePoint[],
  gpuNamesByDeviceId?: Record<string, string>
): Record<string, MetricSessionStats> {
  const calc = (
    key: string,
    unit: string,
    accessor: (p: HistorySamplePoint) => number | null | undefined,
    hardwareName?: string | null,
    hardwareId?: string | null
  ): MetricSessionStats => {
    let current: number | null = null;
    let lastKnownValue: number | null = null;
    let lastKnownTimestampUtc: string | null = null;
    let min = Infinity;
    let max = -Infinity;
    let sum = 0;
    let count = 0;

    for (const p of points) {
      const v = accessor(p);
      if (v !== null && v !== undefined && Number.isFinite(v)) {
        current = v;
        lastKnownValue = v;
        lastKnownTimestampUtc = p.timestamp;
        if (v < min) min = v;
        if (v > max) max = v;
        sum += v;
        count++;
      } else {
        current = null;
      }
    }

    if (count === 0) {
      return {
        sensorKey: key,
        unit,
        current: null,
        min: null,
        avg: null,
        max: null,
        validSampleCount: 0,
        hardwareName: hardwareName ?? null,
        hardwareId: hardwareId ?? null,
        lastKnownValue: null,
        lastKnownTimestampUtc: null
      };
    }

    return {
      sensorKey: key,
      unit,
      current: current !== null ? Math.round(current * 100) / 100 : null,
      min: Math.round(min * 100) / 100,
      avg: Math.round((sum / count) * 100) / 100,
      max: Math.round(max * 100) / 100,
      validSampleCount: count,
      hardwareName: hardwareName ?? null,
      hardwareId: hardwareId ?? null,
      lastKnownValue: lastKnownValue !== null ? Math.round(lastKnownValue * 100) / 100 : null,
      lastKnownTimestampUtc
    };
  };

  const result: Record<string, MetricSessionStats> = {
    'cpu:temperature': calc('cpu:temperature', '°C', (p) => p.cpuTemperature, 'CPU'),
    'cpu:utilization': calc('cpu:utilization', '%', (p) => p.cpuUtilization, 'CPU'),
    'gpu:primary:temperature': calc('gpu:primary:temperature', '°C', (p) => p.primaryGpuTemperature),
    'gpu:primary:utilization': calc('gpu:primary:utilization', '%', (p) => p.primaryGpuUtilization),
    'gpu:integrated:temperature': calc('gpu:integrated:temperature', '°C', (p) => p.integratedGpuTemperature),
    'gpu:integrated:utilization': calc('gpu:integrated:utilization', '%', (p) => p.integratedGpuUtilization),
    'gpu:dedicated:temperature': calc('gpu:dedicated:temperature', '°C', (p) => p.dedicatedGpuTemperature),
    'gpu:dedicated:utilization': calc('gpu:dedicated:utilization', '%', (p) => p.dedicatedGpuUtilization),
    'memory:utilization': calc('memory:utilization', '%', (p) => p.memoryUtilization, 'Memory')
  };

  const adapterIds = new Set<string>(Object.keys(gpuNamesByDeviceId ?? {}));
  for (const p of points) {
    if (p.gpuTemperaturesByDeviceId) {
      for (const id of Object.keys(p.gpuTemperaturesByDeviceId)) adapterIds.add(id);
    }
    if (p.gpuUtilizationsByDeviceId) {
      for (const id of Object.keys(p.gpuUtilizationsByDeviceId)) adapterIds.add(id);
    }
  }

  for (const id of adapterIds) {
    const hwName = gpuNamesByDeviceId?.[id] ?? null;
    const tempKey = getGpuAdapterSensorKey(id, 'temperature');
    const utilKey = getGpuAdapterSensorKey(id, 'utilization');
    result[tempKey] = calc(tempKey, '°C', (p) => p.gpuTemperaturesByDeviceId?.[id], hwName, id);
    result[utilKey] = calc(utilKey, '%', (p) => p.gpuUtilizationsByDeviceId?.[id], hwName, id);
  }

  return result;
}

/**
 * V-25: Starts a new correlated history request.
 * Monotonically advances activeRequestId so any older in-flight request (even for the same range)
 * is guaranteed to be rejected if it resolves later. Clears mismatched points immediately when switching ranges.
 */
export function beginHistoryRequest(
  state: HistoryViewState,
  requestedRange: HistoryRange
): { nextState: HistoryViewState; requestId: number } {
  const requestId = state.activeRequestId + 1;
  const switchingRange = state.loadedRange !== requestedRange;

  const nextState: HistoryViewState = {
    ...state,
    selectedRange: requestedRange,
    loadedRange: switchingRange ? null : state.loadedRange,
    activeRequestId: requestId,
    status: 'loading',
    isRangeAvailable: false,
    unavailableReason: null,
    errorMessage: null,
    points: switchingRange ? [] : state.points,
    stats: switchingRange ? {} : state.stats
  };

  return { nextState, requestId };
}

/**
 * V-25: Applies a completed history response strictly if (requestId, requestedRange) match the active request.
 * Rejects stale/out-of-order responses, mismatched response ranges, and never marks failed requests available.
 */
export function applyHistoryResponse(
  state: HistoryViewState,
  requestId: number,
  requestedRange: HistoryRange,
  response: TelemetryHistoryResponse | null,
  errorDetail?: string | null
): HistoryViewState {
  // Reject stale responses from superseded requests (including repeated requests for the same range).
  if (requestId !== state.activeRequestId || requestedRange !== state.selectedRange) {
    return state;
  }

  // Failed request (host null response or rejected promise): never mark available, never retain stale range data.
  if (!response) {
    const detail = errorDetail?.trim() || `Failed to load telemetry history for range '${requestedRange}'.`;
    return {
      ...state,
      loadedRange: null,
      status: 'failed',
      isRangeAvailable: false,
      unavailableReason: detail,
      errorMessage: detail,
      points: [],
      stats: {}
    };
  }

  // Guard against host/bridge returning a payload belonging to a different range than requested.
  const normalizedRespRange = (response.range ?? '').trim().toLowerCase();
  if (normalizedRespRange !== requestedRange) {
    const detail = `History response range mismatch: requested '${requestedRange}' but received '${response.range ?? 'unknown'}'.`;
    return {
      ...state,
      loadedRange: null,
      status: 'failed',
      isRangeAvailable: false,
      unavailableReason: detail,
      errorMessage: detail,
      points: [],
      stats: {}
    };
  }

  if (!response.isAvailable) {
    return {
      ...state,
      loadedRange: requestedRange,
      status: 'unavailable',
      isRangeAvailable: false,
      unavailableReason: response.unavailableReason ?? `Historical range '${requestedRange}' is unavailable.`,
      errorMessage: null,
      points: [],
      stats: {},
      integratedGpuName: response.integratedGpuName ?? null,
      dedicatedGpuName: response.dedicatedGpuName ?? null,
      gpuNamesByDeviceId: response.gpuNamesByDeviceId ?? {},
      hasLegacyRoleGpuHistory: Boolean(response.hasLegacyRoleGpuHistory)
    };
  }

  // Legitimately available range (may have 0 points if empty — distinctly represented as available + empty).
  return {
    ...state,
    loadedRange: requestedRange,
    status: 'available',
    isRangeAvailable: true,
    unavailableReason: null,
    errorMessage: null,
    points: response.points ?? [],
    stats: response.stats ?? {},
    integratedGpuName: response.integratedGpuName ?? null,
    dedicatedGpuName: response.dedicatedGpuName ?? null,
    gpuNamesByDeviceId: response.gpuNamesByDeviceId ?? {},
    hasLegacyRoleGpuHistory: Boolean(response.hasLegacyRoleGpuHistory)
  };
}

/**
 * V-25: Appends a newly received live sample ONLY when a matching session range (5m/15m/1h) is active and available.
 * Never mutates failed, loading, unavailable, or persisted (24h/7d) views, and never relabels duplicate/older timestamps.
 */
export function appendLiveSampleToHistory(
  state: HistoryViewState,
  point: HistorySamplePoint | null | undefined,
  liveGpuNamesByDeviceId?: Record<string, string>
): HistoryViewState {
  if (!point || state.status !== 'available' || state.loadedRange !== state.selectedRange) {
    return state;
  }

  const windowMs = SESSION_RANGE_WINDOW_MS[state.selectedRange];
  if (!windowMs) {
    return state;
  }

  const incomingMs = new Date(point.timestamp).getTime();
  if (!Number.isFinite(incomingMs)) {
    return state;
  }

  const prev = state.points;
  if (prev.length > 0) {
    const lastMs = new Date(prev[prev.length - 1].timestamp).getTime();
    if (Number.isFinite(lastMs) && incomingMs <= lastMs) {
      return state;
    }
  }

  const cutoffMs = incomingMs - windowMs;
  const next = [...prev, point].filter((p) => {
    const t = new Date(p.timestamp).getTime();
    return Number.isFinite(t) && t >= cutoffMs;
  });
  const bounded = next.length > 1800 ? next.slice(next.length - 1800) : next;
  const mergedGpuNames = { ...state.gpuNamesByDeviceId, ...(liveGpuNamesByDeviceId ?? {}) };

  return {
    ...state,
    points: bounded,
    gpuNamesByDeviceId: mergedGpuNames,
    stats: computeWindowStats(bounded, mergedGpuNames)
  };
}

/**
 * Stateful async coordinator used by both App.tsx and automated behavioral tests to verify
 * out-of-order responses, rapid range switching, failed requests, and repeated same-range requests.
 */
export function createHistoryRequestCoordinator(
  fetcher: (range: HistoryRange) => Promise<TelemetryHistoryResponse | null>,
  onStateChange?: (state: HistoryViewState) => void,
  initialRange: HistoryRange = '15m'
) {
  let state = createInitialHistoryState(initialRange);

  const commit = (next: HistoryViewState) => {
    state = next;
    onStateChange?.(state);
    return state;
  };

  return {
    getState: () => state,

    requestRange: async (range: HistoryRange): Promise<HistoryViewState> => {
      const { nextState, requestId } = beginHistoryRequest(state, range);
      commit(nextState);

      try {
        const resp = await fetcher(range);
        return commit(applyHistoryResponse(state, requestId, range, resp));
      } catch (err) {
        const msg = err instanceof Error ? err.message : String(err);
        return commit(applyHistoryResponse(state, requestId, range, null, msg));
      }
    },

    ingestLiveSample: (point: HistorySamplePoint | null | undefined, gpuNames?: Record<string, string>) => {
      const next = appendLiveSampleToHistory(state, point, gpuNames);
      if (next !== state) {
        commit(next);
      }
      return state;
    },

    resetNoHost: (range: HistoryRange) => {
      const { nextState } = beginHistoryRequest(state, range);
      return commit({
        ...nextState,
        loadedRange: range,
        status: 'unavailable',
        isRangeAvailable: false,
        unavailableReason: `Historical range '${range}' requires the VERGIL desktop host.`
      });
    }
  };
}
