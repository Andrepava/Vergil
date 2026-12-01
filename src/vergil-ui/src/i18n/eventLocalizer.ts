import type { ActivityEventRecord, AppLanguage } from '../types/telemetry';
import { localizeRuntimeText, localizeStatusWord } from './domainLocalizer';

/**
 * Localizes known historical SQLite Activity Log titles at render time when Italian is active,
 * preserving the underlying stored database record and original technical details intact.
 */
const IT_EVENT_TITLES: Record<string, string> = {
  'app:startup': 'VERGIL avviato',
  'app:shutdown': 'VERGIL chiuso',
  'monitoring:modeChanged': 'Modalità di monitoraggio aggiornata',
  'monitoring:degraded': 'Monitoraggio hardware degradato',
  'monitoring:recovered': 'Monitoraggio hardware ripristinato',
  'monitoring:error': 'Errore nel ciclo di monitoraggio hardware',
  'elevation:requested': 'Elevazione amministrativa richiesta (UAC)',
  'elevation:denied': 'Elevazione UAC rifiutata dall\'utente',
  'elevation:failed': 'Avvio helper elevato non riuscito',
  'elevation:disconnected': 'Helper elevato disconnesso',
  'settings:recovered': 'Impostazioni ripristinate da file danneggiato',
  'startup:enabled': 'Avvio con Windows abilitato',
  'startup:disabled': 'Avvio con Windows disabilitato',
  'persistence:cleared': 'Dati locali SQLite cancellati',
  'persistence:error': 'Avviso scrittura database locale',
  'activity:exported': 'Registro Attività esportato',
  'defender:status': 'Stato Microsoft Defender aggiornato',
  'defender:signatureUpdate': 'Aggiornamento definizioni Microsoft Defender',
  'defender:quickScan': 'Scansione rapida Microsoft Defender',
  'winget:discover': 'Verifica aggiornamenti software WinGet',
  'winget:packageUpdate': 'Aggiornamento pacchetto WinGet'
};

const IT_CATEGORY_LABELS: Record<string, string> = {
  System: 'Sistema',
  Monitoring: 'Monitoraggio',
  Diagnostics: 'Diagnostica',
  Maintenance: 'Manutenzione',
  Security: 'Sicurezza',
  Persistence: 'Archiviazione'
};

export function localizeActivityCategory(language: AppLanguage, category: string): string {
  if (language === 'it' && IT_CATEGORY_LABELS[category]) {
    return IT_CATEGORY_LABELS[category];
  }
  return category;
}

export function localizeActivityEvent(
  language: AppLanguage,
  ev: ActivityEventRecord
): { title: string; description: string } {
  if (language !== 'it') {
    return { title: ev.title, description: ev.description };
  }

  const localizedDescription = localizeRuntimeText('it', ev.description);
  const mappedTitle = IT_EVENT_TITLES[ev.eventType];
  if (mappedTitle) {
    return { title: mappedTitle, description: localizedDescription };
  }

  // Localize "Check/Operation Name: Status" patterns from diagnostics, maintenance, and security
  const colonIdx = ev.title.lastIndexOf(': ');
  if (colonIdx > 0) {
    const left = ev.title.slice(0, colonIdx);
    const right = ev.title.slice(colonIdx + 2);
    const localizedLeft = localizeRuntimeText('it', left);
    const localizedRight = localizeStatusWord('it', right);
    if (localizedLeft !== left || localizedRight !== right) {
      return {
        title: `${localizedLeft}: ${localizedRight}`,
        description: localizedDescription
      };
    }
  }

  if (ev.eventType.startsWith('diagnostics:')) {
    return {
      title: localizeRuntimeText('it', ev.title.replace(/^Diagnostic(s)?:/i, 'Diagnostica:')),
      description: localizedDescription
    };
  }

  if (ev.eventType.startsWith('maintenance:')) {
    return {
      title: localizeRuntimeText('it', ev.title.replace(/^Maintenance:/i, 'Manutenzione:')),
      description: localizedDescription
    };
  }

  return { title: localizeRuntimeText('it', ev.title), description: localizedDescription };
}
