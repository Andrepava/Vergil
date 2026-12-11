import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync, rmdirSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { test } from 'node:test';
import { renderToStaticMarkup } from 'react-dom/server';
import { DashboardPage } from '../src/pages/DashboardPage';
import { I18nProvider } from '../src/i18n/I18nContext';
import type { TelemetryHistoryResponse, TelemetrySnapshotEnvelope } from '../src/types/telemetry';
import { computeWindowStats, createHistoryRequestCoordinator, getGpuAdapterSensorKey } from '../src/utils/historyRequestController';

test('replacement and reordered live GPUs cannot relabel persisted curves or range statistics', () => {
  const id = 'gpu:pnp:fixture_a';
  const unavailable = { value: null, availability: 'Unsupported' };
  const makeGpu = (name: string) => ({
    name, adapterKind: 'Dedicated', temperature: unavailable, utilization: unavailable,
    dedicatedVramTotal: unavailable, passiveMonitoringOnly: true
  });
  const points = [75, 90].map((temperature, index) => ({
    timestamp: new Date(Date.UTC(2026, 0, 1, 0, index * 5)).toISOString(),
    cpuTemperature: null, cpuUtilization: null, memoryUtilization: null,
    dedicatedGpuTemperature: index === 0 ? 55 : null, primaryGpuTemperature: null,
    primaryGpuUtilization: null, gpuTemperaturesByDeviceId: { [id]: temperature }
  }));
  const stats = computeWindowStats(points, { [id]: 'Historical adapter A' });
  Object.assign(stats[getGpuAdapterSensorKey(id, 'temperature')], { avg: 80, min: 70, validSampleCount: 3 });
  stats['gpu:dedicated:temperature'].isLegacyRoleAggregate = true;
  for (const names of [['Replacement B', 'Other C'], ['Other C', 'Replacement B'], []]) {
    const snapshot = {
      gpus: names.map(makeGpu), inventory: { os: {}, cpu: { name: 'Test CPU' } },
      cpu: { temperature: unavailable, overallUtilization: unavailable, averageFrequency: unavailable },
      storage: { logicalVolumes: [], physicalDrives: [] },
      memory: { utilization: unavailable, usedMemory: unavailable },
      capturedAtUtc: points[0].timestamp
    } as unknown as TelemetrySnapshotEnvelope;
    const html = renderToStaticMarkup(
      <I18nProvider language="en" unitSystem="binary">
        <DashboardPage snapshot={snapshot} onNavigate={() => {}} modeStatus={null} hostAvailable
          selectedRange="24h" onSelectRange={() => {}} historyPoints={points}
          isRangeAvailable rangeStats={stats} recentEvents={[]} />
      </I18nProvider>
    );
    const chart = html.split('<section').find(section => section.includes('unverified role history'));
    assert.ok(chart);
    assert.doesNotMatch(chart, /Replacement B|Other C/);
    assert.match(chart, /Historical adapter A/);
    assert.match(chart, /80\.0°C/);
    assert.match(chart, /3 sample\(s\)/i);
    assert.match(chart, /r="3" fill=/); // isolated legacy bucket
    assert.match(chart, /<path d="M[\d.,]+ L/); // two verified adapter buckets
  }
});

test('one-hour Dashboard renders restored legacy and verified samples alongside the live replacement', async () => {
  const directory = mkdtempSync(join(tmpdir(), 'vergil-restored-history-'));
  const output = join(directory, 'session.json');
  let fixture: { history: TelemetryHistoryResponse; snapshot: TelemetrySnapshotEnvelope };
  try {
    const project = 'tests/Vergil.Tests/Vergil.Tests.csproj';
    execFileSync('dotnet', ['test', existsSync(project) ? project : resolve('../..', project), '--no-restore',
      '-m:1', '-p:TargetPlatformMoniker=Windows%2CVersion=v7.0', '-p:BuildInParallel=false',
      '-p:SkipFrontendBuild=true', '--filter', 'FullyQualifiedName~DashboardGpuHistory_ReopenedMixedBuckets'], {
      env: { ...process.env, VERGIL_TEST_DASHBOARD_HISTORY: output }, stdio: 'inherit'
    });
    fixture = JSON.parse(readFileSync(output, 'utf8'));
  } finally {
    rmSync(output, { force: true });
    rmdirSync(directory);
  }

  const controller = createHistoryRequestCoordinator(async () => fixture.history);
  const state = await controller.requestRange('1h');
  assert.equal(state.status, 'available');
  const html = renderToStaticMarkup(
    <I18nProvider language="en" unitSystem="binary">
      <DashboardPage snapshot={fixture.snapshot} onNavigate={() => {}} modeStatus={null} hostAvailable
        selectedRange={state.selectedRange} onSelectRange={() => {}} historyPoints={state.points}
        isRangeAvailable={state.isRangeAvailable} rangeStats={state.stats} recentEvents={[]} />
    </I18nProvider>
  );
  const chart = html.split('<section').find(section => section.includes('Temperature History (1h)'));
  assert.ok(chart);
  const legend = [...chart.matchAll(/background-color:(#[\da-f]+);[^"]*"[^>]*><\/span><span>([^<]+)<\/span>/gi)];
  assert.deepEqual(legend.map(entry => entry[2]).sort(), ['Adapter A', 'Adapter B', 'dGPU · unverified role history']);
  const strip = chart.split('vergil-stats-strip')[1].split('margin-left:auto')[0];
  assert.match(strip, />Adapter A</);
  for (const value of ['70.0°C', '80.0°C', '90.0°C']) assert.ok(strip.includes(value));
  assert.match(chart, /3 sample\(s\)/);

  // Decode the plotted samples using the chart's own axis ticks and legend colors.
  const ticks = [...chart.matchAll(/<line x1="([\d.]+)" y1="([\d.]+)" x2="([\d.]+)"[^>]*><\/line><text[^>]*>(\d+)°C<\/text>/g)];
  assert.ok(ticks.length >= 2);
  const [, left, bottom, right, min] = ticks[0].map(Number);
  const [, , top, , max] = ticks[ticks.length - 1].map(Number);
  const minutes = (Date.parse(state.points.at(-1)!.timestamp) - Date.parse(state.points[0].timestamp)) / 60000;
  const sample = (x: string, y: string) => [
    Math.round((Number(x) - left) * minutes / (right - left)),
    Math.round(min + (bottom - Number(y)) * (max - min) / (bottom - top))
  ];
  function checkCurve(label: string, connected: number[][], isolated: number[]) {
    const color = legend.find(entry => entry[2] === label)![1];
    const paths = [...chart!.matchAll(/<path d="([^"]+)" fill="none" stroke="([^"]+)"/g)].filter(m => m[2] === color);
    const dots = [...chart!.matchAll(/<circle cx="([\d.]+)" cy="([\d.]+)" r="3" fill="([^"]+)"/g)].filter(m => m[3] === color);
    assert.equal(paths.length, 1, label);
    assert.equal(dots.length, 1, label);
    assert.deepEqual([...paths[0][1].matchAll(/[ML]([\d.]+),([\d.]+)/g)].map(m => sample(m[1], m[2])), connected, label);
    assert.deepEqual(sample(dots[0][1], dots[0][2]), isolated, label);
  }
  checkCurve('dGPU · unverified role history', [[5, 50], [6, 60]], [0, 40]);
  checkCurve('Adapter A', [[5, 70], [6, 80]], [10, 90]);
  checkCurve('Adapter B', [[11, 45], [12, 47]], [14, 55]);
});
