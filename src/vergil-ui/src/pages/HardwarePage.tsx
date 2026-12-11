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
  MonitoringModeStatus,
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
import { formatNumberLocale, formatTimestampTime } from '../utils/formatters';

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
  modeStatus: MonitoringModeStatus | null;
  hostAvailable: boolean;
  selectedRange: HistoryRange;
  onSelectRange: (range: HistoryRange) => void;
  historyPoints: HistorySamplePoint[];
  isRangeAvailable: boolean;
  rangeUnavailableReason?: string | null;
  rangeStats: Record<string, MetricSessionStats>;
  processes: ProcessTelemetry | null;
}

const HARDWARE_TABS: { id: HardwareTabId; icon: typeof Cpu }[] = [
  { id: 'cpu', icon: Cpu },
  { id: 'gpu', icon: Monitor },
  { id: 'memory', icon: MemoryStick },
  { id: 'storage', icon: HardDrive },
  { id: 'cooling', icon: Fan },
  { id: 'power', icon: BatteryCharging },
  { id: 'network', icon: Network },
  { id: 'processes', icon: List }
];

export function HardwarePage({
  activeTab,
  onChangeTab,
  snapshot,
  modeStatus,
  hostAvailable,
  selectedRange,
  onSelectRange,
  historyPoints,
  isRangeAvailable,
  rangeUnavailableReason,
  rangeStats,
  processes
}: HardwarePageProps) {
  const { t, locale } = useI18n();
  const isAdvancedMode = modeStatus?.activeMode === 'Advanced';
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
    ? localizedTabs.filter((tab) => tab.id !== 'power' || hasBattery || snapshot.battery.presenceUnknown || activeTab === 'power')
    : localizedTabs;

  return (
    <>
      <PageHeader
        title={t('hardware.title')}
        subtitle={
          snapshot
            ? `${t('hardware.subtitle')} · ${formatTimestampTime(snapshot.capturedAtUtc, locale)} (${formatNumberLocale(snapshot.samplingDurationMs, 0, locale)} ms)`
            : t('hardware.subtitle')
        }
        rightSlot={
          <StatusBadge
            label={isAdvancedMode ? t('common.advancedMode') : t('common.standardMode')}
            tone={isAdvancedMode ? 'accent' : 'normal'}
          />
        }
      />

      <div className="vergil-tabs" role="tablist" aria-label={t('hardware.title')}>
        {visibleTabs.map((tab) => {
          const Icon = tab.icon;
          const isActive = activeTab === tab.id;
          return (
            <button
              key={tab.id}
              type="button"
              role="tab"
              aria-selected={isActive}
              className={`vergil-tab ${isActive ? 'active' : ''}`}
              onClick={() => onChangeTab(tab.id)}
            >
              <Icon size={13} />
              <span>{tab.label}</span>
            </button>
          );
        })}
      </div>

      {!snapshot ? (
        <section className="vergil-panel">
          <div className="vergil-empty-state" style={{ padding: '28px 16px' }}>
            {hostAvailable ? t('hardware.awaitingSnapshot') : t('common.desktopHostRequired')}
          </div>
        </section>
      ) : (
        <>
          {activeTab === 'cpu' && (
            <CpuHardwareView
              snapshot={snapshot}
              isAdvancedMode={isAdvancedMode}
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
              isAdvancedMode={isAdvancedMode}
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
          {activeTab === 'cooling' && <CoolingHardwareView snapshot={snapshot} isAdvancedMode={isAdvancedMode} />}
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
