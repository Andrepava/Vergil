import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { translateMessage } from '../src/i18n/translations.ts';
import {
  computeWindowStats,
  createHistoryRequestCoordinator,
  getGpuAdapterSensorKey,
  isVerifiedPersistentGpuId,
  resolveRangeMetricStats,
  resolveSelectedGpuBinding
} from '../src/utils/historyRequestController.ts';
import { batteryPackStatusLabel, getCoolingCapabilitySummary, getGpuCapabilitySummary, storageEvidence } from '../src/utils/sensorCapabilities.ts';
import type {
  CoolingTelemetry,
  GpuDeviceInfo,
  GpuTelemetry,
  HistoryRange,
  HistorySamplePoint,
  TelemetryHistoryResponse,
  TelemetryMetric
} from '../src/types/telemetry.ts';

interface Deferred<T> {
  promise: Promise<T>;
  resolve: (value: T) => void;
  reject: (err: unknown) => void;
}

function createDeferred<T>(): Deferred<T> {
  let resolve!: (value: T) => void;
  let reject!: (err: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

function makePoint(iso: string, cpuTemp: number | null, gpuTempById?: Record<string, number | null>): HistorySamplePoint {
  return {
    timestamp: iso,
    cpuTemperature: cpuTemp,
    cpuUtilization: 25,
    primaryGpuTemperature: null,
    primaryGpuUtilization: null,
    memoryUtilization: 50,
    gpuTemperaturesByDeviceId: gpuTempById ?? null
  };
}

function makeResponse(
  range: string,
  points: HistorySamplePoint[],
  isAvailable = true,
  unavailableReason: string | null = null
): TelemetryHistoryResponse {
  return {
    range,
    isAvailable,
    unavailableReason,
    sessionStartedUtc: '2026-12-03T10:00:00.000Z',
    windowStartUtc: points.length > 0 ? points[0].timestamp : null,
    windowEndUtc: points.length > 0 ? points[points.length - 1].timestamp : null,
    points,
    stats: computeWindowStats(points)
  };
}

describe('Task 011D V-25 — Frontend History Request Correlation & Stale Protection', () => {
  it('1. Failed history request never marks range available and never retains data from another range', async () => {
    const coordinator = createHistoryRequestCoordinator(async (range) => {
      if (range === '15m') {
        return makeResponse('15m', [makePoint('2026-12-03T11:00:00.000Z', 52)]);
      }
      return null; // Simulate failed host IPC call for 24h
    });

    await coordinator.requestRange('15m');
    assert.equal(coordinator.getState().status, 'available');
    assert.equal(coordinator.getState().points.length, 1);

    await coordinator.requestRange('24h');
    const failedState = coordinator.getState();
    assert.equal(failedState.selectedRange, '24h');
    assert.equal(failedState.status, 'failed');
    assert.equal(failedState.isRangeAvailable, false);
    assert.equal(failedState.loadedRange, null);
    assert.equal(failedState.points.length, 0);
    assert.deepEqual(failedState.stats, {});
    assert.ok(failedState.errorMessage && failedState.errorMessage.includes('24h'));
  });

  it('2. Legitimately empty history is distinguished from failed and unavailable states', async () => {
    const coordinator = createHistoryRequestCoordinator(async (range) => {
      if (range === '1h') return makeResponse('1h', [], true, null);
      if (range === '7d') return makeResponse('7d', [], false, 'SQLite unavailable');
      throw new Error('Bridge timeout');
    });

    await coordinator.requestRange('1h');
    assert.equal(coordinator.getState().status, 'available');
    assert.equal(coordinator.getState().isRangeAvailable, true);
    assert.equal(coordinator.getState().points.length, 0);
    assert.equal(coordinator.getState().errorMessage, null);

    await coordinator.requestRange('7d');
    assert.equal(coordinator.getState().status, 'unavailable');
    assert.equal(coordinator.getState().isRangeAvailable, false);
    assert.equal(coordinator.getState().unavailableReason, 'SQLite unavailable');

    await coordinator.requestRange('5m');
    assert.equal(coordinator.getState().status, 'failed');
    assert.equal(coordinator.getState().isRangeAvailable, false);
    assert.equal(coordinator.getState().errorMessage, 'Bridge timeout');
  });

  it('3. Out-of-order responses reject stale earlier range data', async () => {
    const d24h = createDeferred<TelemetryHistoryResponse | null>();
    const d5m = createDeferred<TelemetryHistoryResponse | null>();

    const coordinator = createHistoryRequestCoordinator((range) =>
      range === '24h' ? d24h.promise : d5m.promise
    );

    const p1 = coordinator.requestRange('24h');
    const p2 = coordinator.requestRange('5m');

    // Second request ('5m') finishes FIRST
    d5m.resolve(makeResponse('5m', [makePoint('2026-12-03T11:59:00.000Z', 44)]));
    await p2;
    assert.equal(coordinator.getState().selectedRange, '5m');
    assert.equal(coordinator.getState().loadedRange, '5m');
    assert.equal(coordinator.getState().points[0].cpuTemperature, 44);

    // First request ('24h') finishes LATER -> MUST be ignored!
    d24h.resolve(makeResponse('24h', [makePoint('2026-12-02T12:00:00.000Z', 88)]));
    await p1;
    assert.equal(coordinator.getState().selectedRange, '5m');
    assert.equal(coordinator.getState().loadedRange, '5m');
    assert.equal(coordinator.getState().points.length, 1);
    assert.equal(coordinator.getState().points[0].cpuTemperature, 44);
  });

  it('4. Rapid range switching only applies the latest requested range', async () => {
    const deferreds = new Map<HistoryRange, Deferred<TelemetryHistoryResponse | null>>();
    const coordinator = createHistoryRequestCoordinator((range) => {
      const d = createDeferred<TelemetryHistoryResponse | null>();
      deferreds.set(range, d);
      return d.promise;
    });

    const p1 = coordinator.requestRange('15m');
    const p2 = coordinator.requestRange('1h');
    const p3 = coordinator.requestRange('24h');
    const p4 = coordinator.requestRange('7d');

    // Resolve in scrambled order: 1h -> 7d -> 15m -> 24h
    deferreds.get('1h')!.resolve(makeResponse('1h', [makePoint('2026-12-03T11:10:00.000Z', 61)]));
    deferreds.get('7d')!.resolve(makeResponse('7d', [makePoint('2026-12-01T10:00:00.000Z', 77)]));
    deferreds.get('15m')!.resolve(makeResponse('15m', [makePoint('2026-12-03T11:50:00.000Z', 51)]));
    deferreds.get('24h')!.resolve(null); // Even a late failure for an older range MUST NOT clobber 7d!

    await Promise.all([p1, p2, p3, p4]);
    const finalState = coordinator.getState();
    assert.equal(finalState.selectedRange, '7d');
    assert.equal(finalState.loadedRange, '7d');
    assert.equal(finalState.status, 'available');
    assert.equal(finalState.points[0].cpuTemperature, 77);
  });

  it('5. Repeated requests for the same range reject stale older responses', async () => {
    const queue: Deferred<TelemetryHistoryResponse | null>[] = [
      createDeferred<TelemetryHistoryResponse | null>(),
      createDeferred<TelemetryHistoryResponse | null>()
    ];
    let idx = 0;

    const coordinator = createHistoryRequestCoordinator(() => queue[idx++].promise);

    const first = coordinator.requestRange('15m');
    const second = coordinator.requestRange('15m');

    // Newer same-range request resolves first with fresh reading 63°C
    queue[1].resolve(makeResponse('15m', [makePoint('2026-12-03T12:00:00.000Z', 63)]));
    await second;
    assert.equal(coordinator.getState().points[0].cpuTemperature, 63);

    // Older same-range request resolves later with stale reading 41°C -> MUST be rejected!
    queue[0].resolve(makeResponse('15m', [makePoint('2026-12-03T11:45:00.000Z', 41)]));
    await first;
    assert.equal(coordinator.getState().points[0].cpuTemperature, 63);
    assert.equal(coordinator.getState().points[0].timestamp, '2026-12-03T12:00:00.000Z');
  });

  it('6. Rejects mismatched response range payloads and preserves missing-latest-sample Current=null with LastKnown', async () => {
    const mismatchCoord = createHistoryRequestCoordinator(async () =>
      makeResponse('5m', [makePoint('2026-12-03T12:00:00.000Z', 50)])
    );
    await mismatchCoord.requestRange('24h');
    assert.equal(mismatchCoord.getState().status, 'failed');
    assert.equal(mismatchCoord.getState().points.length, 0);

    // Missing latest sample -> Current is null while Min/Max/Avg/LastKnownValue/LastKnownTimestampUtc are retained
    const pts = [
      makePoint('2026-12-03T11:58:00.000Z', 52, { 'gpu:pnp:slot1': 70, 'gpu:pnp:slot2': 45 }),
      makePoint('2026-12-03T11:59:00.000Z', 58, { 'gpu:pnp:slot1': 74, 'gpu:pnp:slot2': 46 }),
      makePoint('2026-12-03T12:00:00.000Z', null, { 'gpu:pnp:slot1': null, 'gpu:pnp:slot2': 48 })
    ];
    const stats = computeWindowStats(pts, {
      'gpu:pnp:slot1': 'RTX 4090 #1',
      'gpu:pnp:slot2': 'RTX 4090 #2'
    });
    assert.equal(stats['cpu:temperature'].current, null);
    assert.equal(stats['cpu:temperature'].min, 52);
    assert.equal(stats['cpu:temperature'].max, 58);
    assert.equal(stats['cpu:temperature'].lastKnownValue, 58);
    assert.equal(stats['cpu:temperature'].lastKnownTimestampUtc, '2026-12-03T11:59:00.000Z');

    // Per-adapter GPU stats remain independent!
    const g1 = stats[getGpuAdapterSensorKey('gpu:pnp:slot1', 'temperature')];
    const g2 = stats[getGpuAdapterSensorKey('gpu:pnp:slot2', 'temperature')];
    assert.equal(g1.current, null);
    assert.equal(g1.lastKnownValue, 74);
    assert.equal(g2.current, 48);
    assert.equal(g2.min, 45);
  });
});

describe('Task 011D V-21 — Adaptive Cooling UI Capability Visibility', () => {
  it('hides measured RPM fan panel when only desired speed exists and shows panel for genuine tachometer readings', () => {
    const desiredOnlyCooling: CoolingTelemetry = {
      fans: [
        {
          name: 'System Fan',
          deviceName: 'System',
          metric: {
            deviceId: 'cooling:fan:0',
            sensorId: 'cooling:fan:0:rpm',
            metricType: 'FanSpeed',
            value: null,
            unit: 'RPM',
            timestamp: '2026-12-03T12:00:00.000Z',
            dataSource: 'Win32_Fan.DesiredSpeed Target',
            availability: 'Unsupported',
            reason: 'Win32_Fan.DesiredSpeed is a requested target speed, not measured RPM.'
          },
          targetSpeed: {
            deviceId: 'cooling:fan:0',
            sensorId: 'cooling:fan:0:targetRpm',
            metricType: 'FanTargetSpeed',
            value: 2400,
            unit: 'RPM',
            timestamp: '2026-12-03T12:00:00.000Z',
            dataSource: 'Win32_Fan.DesiredSpeed Target',
            availability: 'Available'
          }
        }
      ],
      thermalSensors: [],
      limitationNote: 'DesiredSpeed excluded from measured RPM.'
    };

    const desiredCap = getCoolingCapabilitySummary(desiredOnlyCooling);
    assert.equal(desiredCap.showFanPanel, false);
    assert.equal(desiredCap.supportedFans.length, 0);
    assert.equal(desiredCap.unsupportedFans.length, 1);

    const realTachCooling: CoolingTelemetry = {
      fans: [
        {
          name: 'GPU Fan 0',
          deviceName: 'NVIDIA GeForce RTX 4090',
          metric: {
            deviceId: 'cooling:fan:0',
            sensorId: 'cooling:fan:0:rpm',
            metricType: 'FanSpeed',
            value: 1620,
            unit: 'RPM',
            timestamp: '2026-12-03T12:00:00.000Z',
            dataSource: 'Official NVIDIA NVML',
            availability: 'Available'
          }
        }
      ],
      thermalSensors: [],
      limitationNote: null
    };

    const tachCap = getCoolingCapabilitySummary(realTachCooling);
    assert.equal(tachCap.showFanPanel, true);
    assert.equal(tachCap.supportedFans.length, 1);
    assert.equal(tachCap.unsupportedFans.length, 0);
  });
});

describe('Task 011D-R1 R1 — Frontend GPU Selection Identity Consistency', () => {
  const makeMetric = (deviceId: string, val: number | null): TelemetryMetric => ({
    deviceId,
    sensorId: `${deviceId}:temperature`,
    metricType: 'Temperature',
    value: val,
    unit: '°C',
    timestamp: '2026-12-03T12:00:00.000Z',
    dataSource: 'NVML',
    availability: val === null ? 'Unsupported' : 'Available'
  });

  const makeGpu = (
    deviceId: string,
    name: string,
    pciBusId: string | null,
    verified: boolean,
    persistentHardwareId: string | null = verified ? deviceId : null
  ): GpuTelemetry => ({
    deviceId,
    name,
    adapterKind: 'Dedicated',
    passiveMonitoringOnly: false,
    utilization: makeMetric(deviceId, 40),
    temperature: makeMetric(deviceId, 65),
    hotspotTemperature: makeMetric(deviceId, null),
    coreFrequency: makeMetric(deviceId, null),
    memoryFrequency: makeMetric(deviceId, null),
    dedicatedVramUsed: makeMetric(deviceId, 4),
    dedicatedVramTotal: makeMetric(deviceId, 24),
    sharedMemoryUsed: makeMetric(deviceId, 1),
    power: makeMetric(deviceId, null),
    fanSpeed: makeMetric(deviceId, null),
    pciBusId,
    hasVerifiedPersistentIdentity: verified,
    persistentHardwareId
  });

  const makeInv = (
    deviceId: string,
    name: string,
    pciBusId: string | null,
    verified: boolean,
    persistentHardwareId: string | null = verified ? deviceId : null
  ): GpuDeviceInfo => ({
    deviceId,
    name,
    vendor: 'NVIDIA',
    adapterKind: 'Dedicated',
    luid: 'luid_0x0_0x1',
    dedicatedVramBytes: 24 * 1024 ** 3,
    sharedSystemMemoryBytes: 8 * 1024 ** 3,
    driverVersion: '560.94',
    driverDate: '2026-01-01',
    passiveMonitoringOnly: false,
    pciBusId,
    hasVerifiedIdentity: verified,
    persistentHardwareId
  });

  it('binds selection strictly by live GpuTelemetry.deviceId and distinguishes verified persistent vs session-local IDs', () => {
    const idA = 'gpu:pnp:pci_ven_10de_dev_2684_slot1';
    const idB = 'gpu:session:luid:luid_0x0_0x2';

    assert.equal(isVerifiedPersistentGpuId(idA), true);
    assert.equal(isVerifiedPersistentGpuId(idB), false);

    // Simulate enumeration reorder where live gpus has [idB, idA] while invList had [idA, idB]
    const gpus = [makeGpu(idB, 'NVIDIA RTX 4090', null, false), makeGpu(idA, 'NVIDIA RTX 4090', '0000:01:00.0', true)];
    const invList = [makeInv(idA, 'NVIDIA RTX 4090', '0000:01:00.0', true), makeInv(idB, 'NVIDIA RTX 4090', null, false)];
    const pts = [
      makePoint('2026-12-03T12:00:00.000Z', 55, { [idA]: 73, [idB]: 48 })
    ];
    const stats = computeWindowStats(pts, { [idA]: 'RTX 4090 Slot 1', [idB]: 'RTX 4090 Session' });

    const bindA = resolveSelectedGpuBinding(gpus, invList, idA, pts, stats, '15m', true, stats);
    assert.equal(bindA.gpu.deviceId, idA);
    assert.equal(bindA.inv.deviceId, idA);
    assert.equal(bindA.hasVerifiedPersistentIdentity, true);
    assert.equal(bindA.adapterTempStatKey, getGpuAdapterSensorKey(idA, 'temperature'));
    assert.equal(bindA.adapterTempAccessor(pts[0]), 73);
    assert.equal(bindA.adapterTempStats?.current, 73);

    const bindB = resolveSelectedGpuBinding(gpus, invList, idB, pts, stats, '15m', true, stats);
    assert.equal(bindB.gpu.deviceId, idB);
    assert.equal(bindB.inv.deviceId, idB);
    assert.equal(bindB.hasVerifiedPersistentIdentity, false);
    assert.equal(bindB.adapterTempAccessor(pts[0]), 48);
    assert.equal(bindB.adapterTempStats?.current, 48);
    assert.equal(resolveSelectedGpuBinding([gpus[0]], invList, idA, pts, stats), null);
    assert.equal(resolveSelectedGpuBinding(gpus, [invList[1]], idA, pts, stats), null);
    assert.equal(resolveSelectedGpuBinding(gpus, [{ ...invList[0], identityConflict: true }], idA, pts, stats), null);
    // A range response contains all adapters. The accessor retains the identity captured for this series.
    assert.equal(bindA.adapterTempAccessor(makePoint(pts[0].timestamp, 55, { [idB]: 48 })), null);
  });

  it('011D-R2 R1: uses stable session deviceId on session ranges and canonical persistentHardwareId on persisted ranges', () => {
    const sessionId = 'gpu:session:luid:luid_0x0_0x9';
    const persistentId = 'gpu:pci:0000_01_00_0:10de_2684';

    // Adapter started session-local and was enriched mid-session with canonical persistentHardwareId
    const enrichedGpu = makeGpu(sessionId, 'NVIDIA RTX 4090', '0000:01:00.0', true, persistentId);
    const inv = makeInv(sessionId, 'NVIDIA RTX 4090', null, false, null);

    const sessionPt: HistorySamplePoint = {
      ...makePoint('2026-12-03T12:00:00.000Z', 55, { [sessionId]: 68 }),
      gpuUtilizationsByDeviceId: { [sessionId]: 62 }
    };
    const sessionStats = computeWindowStats([sessionPt], { [sessionId]: 'NVIDIA RTX 4090' });

    const persistedPt: HistorySamplePoint = {
      ...makePoint('2026-12-02T18:00:00.000Z', 50, { [persistentId]: 79 }),
      gpuUtilizationsByDeviceId: { [persistentId]: 88 }
    };
    const persistedStats = computeWindowStats([persistedPt], { [persistentId]: 'NVIDIA RTX 4090' });

    // Session range (15m): binds via stable sessionId, preserving continuous session timeline
    const sessionBind = resolveSelectedGpuBinding([enrichedGpu], [inv], sessionId, [sessionPt], sessionStats, '15m', true, sessionStats);
    assert.equal(sessionBind.historyDeviceId, sessionId);
    assert.equal(sessionBind.verifiedPersistentId, persistentId);
    assert.equal(sessionBind.hasVerifiedPersistentIdentity, true);
    assert.equal(sessionBind.adapterTempAccessor(sessionPt), 68);
    assert.equal(sessionBind.adapterTempStats?.current, 68);
    assert.equal(sessionBind.adapterUtilAccessor(sessionPt), 62);
    assert.equal(sessionBind.adapterUtilStats?.current, 62);

    // Persisted range (24h): binds via canonical persistentId while tab selection remains sessionId
    const persistedBind = resolveSelectedGpuBinding([enrichedGpu], [inv], sessionId, [persistedPt], persistedStats, '24h', true, sessionStats);
    assert.equal(persistedBind.gpu.deviceId, sessionId);
    assert.equal(persistedBind.historyDeviceId, persistentId);
    assert.equal(persistedBind.adapterTempAccessor(persistedPt), 79);
    assert.equal(persistedBind.adapterTempStats?.current, 79);
    assert.equal(persistedBind.adapterUtilAccessor(persistedPt), 88);
    assert.equal(persistedBind.adapterUtilStats?.current, 88);

    // Unverified adapter on 24h persisted range MUST NOT match any persisted row
    const unverifiedGpu = makeGpu('gpu:session:luid:luid_unverified', 'NVIDIA RTX 4090', null, false, null);
    const unverifiedInv = makeInv('gpu:session:luid:luid_unverified', 'NVIDIA RTX 4090', null, false, null);
    const unverifiedPersisted = resolveSelectedGpuBinding([unverifiedGpu], [unverifiedInv], unverifiedGpu.deviceId, [persistedPt], persistedStats, '24h', true, sessionStats);
    assert.equal(unverifiedPersisted.historyDeviceId, null);
    assert.equal(unverifiedPersisted.hasVerifiedPersistentIdentity, false);
    assert.equal(unverifiedPersisted.hasAdapterTempData, false);
    assert.equal(unverifiedPersisted.adapterTempStats, null);
    assert.equal(unverifiedPersisted.adapterUtilStats, null);
  });
});

describe('Task 011D-R2 R2 — Selected-Range Statistics Isolation', () => {
  const makeMetric = (deviceId: string, metricType: string, unit: string, val: number | null): TelemetryMetric => ({
    deviceId,
    sensorId: `${deviceId}:${metricType.toLowerCase()}`,
    metricType,
    value: val,
    unit,
    timestamp: '2026-12-03T12:00:00.000Z',
    dataSource: 'NVML',
    availability: val === null ? 'Unsupported' : 'Available'
  });

  const makeGpu = (deviceId: string, tempC: number, utilPct: number): GpuTelemetry => ({
    deviceId,
    name: 'NVIDIA GeForce RTX 4090',
    adapterKind: 'Dedicated',
    passiveMonitoringOnly: false,
    utilization: makeMetric(deviceId, 'Utilization', '%', utilPct),
    temperature: makeMetric(deviceId, 'Temperature', '°C', tempC),
    hotspotTemperature: makeMetric(deviceId, 'Temperature', '°C', null),
    coreFrequency: makeMetric(deviceId, 'Frequency', 'MHz', null),
    memoryFrequency: makeMetric(deviceId, 'Frequency', 'MHz', null),
    dedicatedVramUsed: makeMetric(deviceId, 'MemoryUsage', 'GiB', 6),
    dedicatedVramTotal: makeMetric(deviceId, 'MemoryCapacity', 'GiB', 24),
    sharedMemoryUsed: makeMetric(deviceId, 'MemoryUsage', 'GiB', 1),
    power: makeMetric(deviceId, 'Power', 'W', null),
    fanSpeed: makeMetric(deviceId, 'FanSpeed', 'RPM', null),
    pciBusId: '0000:01:00.0',
    hasVerifiedPersistentIdentity: true,
    persistentHardwareId: deviceId
  });

  const makeInv = (deviceId: string): GpuDeviceInfo => ({
    deviceId,
    name: 'NVIDIA GeForce RTX 4090',
    vendor: 'NVIDIA',
    adapterKind: 'Dedicated',
    luid: 'luid_0x0_0x1',
    dedicatedVramBytes: 24 * 1024 ** 3,
    sharedSystemMemoryBytes: 8 * 1024 ** 3,
    driverVersion: '560.94',
    driverDate: '2026-01-01',
    passiveMonitoringOnly: false,
    pciBusId: '0000:01:00.0',
    hasVerifiedIdentity: true,
    persistentHardwareId: deviceId
  });

  it('1. Selected persisted range with missing adapter stats never falls back to sessionStats (temp & util) while preserving explicit sessionStats and live telemetry', () => {
    const id = 'gpu:pnp:pci_ven_10de_dev_2684_slot1';
    const gpu = makeGpu(id, 67, 55);
    const inv = makeInv(id);

    const sessionPts: HistorySamplePoint[] = [
      {
        ...makePoint('2026-12-03T11:59:00.000Z', 52, { [id]: 64 }),
        gpuUtilizationsByDeviceId: { [id]: 50 }
      },
      {
        ...makePoint('2026-12-03T12:00:00.000Z', 54, { [id]: 67 }),
        gpuUtilizationsByDeviceId: { [id]: 55 }
      }
    ];
    const sessionStats = computeWindowStats(sessionPts, { [id]: gpu.name });

    // Persisted 24h range is available (e.g., has CPU history), but has NO stats for this GPU adapter
    const persisted24hPts = [makePoint('2026-12-02T15:00:00.000Z', 49)];
    const persisted24hStats = computeWindowStats(persisted24hPts);

    const bind = resolveSelectedGpuBinding([gpu], [inv], id, persisted24hPts, persisted24hStats, '24h', true, sessionStats);

    // Selected-range GPU temperature AND utilization stats MUST be null — NEVER silently substituted from sessionStats!
    assert.equal(bind.hasAdapterTempData, false);
    assert.equal(bind.hasAdapterUtilData, false);
    assert.equal(bind.adapterTempStats, null);
    assert.equal(bind.adapterUtilStats, null);

    // Explicit session statistics remain intact and accessible in their own distinct context
    assert.equal(bind.sessionTempStats?.current, 67);
    assert.equal(bind.sessionTempStats?.min, 64);
    assert.equal(bind.sessionUtilStats?.current, 55);

    // Live GPU telemetry remains visible independently of historical-range availability
    const cap = getGpuCapabilitySummary(bind.gpu, bind.hasAdapterTempData);
    assert.equal(cap.showTemperatureCard, true);
    assert.equal(bind.gpu.temperature.value, 67);
    assert.equal(bind.gpu.utilization.value, 55);
  });

  it('2. Failed historical request and unavailable range never display sessionStats as historical results', async () => {
    const id = 'gpu:pnp:pci_ven_10de_dev_2684_slot1';
    const gpu = makeGpu(id, 71, 82);
    const inv = makeInv(id);

    const sessionPts: HistorySamplePoint[] = [
      {
        ...makePoint('2026-12-03T12:00:00.000Z', 60, { [id]: 71 }),
        gpuUtilizationsByDeviceId: { [id]: 82 }
      }
    ];
    const sessionStats = computeWindowStats(sessionPts, { [id]: gpu.name });

    const coordinator = createHistoryRequestCoordinator(async (range) => {
      if (range === '24h') return null; // Failed IPC request
      if (range === '7d') return makeResponse('7d', [], false, 'SQLite unavailable');
      return makeResponse(range, sessionPts, true, null);
    });

    // Load 15m first, then trigger failed 24h request
    await coordinator.requestRange('15m');
    assert.equal(coordinator.getState().isRangeAvailable, true);

    await coordinator.requestRange('24h');
    const failed = coordinator.getState();
    assert.equal(failed.status, 'failed');
    assert.equal(failed.isRangeAvailable, false);

    const failedBind = resolveSelectedGpuBinding([gpu], [inv], id, failed.points, failed.stats, failed.selectedRange, failed.isRangeAvailable, sessionStats);
    assert.equal(failedBind.adapterTempStats, null);
    assert.equal(failedBind.adapterUtilStats, null);
    assert.equal(failedBind.hasAdapterTempData, false);
    assert.equal(failedBind.sessionTempStats?.current, 71);
    assert.equal(failedBind.gpu.temperature.value, 71);

    // Also verify Dashboard / CPU shared range-stats resolver never leaks stats when unavailable/failed
    assert.equal(resolveRangeMetricStats(failed.stats, 'cpu:temperature', failed.isRangeAvailable), null);
    assert.equal(resolveRangeMetricStats(sessionStats, 'cpu:temperature', false), null);

    // Unavailable 7d range also isolates stats strictly
    await coordinator.requestRange('7d');
    const unavailable = coordinator.getState();
    assert.equal(unavailable.status, 'unavailable');
    assert.equal(unavailable.isRangeAvailable, false);
    const unavailableBind = resolveSelectedGpuBinding([gpu], [inv], id, unavailable.points, unavailable.stats, unavailable.selectedRange, unavailable.isRangeAvailable, sessionStats);
    assert.equal(unavailableBind.adapterTempStats, null);
    assert.equal(unavailableBind.adapterUtilStats, null);
    assert.equal(unavailableBind.gpu.utilization.value, 82);
  });

  it('3. Legitimately empty historical range remains empty and valid selected-range response displays its own stats with Current/LastKnown preserved', async () => {
    const id = 'gpu:pnp:pci_ven_10de_dev_2684_slot1';
    const gpu = makeGpu(id, 66, 44);
    const inv = makeInv(id);

    const sessionPts: HistorySamplePoint[] = [
      {
        ...makePoint('2026-12-03T12:00:00.000Z', 53, { [id]: 66 }),
        gpuUtilizationsByDeviceId: { [id]: 44 }
      }
    ];
    const sessionStats = computeWindowStats(sessionPts, { [id]: gpu.name });

    const persistedPts: HistorySamplePoint[] = [
      {
        ...makePoint('2026-12-02T20:00:00.000Z', 47, { [id]: 75 }),
        gpuUtilizationsByDeviceId: { [id]: 90 }
      },
      {
        ...makePoint('2026-12-02T20:05:00.000Z', null, { [id]: null }),
        gpuUtilizationsByDeviceId: { [id]: 85 }
      }
    ];

    const coordinator = createHistoryRequestCoordinator(async (range) => {
      if (range === '1h') return makeResponse('1h', [], true, null); // Legitimately empty range
      if (range === '24h') return makeResponse('24h', persistedPts, true, null);
      return null;
    });

    // Legitimately empty available range -> remains empty (no sessionStats leak!)
    await coordinator.requestRange('1h');
    const emptyState = coordinator.getState();
    assert.equal(emptyState.status, 'available');
    assert.equal(emptyState.isRangeAvailable, true);
    assert.equal(emptyState.points.length, 0);

    const emptyBind = resolveSelectedGpuBinding([gpu], [inv], id, emptyState.points, emptyState.stats, emptyState.selectedRange, emptyState.isRangeAvailable, sessionStats);
    assert.equal(emptyBind.hasAdapterTempData, false);
    assert.equal(emptyBind.adapterTempStats, null);
    assert.equal(emptyBind.adapterUtilStats, null);
    assert.equal(resolveRangeMetricStats(emptyState.stats, 'cpu:temperature', emptyState.isRangeAvailable), null);

    // Valid selected 24h range -> displays strictly 24h stats (NOT 66°C / 44% from sessionStats!)
    // AND preserves Current=null + LastKnownValue=75°C when latest 24h tick is missing!
    await coordinator.requestRange('24h');
    const validState = coordinator.getState();
    assert.equal(validState.status, 'available');
    assert.equal(validState.isRangeAvailable, true);

    const validBind = resolveSelectedGpuBinding([gpu], [inv], id, validState.points, validState.stats, validState.selectedRange, validState.isRangeAvailable, sessionStats);
    assert.equal(validBind.hasAdapterTempData, true);
    assert.equal(validBind.hasAdapterUtilData, true);
    assert.equal(validBind.adapterTempStats?.current, null);
    assert.equal(validBind.adapterTempStats?.lastKnownValue, 75);
    assert.equal(validBind.adapterTempStats?.lastKnownTimestampUtc, '2026-12-02T20:00:00.000Z');
    assert.equal(validBind.adapterTempStats?.max, 75);
    assert.equal(validBind.adapterUtilStats?.current, 85);
    assert.equal(validBind.adapterUtilStats?.max, 90);
    // Explicit session stats still show 66°C / 44%
    assert.equal(validBind.sessionTempStats?.current, 66);
    assert.equal(validBind.sessionUtilStats?.current, 44);
    // Dashboard / CPU selected-range stats show 24h CPU stats (Current=null, LastKnown=47°C), NOT 53°C from session!
    const cpu24h = resolveRangeMetricStats(validState.stats, 'cpu:temperature', validState.isRangeAvailable);
    assert.equal(cpu24h?.current, null);
    assert.equal(cpu24h?.lastKnownValue, 47);
  });
});

it('displays the Windows status independently of NVMe log coverage', () => {
  assert.deepEqual(storageEvidence({ windowsHealthStatus: 'Healthy', isNvme: true }), {
    windowsStatus: 'Healthy', controllerStatus: 'unavailable'
  });
  assert.deepEqual(storageEvidence({ windowsHealthStatus: null, nvmeHealth: { isPartialCoverage: true } as any }), {
    windowsStatus: null, controllerStatus: 'partial'
  });
  assert.equal(storageEvidence({ windowsHealthStatus: 'Warning', isNvme: false }).controllerStatus, null);
});

it('displays the state reported for each pack while the system is charging', () => {
  const battery = { chargeState: 'Charging', devices: ['Charging', 'Discharging', 'Idle', 'Unknown'].map(chargeState => ({ chargeState })) };
  assert.deepEqual(battery.devices.map(batteryPackStatusLabel), [
    'hw.power.packCharging', 'hw.power.packDischarging', 'hw.power.packIdle', 'common.unknown'
  ]);
  assert.equal(batteryPackStatusLabel({ observationFailed: true, chargeState: 'Unknown' }), 'common.unavailable');
});


it('renders NVMe threshold evidence with a measurement only when supplied in English and Italian', () => {
  for (const language of ['en', 'it'] as const) {
    const bitOnly = translateMessage(language, 'notif.nvmeTemperature.controller', { device: 'Fixture' });
    assert.match(bitOnly, /NVMe/);
    assert.match(bitOnly, /Fixture/);
    assert.doesNotMatch(bitOnly, /°C|overheat|surriscald/i);
    assert.match(translateMessage(language, 'notif.nvmeTemperature.measured', { device: 'Fixture', value: '65' }), /65 °C/);
  }
});
