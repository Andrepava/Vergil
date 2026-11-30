import {
  BatteryCharging,
  Cpu,
  Fan,
  HardDrive,
  List,
  MemoryStick,
  Monitor,
  Network
} from 'lucide-react';
import type {
  HistoryRange,
  HistorySamplePoint,
  MetricSessionStats,
  ProcessTelemetry,
  TelemetrySnapshotEnvelope
} from '../types/telemetry';
import { PageHeader } from '../components/PageHeader';
import { StatusBadge } from '../components/StatusBadge';
import { useI18n } from '../i18n/I18nContext';
import { CpuHardwareView } from '../components/hardware/CpuHardwareView';
import { GpuHardwareView } from '../components/hardware/GpuHardwareView';
import { MemoryHardwareView, StorageHardwareView } from '../components/hardware/MemoryStorageViews';
import {
  CoolingHardwareView,
  NetworkHardwareView,
  PowerHardwareView,
  ProcessesHardwareView
} from '../components/hardware/SystemPeripheralViews';
import { formatTimestampTime } from '../utils/formatters';

export type HardwareTabId =
  | 'cpu'
  | 'gpu'
  | 'memory'
  | 'storage'
  | 'cooling'
  | 'power'
  | 'network'
  | 'processes';

interface HardwarePageProps {
  activeTab: HardwareTabId;
  onChangeTab: (tab: HardwareTabId) => void;
  snapshot: TelemetrySnapshotEnvelope | null;
  hostAvailable: boolean;
  selectedRange: HistoryRange;
  onSelectRange: (range: HistoryRange) => void;
  historyPoints: HistorySamplePoint[];
  isRangeAvailable: boolean;
  rangeUnavailableReason?: string | null;
  rangeStats: Record<string, MetricSessionStats>;
  processes: ProcessTelemetry | null;
}

const HARDWARE_TABS: { id: HardwareTabId; label: string; icon: typeof Cpu }[] = [
  { id: 'cpu', label: 'CPU', icon: Cpu },
  { id: 'gpu', label: 'GPU', icon: Monitor },
  { id: 'memory', label: 'Memory', icon: MemoryStick },
  { id: 'storage', label: 'Storage', icon: HardDrive },
  { id: 'cooling', label: 'Cooling', icon: Fan },
  { id: 'power', label: 'Power', icon: BatteryCharging },
  { id: 'network', label: 'Network', icon: Network },
  { id: 'processes', label: 'Processes', icon: List }
];

export function HardwarePage({
  activeTab,
  onChangeTab,
  snapshot,
  hostAvailable,
  selectedRange,
  onSelectRange,
  historyPoints,
  isRangeAvailable,
  rangeUnavailableReason,
  rangeStats,
  processes
}: HardwarePageProps) {
  const { t } = useI18n();
  const hasBattery = snapshot?.battery.hasBattery ?? false;
  const localizedTabs = HARDWARE_TABS.map((tab) => ({
    ...tab,
    label:
      tab.id === 'cpu'
        ? t('hardware.tab.cpu')
        : tab.id === 'gpu'
          ? t('hardware.tab.gpu')
          : tab.id === 'memory'
            ? t('hardware.tab.memory')
            : tab.id === 'storage'
              ? t('hardware.tab.storage')
              : tab.id === 'cooling'
                ? t('hardware.tab.cooling')
                : tab.id === 'power'
                  ? t('hardware.tab.battery')
                  : tab.id === 'network'
                    ? t('hardware.tab.network')
                    : t('hardware.tab.processes')
  }));
  const visibleTabs = snapshot
    ? localizedTabs.filter((tab) => tab.id !== 'power' || hasBattery || activeTab === 'power')
    : localizedTabs;

  return (
    <>
      <PageHeader
        title={t('hardware.title')}
        subtitle={
          snapshot
            ? `${t('hardware.subtitle')} · ${formatTimestampTime(snapshot.capturedAtUtc)} (${snapshot.samplingDurationMs.toFixed(0)} ms)`
            : hostAvailable
              ? 'Initializing read-only hardware discovery...'
              : 'Desktop host unavailable — live hardware telemetry requires running inside VERGIL Desktop'
        }
        rightSlot={
          <div className="vergil-tabs" role="tablist" aria-label="Hardware categories">
            {visibleTabs.map((tab) => {
              const Icon = tab.icon;
              const isActive = tab.id === activeTab;
              return (
                <button
                  key={tab.id}
                  type="button"
                  role="tab"
                  aria-selected={isActive}
                  className={`vergil-tab ${isActive ? 'active' : ''}`}
                  onClick={() => onChangeTab(tab.id)}
                >
                  <Icon size={14} aria-hidden="true" />
                  <span>{tab.label}</span>
                </button>
              );
            })}
          </div>
        }
      />

      {!snapshot ? (
        <section className="vergil-panel">
          <div className="vergil-panel-header">
            <h2 className="vergil-panel-title">Hardware discovery</h2>
            <StatusBadge
              label={hostAvailable ? 'Initializing' : 'Host unavailable'}
              tone={hostAvailable ? 'accent' : 'neutral'}
            />
          </div>
          <div className="vergil-empty-state" style={{ padding: '40px 16px' }}>
            {hostAvailable
              ? 'Discovering installed CPU, GPU, memory, storage, network, and power sensors...'
              : 'Live telemetry is only available when launched via Vergil.Desktop. Simulated measurements are never displayed.'}
          </div>
        </section>
      ) : (
        <>
          {activeTab === 'cpu' && (
            <CpuHardwareView
              snapshot={snapshot}
              selectedRange={selectedRange}
              onSelectRange={onSelectRange}
              historyPoints={historyPoints}
              isRangeAvailable={isRangeAvailable}
              rangeUnavailableReason={rangeUnavailableReason}
              rangeStats={rangeStats}
            />
          )}
          {activeTab === 'gpu' && (
            <GpuHardwareView
              snapshot={snapshot}
              selectedRange={selectedRange}
              onSelectRange={onSelectRange}
              historyPoints={historyPoints}
              isRangeAvailable={isRangeAvailable}
              rangeUnavailableReason={rangeUnavailableReason}
              rangeStats={rangeStats}
            />
          )}
          {activeTab === 'memory' && <MemoryHardwareView snapshot={snapshot} />}
          {activeTab === 'storage' && <StorageHardwareView snapshot={snapshot} />}
          {activeTab === 'cooling' && <CoolingHardwareView snapshot={snapshot} />}
          {activeTab === 'power' && <PowerHardwareView snapshot={snapshot} />}
          {activeTab === 'network' && <NetworkHardwareView snapshot={snapshot} />}
          {activeTab === 'processes' && (
            <ProcessesHardwareView
              processes={processes}
              totalCount={snapshot.totalProcessCount}
              inaccessibleCount={snapshot.inaccessibleProcessCount}
            />
          )}
        </>
      )}
    </>
  );
}
