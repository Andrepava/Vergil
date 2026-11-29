import { useEffect, useState } from 'react';
import type { ApplicationMetadata, NavigationSectionId } from './types/vergil';
import { notifyHostNavigation, requestHostMetadata } from './services/hostBridge';
import { AppShell } from './components/AppShell';
import { DashboardPage } from './pages/DashboardPage';
import { HardwarePage, type HardwareTabId } from './pages/HardwarePage';
import { DiagnosticsPage } from './pages/DiagnosticsPage';
import { MaintenancePage } from './pages/MaintenancePage';
import { SecurityPage } from './pages/SecurityPage';
import { ActivityPage } from './pages/ActivityPage';
import { SettingsPage } from './pages/SettingsPage';

const INITIAL_METADATA: ApplicationMetadata = {
  productName: 'VERGIL',
  description: 'Hardware Monitoring & System Management',
  milestoneStage: 'Application Foundation',
  hostRuntime: 'Initializing...',
  isMonitoringImplemented: false,
  isDiagnosticsImplemented: false,
  isMaintenanceImplemented: false,
  isSecurityUpdatesImplemented: false,
  sections: [],
  subsystems: []
};

export function App() {
  const [activeSection, setActiveSection] = useState<NavigationSectionId>('dashboard');
  const [hardwareTab, setHardwareTab] = useState<HardwareTabId>('cpu');
  const [metadata, setMetadata] = useState<ApplicationMetadata>(INITIAL_METADATA);

  useEffect(() => {
    void requestHostMetadata().then(setMetadata);
  }, []);

  const handleSelectSection = (section: NavigationSectionId, targetHardwareTab?: string) => {
    setActiveSection(section);
    if (section === 'hardware' && targetHardwareTab) {
      setHardwareTab(targetHardwareTab as HardwareTabId);
    }
    notifyHostNavigation(section);
  };

  return (
    <AppShell
      activeSection={activeSection}
      onSelectSection={(section) => handleSelectSection(section)}
      metadata={metadata}
    >
      {activeSection === 'dashboard' && (
        <DashboardPage onNavigate={handleSelectSection} />
      )}
      {activeSection === 'hardware' && (
        <HardwarePage activeTab={hardwareTab} onChangeTab={setHardwareTab} />
      )}
      {activeSection === 'diagnostics' && <DiagnosticsPage />}
      {activeSection === 'maintenance' && <MaintenancePage />}
      {activeSection === 'security' && <SecurityPage />}
      {activeSection === 'activity' && <ActivityPage />}
      {activeSection === 'settings' && <SettingsPage metadata={metadata} />}
    </AppShell>
  );
}
export default App;
