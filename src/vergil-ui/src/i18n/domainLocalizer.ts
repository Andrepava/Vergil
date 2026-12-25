import type {
  AppLanguage,
  DiagnosticCheckDefinition,
  DiagnosticFinding,
  MaintenanceOperationDefinition,
  MaintenanceRecommendation
} from '../types/telemetry';

/**
 * Render-time Italian localizer for application-generated strings coming from C# services
 * and persisted SQLite history records.
 *
 * - Never mutates stored SQLite records.
 * - Never alters raw Windows command output (`rawOutputExcerpt`), app names, package IDs, or acronyms.
 */

const IT_DIAGNOSTIC_CHECKS: Record<
  string,
  { displayName: string; description: string; caveatNote?: string }
> = {
  'system:info': {
    displayName: 'Versione e Installazione Windows',
    description: 'Legge edizione Windows, DisplayVersion, build/UBR, architettura, data di installazione e tempo di attività.'
  },
  'system:pendingRestart': {
    displayName: 'Indicatori di Riavvio in Sospeso',
    description: 'Ispeziona in sola lettura Windows Servicing (CBS), Windows Update, PendingFileRenameOperations e rinomina computer.'
  },
  'system:startupApps': {
    displayName: 'Inventario Applicazioni all\'Avvio',
    description: 'Inventario di sola lettura delle chiavi Run HKCU/HKLM e delle cartelle Avvio con stato Windows StartupApproved.'
  },
  'system:eventErrors': {
    displayName: 'Errori di Sistema, Arresti Imprevisti ed Eventi Hardware',
    description: 'Esamina gli eventi Critici ed Errore nel Registro Eventi Windows (ultimi 7 giorni), inclusi arresti imprevisti (Event 41/6008/1001) ed errori WHEA/archiviazione.'
  },
  'storage:healthSmart': {
    displayName: 'Salute Unità Fisiche e SMART',
    description: 'Valuta le unità fisiche tramite stato Windows Storage, disponibilità SMART, temperature, usura e ore di funzionamento.',
    caveatNote: 'Usa automaticamente metriche SMART/NVMe IOCTL elevate quando il Monitoraggio Avanzato è attivo; altrimenti utilizza lo stato Windows utente standard.'
  },
  'storage:capacityAndFs': {
    displayName: 'Capacità Volumi, File System e Dirty Bit',
    description: 'Analizza capacità dei volumi logici, soglie di spazio libero, formato del file system e stato dirty bit NTFS (se elevato).',
    caveatNote: 'Il controllo del dirty bit tramite fsutil richiede privilegi di amministratore; capacità e file system vengono analizzati come utente standard.'
  },
  'storage:chkdskReadOnly': {
    displayName: 'Verifica Volume in Sola Lettura (CHKDSK)',
    description: 'Esegue chkdsk.exe strettamente in sola lettura sul volume fisso locale selezionato senza flag di riparazione, smontaggio o riavvio.',
    caveatNote: 'CHKDSK in sola lettura su un volume attivo montato (come C:) può segnalare falsi positivi transitori dovuti a scritture in corso. Nessuna riparazione o smontaggio viene mai eseguito.'
  },
  'integrity:sfcVerifyOnly': {
    displayName: 'Verifica File di Sistema (SFC /verifyonly)',
    description: 'Verifica l\'integrità dei file protetti di Windows in modalità strettamente sola lettura (non esegue mai /scannow né modifica file).',
    caveatNote: 'Scansione completa di Windows Servicing (tipicamente 2–5 minuti). I processi di servicing non vengono mai terminati forzatamente una volta avviati.'
  },
  'integrity:dismCheckHealth': {
    displayName: 'Controllo Rapido Immagine Windows (DISM /CheckHealth)',
    description: 'Verifica rapida in sola lettura dei flag di danneggiamento già registrati nell\'archivio componenti di Windows.'
  },
  'integrity:dismScanHealth': {
    displayName: 'Scansione Approfondita Immagine Windows (DISM /ScanHealth)',
    description: 'Scansione completa in sola lettura dell\'archivio componenti di Windows (non invoca mai /RestoreHealth).',
    caveatNote: 'Scansione completa di Windows Servicing (può richiedere diversi minuti). I processi di servicing non vengono mai terminati forzatamente.'
  },
  'integrity:dismAnalyzeStore': {
    displayName: 'Analisi Archivio Componenti (DISM /AnalyzeComponentStore)',
    description: 'Analisi in sola lettura della dimensione WinSxS e raccomandazione di pulizia (non esegue mai alcuna pulizia).'
  },
  'power:batteryHealth': {
    displayName: 'Capacità, Usura e Cicli Batteria',
    description: 'Valuta capacità di progetto, capacità a carica completa, percentuale di usura e conteggio cicli quando è presente una batteria.'
  },
  'power:batteryReport': {
    displayName: 'Report Batteria Windows (powercfg /batteryreport)',
    description: 'Genera il report HTML ufficiale della batteria Windows nella cartella locale VERGIL con esportazione esplicita opzionale.'
  },
  'power:powerEvents': {
    displayName: 'Eventi Diagnostici Alimentazione e Batteria',
    description: 'Esamina gli eventi recenti Windows Kernel-Power, Power-Troubleshooter, ACPI e batteria (ultimi 7 giorni).'
  }
};

const IT_MAINTENANCE_OPS: Record<
  string,
  { displayName: string; purpose: string; exactCommandOrScope: string; consequences: string }
> = {
  'cleanup:tempFiles': {
    displayName: 'Pulizia File Temporanei Utente',
    purpose: 'Individua candidati temporanei in %LOCALAPPDATA%\\Temp verificato per la revisione e selezione esplicita dell\'utente, rimuovendo definitivamente solo i file selezionati dopo riconvalida su handle.',
    exactCommandOrScope: 'Solo %LOCALAPPDATA%\\Temp verificato (candidati esplicitamente selezionati dall\'utente dall\'anteprima, convalidati individualmente su handle esclusivo, max 500 per anteprima).',
    consequences: 'ELIMINAZIONE IRREVERSIBILE: le cartelle temporanee possono contenere dati utili; gli indicatori contestuali non dimostrano che un file sia privo di valore personale. Esamina e seleziona esplicitamente solo i file da eliminare. Documenti, foto, archivi, eseguibili, file di ripristino, file recenti (<15 min), bloccati, reparse point e hard link restano esclusi automaticamente.'
  },
  'cleanup:recycleBin': {
    displayName: 'Svuota Cestino Windows',
    purpose: 'Mostra una stima informativa istantanea del Cestino e svuota definitivamente il Cestino attuale dell\'utente tramite l\'API nativa di Windows Shell con conferma nativa Windows.',
    exactCommandOrScope: 'Cestino attuale dell\'utente tramite Shell32 SHEmptyRecycleBinW come utente standard con conferma nativa di Windows sempre attiva (SHERB_NOCONFIRMATION mai usato); ispezione opzionale tramite explorer.exe shell:RecycleBinFolder.',
    consequences: 'OPERAZIONE IRREVERSIBILE SUL CONTENUTO ATTUALE: svuota definitivamente il Cestino attuale del tuo account utente. I conteggi e le dimensioni dell\'anteprima sono solo stime informative: il contenuto potrebbe essere cambiato dopo l\'anteprima e anche gli elementi aggiunti successivamente verranno eliminati definitivamente. È sempre richiesta una nuova conferma nativa di Windows Shell prima dell\'eliminazione; conteggi esatti e spazio liberato non sono restituiti da Windows Shell.'
  },
  'maint:dismComponentCleanup': {
    displayName: 'Pulizia Archivio Componenti Windows (DISM)',
    purpose: 'Rimuove le versioni precedenti sostituite dei componenti Windows in WinSxS per recuperare spazio in sicurezza.',
    exactCommandOrScope: 'dism.exe /Online /Cleanup-Image /StartComponentCleanup (senza /ResetBase).',
    consequences: 'Richiede consenso amministrativo UAC e viene eseguito in modo scollegato (detached) così da non essere interrotto se VERGIL viene chiuso. Non forza mai il riavvio.'
  },
  'maint:dismRestoreHealth': {
    displayName: 'Ripristino Integrità Immagine Windows (DISM)',
    purpose: 'Ripara l\'archivio componenti WinSxS danneggiato utilizzando Windows Update o le origini di ripristino configurate.',
    exactCommandOrScope: 'dism.exe /Online /Cleanup-Image /RestoreHealth (eseguito tramite Vergil.Elevated).',
    consequences: 'Richiede consenso UAC, può scaricare file di ripristino da Windows Update e richiedere diversi minuti. Il processo di servicing non viene mai terminato forzatamente.'
  },
  'maint:sfcScanNow': {
    displayName: 'Riparazione File di Sistema (SFC /scannow)',
    purpose: 'Verifica e ripristina i file protetti del sistema operativo Windows utilizzando la cache dell\'archivio componenti.',
    exactCommandOrScope: 'sfc.exe /scannow (eseguito tramite Vergil.Elevated in modalità scollegata).',
    consequences: 'Richiede consenso UAC e può richiedere alcuni minuti. Un riavvio manuale potrebbe essere consigliato se vengono riparati file in uso; VERGIL non riavvia mai automaticamente.'
  }
};

const IT_STATUS_WORDS: Record<string, string> = {
  NotRun: 'Non eseguito',
  PreviewReady: 'Anteprima pronta',
  Running: 'In esecuzione',
  Passed: 'Superato',
  FindingsDetected: 'Rilievi rilevati',
  Completed: 'Completato',
  PartiallyCompleted: 'Parzialmente completato',
  RestartRequired: 'Riavvio richiesto',
  Skipped: 'Saltato',
  Failed: 'Non riuscito',
  Cancelled: 'Annullato',
  Unavailable: 'Non disponibile',
  Inconclusive: 'Parziale / Non conclusivo'
};

export function localizeStatusWord(language: AppLanguage, status: string): string {
  if (language !== 'it') return status;
  return IT_STATUS_WORDS[status] ?? status;
}

export function localizeDiagnosticCheckDef(
  language: AppLanguage,
  def: DiagnosticCheckDefinition
): DiagnosticCheckDefinition {
  if (language !== 'it') return def;
  const tr = IT_DIAGNOSTIC_CHECKS[def.checkId];
  if (!tr) return def;
  return {
    ...def,
    displayName: tr.displayName,
    description: tr.description,
    caveatNote: tr.caveatNote ?? def.caveatNote
  };
}

export function localizeDiagnosticCheckName(
  language: AppLanguage,
  checkId: string | null | undefined,
  fallbackName: string
): string {
  if (language !== 'it') return fallbackName;
  if (checkId && IT_DIAGNOSTIC_CHECKS[checkId]) {
    return IT_DIAGNOSTIC_CHECKS[checkId].displayName;
  }
  const byName = Object.values(IT_DIAGNOSTIC_CHECKS).find((_, idx) => {
    const keys = Object.keys(IT_DIAGNOSTIC_CHECKS);
    return keys[idx] === checkId;
  });
  return byName?.displayName ?? localizeRuntimeText(language, fallbackName);
}

export function localizeMaintenanceOpDef(
  language: AppLanguage,
  op: MaintenanceOperationDefinition
): MaintenanceOperationDefinition {
  if (language !== 'it') return op;
  const tr = IT_MAINTENANCE_OPS[op.operationId];
  if (!tr) return op;
  return {
    ...op,
    displayName: tr.displayName,
    purpose: tr.purpose,
    exactCommandOrScope: tr.exactCommandOrScope,
    consequences: tr.consequences
  };
}

export function localizeMaintenanceOpName(
  language: AppLanguage,
  operationId: string | null | undefined,
  fallbackName: string
): string {
  if (language !== 'it') return fallbackName;
  if (operationId && IT_MAINTENANCE_OPS[operationId]) {
    return IT_MAINTENANCE_OPS[operationId].displayName;
  }
  return localizeRuntimeText(language, fallbackName);
}

export function localizeMaintenanceRecommendation(
  language: AppLanguage,
  rec: MaintenanceRecommendation
): MaintenanceRecommendation {
  if (language !== 'it') return rec;
  return {
    ...rec,
    title: localizeRuntimeText(language, rec.title),
    reason: localizeRuntimeText(language, rec.reason)
  };
}

export function localizeDiagnosticFinding(
  language: AppLanguage,
  finding: DiagnosticFinding
): DiagnosticFinding {
  if (language !== 'it') return finding;
  return {
    ...finding,
    title: localizeRuntimeText(language, finding.title),
    detail: localizeRuntimeText(language, finding.detail),
    recommendation: finding.recommendation
      ? localizeRuntimeText(language, finding.recommendation)
      : finding.recommendation
  };
}

export function localizeNotificationParams(
  language: AppLanguage,
  params: Record<string, string>
): Record<string, string> {
  if (language !== 'it') return params;
  const next: Record<string, string> = {};
  for (const [key, val] of Object.entries(params)) {
    if (key === 'status') {
      next[key] = localizeStatusWord('it', val);
    } else if (key === 'operation') {
      next[key] = localizeRuntimeText('it', val);
    } else {
      next[key] = val;
    }
  }
  return next;
}

/**
 * Translates known application-generated English status messages, summaries, findings,
 * recommendations, and validation errors into Italian at render time.
 * Preserves Windows raw output, package IDs, drive letters, exit codes, and acronyms.
 */
export function localizeRuntimeText(language: AppLanguage, text: string | null | undefined): string {
  if (!text || language !== 'it') {
    return text ?? '';
  }

  let s = text;

  // Exact / prefix operation & check titles
  const exactMap: Record<string, string> = {
    'Windows Version & Installation': 'Versione e Installazione Windows',
    'Pending Restart Indicators': 'Indicatori di Riavvio in Sospeso',
    'Startup Applications Inventory': 'Inventario Applicazioni all\'Avvio',
    'System Errors, Shutdowns & Hardware Events': 'Errori di Sistema, Arresti Imprevisti ed Eventi Hardware',
    'Physical Drive Health & SMART': 'Salute Unità Fisiche e SMART',
    'Volume Capacity, File System & Dirty Bit': 'Capacità Volumi, File System e Dirty Bit',
    'Read-Only Volume Check (CHKDSK)': 'Verifica Volume in Sola Lettura (CHKDSK)',
    'System File Verification (SFC /verifyonly)': 'Verifica File di Sistema (SFC /verifyonly)',
    'Windows Image Quick Check (DISM /CheckHealth)': 'Controllo Rapido Immagine Windows (DISM /CheckHealth)',
    'Windows Image Deep Scan (DISM /ScanHealth)': 'Scansione Approfondita Immagine Windows (DISM /ScanHealth)',
    'Component Store Analysis (DISM /AnalyzeComponentStore)': 'Analisi Archivio Componenti (DISM /AnalyzeComponentStore)',
    'Battery Capacity, Wear & Cycle Assessment': 'Capacità, Usura e Cicli Batteria',
    'Windows Battery Report (powercfg /batteryreport)': 'Report Batteria Windows (powercfg /batteryreport)',
    'Power & Battery Diagnostic Events': 'Eventi Diagnostici Alimentazione e Batteria',
    'User Temporary Files Cleanup': 'Pulizia File Temporanei Utente',
    'Empty Windows Recycle Bin': 'Svuota Cestino Windows',
    'DISM Component Store Cleanup': 'Pulizia Archivio Componenti Windows (DISM)',
    'DISM Restore Windows Image Health': 'Ripristino Integrità Immagine Windows (DISM)',
    'System File Checker Repair (SFC /scannow)': 'Riparazione File di Sistema (SFC /scannow)',
    'Microsoft Defender Signature Update': 'Aggiornamento Definizioni Microsoft Defender',
    'Microsoft Defender Quick Scan': 'Scansione Rapida Microsoft Defender',
    'No pending system restart detected.': 'Nessun riavvio di sistema in sospeso rilevato.',
    'No pending restart indicators detected': 'Nessun indicatore di riavvio in sospeso rilevato',
    'Windows Servicing (CBS), Windows Update, computer rename, and PendingFileRenameOperations flags are clear.': 'I flag di Windows Servicing (CBS), Windows Update, rinomina computer e PendingFileRenameOperations sono puliti.',
    'No startup applications found': 'Nessuna applicazione all\'avvio trovata',
    'No entries were found in standard Run keys or Startup folders.': 'Nessuna voce trovata nelle chiavi Run standard o nelle cartelle Avvio.',
    'Windows Resource Protection did not find any integrity violations.': 'Protezione risorse di Windows: nessuna violazione di integrità trovata.',
    'Windows Resource Protection could not guarantee system integrity.': 'Protezione risorse di Windows non può garantire l’integrità del sistema.',
    'SFC reported conflicting clean and corruption results.': 'SFC ha segnalato risultati contraddittori sulla presenza di file danneggiati.',
    'SFC detected integrity violations without confirming a repair.': 'SFC ha rilevato violazioni dell’integrità senza confermare il ripristino.',
    'SFC output did not conclusively establish system integrity.': 'L’output di SFC non consente di confermare l’integrità del sistema.',
    'Inconclusive SFC verification': 'Verifica SFC non conclusiva',
    'Protected system files verified': 'File di sistema protetti verificati',
    'SFC /verifyonly completed with exit code 0 and confirmed no integrity violations.': 'SFC /verifyonly completato con codice di uscita 0: confermata l\'assenza di violazioni di integrità.',
    'Windows Resource Protection detected system file integrity violations (read-only verification).': 'Protezione risorse di Windows ha rilevato violazioni di integrità nei file di sistema (verifica in sola lettura).',
    'System file integrity violations found': 'Violazioni di integrità dei file di sistema rilevate',
    'Windows image health verified': 'Integrità immagine Windows verificata',
    'Component store within normal bounds': 'Archivio componenti entro i limiti normali',
    'Component store cleanup recommended': 'Pulizia dell\'archivio componenti consigliata',
    'DISM /AnalyzeComponentStore completed: no component store cleanup is currently recommended.': 'DISM /AnalyzeComponentStore completato: al momento non è consigliata alcuna pulizia dell\'archivio componenti.',
    'DISM /AnalyzeComponentStore recommends component store cleanup (read-only analysis).': 'DISM /AnalyzeComponentStore consiglia la pulizia dell\'archivio componenti (analisi di sola lettura).',
    'No available software updates were reported by WinGet.': 'Nessun aggiornamento software disponibile segnalato da WinGet.',
    'Ready. Refresh Defender status or check for WinGet updates manually.': 'Pronto. Aggiorna manualmente lo stato di Defender o verifica gli aggiornamenti WinGet.',
    'Refresh Microsoft Defender status first before running security actions.': 'Aggiorna prima lo stato di Microsoft Defender prima di eseguire azioni di sicurezza.',
    'Refresh Microsoft Defender status first.': 'Aggiorna prima lo stato di Microsoft Defender.',
    'Disabled: a third-party antivirus product is actively managing system protection. VERGIL never enables Microsoft Defender or modifies third-party antivirus settings.': 'Disabilitato: un antivirus di terze parti gestisce attivamente la protezione del sistema. VERGIL non abilita mai Microsoft Defender né modifica le impostazioni di antivirus di terze parti.',
    'Disabled: Microsoft Defender is running in passive mode alongside another security product. VERGIL never alters Defender mode or policies.': 'Disabilitato: Microsoft Defender è in modalità passiva insieme a un altro prodotto di sicurezza. VERGIL non modifica mai la modalità o i criteri di Defender.',
    'Disabled: Microsoft Defender real-time protection is currently turned off. VERGIL never enables Defender automatically.': 'Disabilitato: la protezione in tempo reale di Microsoft Defender è attualmente disattivata. VERGIL non abilita mai Defender automaticamente.',
    'Verified Microsoft Windows Package Manager (winget.exe) was not detected on this system.': 'Windows Package Manager (winget.exe) verificato da Microsoft non è stato rilevato su questo sistema.',
    'Windows Package Manager (winget.exe) is unavailable.': 'Windows Package Manager (winget.exe) non è disponibile.',
    'Explicit user confirmation is required before installing software updates.': 'È richiesta la conferma esplicita dell\'utente prima di installare gli aggiornamenti software.',
    'Explicit user confirmation is required before running Microsoft Defender actions.': 'È richiesta la conferma esplicita dell\'utente prima di eseguire azioni Microsoft Defender.',
    'Another security or software update operation is currently running.': 'Un\'altra operazione di sicurezza o aggiornamento software è già in corso.',
    'Run Check for updates first so exact package IDs and target versions can be reviewed and validated.': 'Esegui prima "Verifica aggiornamenti" per poter esaminare e convalidare gli ID pacchetto e le versioni di destinazione.',
    'No valid packages were selected.': 'Nessun pacchetto valido selezionato.',
    'WinGet source agreements have not been accepted yet. Accept them interactively in WinGet first (VERGIL never auto-accepts agreements).': 'Gli accordi delle origini WinGet non sono ancora stati accettati. Accettali prima in modo interattivo in WinGet (VERGIL non li accetta mai automaticamente).',
    'WinGet update output could not be conclusively parsed (localized or unexpected format).': 'Impossibile interpretare in modo conclusivo l\'output di WinGet (formato localizzato o imprevisto).',
    'Unable to reach desktop host to start diagnostic run.': 'Impossibile contattare l\'host desktop per avviare la diagnostica.',
    'Unable to start maintenance operation.': 'Impossibile avviare l\'operazione di manutenzione.',
    'Unable to generate maintenance preview.': 'Impossibile generare l\'anteprima di manutenzione.',
    'Unable to start WinGet package updates.': 'Impossibile avviare gli aggiornamenti pacchetti WinGet.',
    'Review the current update and confirm a separate retry.': 'Controlla l’elenco aggiornato e conferma separatamente il nuovo tentativo.',
    'Unable to start Microsoft Defender action.': 'Impossibile avviare l\'azione Microsoft Defender.',
    'Unable to open native Windows tool from the desktop host.': 'Impossibile aprire lo strumento nativo di Windows dall\'host desktop.',
    'Opened Windows Event Viewer.': 'Visualizzatore eventi di Windows aperto.',
    'Opened Windows Task Manager (Startup apps).': 'Gestione attività di Windows aperta (App di avvio).',
    'Opened Windows Update Settings.': 'Impostazioni di Windows Update aperte.',
    'Inspect Windows Logs -> System and Application for recent Critical or Error entries.': 'Esamina Registri di Windows → Sistema e Applicazione per eventi Critici o Errore recenti.',
    'Review startup entries directly in Windows Task Manager without automatic modifications.': 'Esamina le voci di avvio direttamente in Gestione attività di Windows senza modifiche automatiche.',
    'Review pending Windows updates or restart prompts directly in Windows Settings.': 'Verifica gli aggiornamenti Windows in sospeso o le richieste di riavvio direttamente nelle Impostazioni di Windows.',
    'In the Windows Properties dialog, open the Tools tab and choose Error checking -> Check. Back up important files first; VERGIL never runs automatic disk repairs.': 'Nella finestra Proprietà di Windows, apri la scheda Strumenti e scegli Controllo errori → Controlla. Esegui prima un backup dei file importanti; VERGIL non esegue mai riparazioni disco automatiche.',
    'Another diagnostic run is already in progress.': 'Un\'altra esecuzione diagnostica è già in corso.',
    'No active diagnostic run to cancel.': 'Nessuna esecuzione diagnostica attiva da annullare.',
    'Cancellation requested. Non-servicing checks will stop cleanly.': 'Annullamento richiesto. Le verifiche non-servicing verranno interrotte in sicurezza.',
    'Windows servicing operations (SFC / DISM) cannot be forcibly terminated safely. VERGIL will let the active servicing operation finish cleanly.': 'Le operazioni di Windows Servicing (SFC / DISM) non possono essere terminate forzatamente in sicurezza. VERGIL lascerà completare regolarmente l\'operazione attiva.',
    'Administrative elevation unavailable': 'Elevazione amministrativa non disponibile',
    'Cancelled by user': 'Annullato dall\'utente',
    'The non-servicing diagnostic process was stopped before completion.': 'Il processo diagnostico non-servicing è stato arrestato prima del completamento.',
    'Passive Windows DXGI/PDH telemetry only. Active vendor polling is disabled on hybrid multi-GPU systems to avoid waking an inactive dedicated GPU.': 'Solo telemetria passiva Windows DXGI/PDH. Il polling attivo vendor è disabilitato sui sistemi multi-GPU ibridi per evitare di risvegliare una GPU dedicata inattiva.',
    'Passive Windows DXGI/PDH telemetry (utilization and memory). Vendor thermal, clock, and power sensors are not actively polled.': 'Telemetria passiva Windows DXGI/PDH (utilizzo e memoria). I sensori vendor di temperatura, frequenza e potenza non sono interrogati attivamente.',
    'Passive Windows DXGI/PDH telemetry only. Active vendor GPU polling is disabled until validated for safe read-only use.': 'Solo telemetria passiva Windows DXGI/PDH. Il polling attivo GPU vendor è disabilitato fino a convalida.',
    'Dedicated GPU is currently in low-power D3 sleep; skipped to avoid waking it.': 'La GPU dedicata è attualmente in sospensione D3 a basso consumo; esclusa dal polling per non risvegliarla.',
    'Integrated GPUs do not expose an independent GPU fan sensor.': 'Le GPU integrate non espongono un sensore ventola GPU indipendente.',
    'Active vendor GPU polling (NVML/ADL2) is enabled, but this adapter or driver did not expose this sensor.': 'Il polling attivo GPU vendor (NVML/ADL2) è attivo, ma questa scheda o il driver non hanno esposto questo sensore.',
    'Advanced Monitoring is active, but the vendor API (NVML/ADL2) did not expose this sensor for this adapter.': 'Il Monitoraggio Avanzato è attivo, ma l\'API vendor (NVML/ADL2) non ha esposto questo sensore per questa scheda.',
    'Windows user-mode APIs do not expose CPU package temperature. ACPI thermal zones are shown separately under Cooling.': 'Le API utente di Windows non espongono la temperatura package CPU. Le zone termiche ACPI sono mostrate separatamente in Raffreddamento.',
    'CPU package temperature requires kernel-level MSR access on Intel processors; VERGIL does not install kernel drivers. ACPI thermal zones are shown separately under Cooling.': 'La temperatura package CPU richiede accesso kernel MSR sui processori Intel; VERGIL non installa driver kernel. Le zone termiche ACPI sono mostrate separatamente in Raffreddamento.',
    'CPU package power (RAPL MSR) requires kernel-level access on Intel processors; VERGIL does not install kernel drivers.': 'La potenza package CPU (RAPL MSR) richiede accesso kernel sui processori Intel; VERGIL non installa driver kernel.',
    'Advanced Monitoring is active, but no driverless vendor API exposed CPU package temperature on this processor (MSR access requires kernel drivers that VERGIL does not install).': 'Il Monitoraggio Avanzato è attivo, ma nessuna API vendor senza driver ha esposto la temperatura package CPU su questo processore (l\'accesso MSR richiede driver kernel che VERGIL non installa).',
    'Advanced Monitoring is active, but no driverless vendor API exposed CPU package power on this processor (MSR access requires kernel drivers that VERGIL does not install).': 'Il Monitoraggio Avanzato è attivo, ma nessuna API vendor senza driver ha esposto la potenza package CPU su questo processore (l\'accesso MSR richiede driver kernel che VERGIL non installa).',
    'Motherboard Super I/O and embedded controller fan RPM sensors are not exposed by standard Windows user-mode APIs. VERGIL does not install kernel drivers; ACPI platform thermal zones are shown when readable.': 'I sensori RPM delle ventole scheda madre Super I/O ed Embedded Controller non sono esposti dalle API utente standard di Windows. VERGIL non installa driver kernel; le zone termiche ACPI della piattaforma sono mostrate quando leggibili.',
    'Emptied the live Windows Recycle Bin after native Windows confirmation (post-operation check observed 0 remaining items; exact deleted item count and freed space are unavailable from Windows Shell).': 'Cestino Windows svuotato dopo la conferma nativa di Windows (la verifica post-operazione ha rilevato 0 elementi residui; il conteggio esatto degli elementi eliminati e lo spazio liberato non sono restituiti da Windows Shell).',
    'Exact deleted item count and recovered space are unavailable because Windows Shell does not report verified per-item deletion measurements.': 'Il conteggio esatto degli elementi eliminati e lo spazio recuperato non sono disponibili perché Windows Shell non restituisce misure verificate per singolo elemento.',
    'Already-empty disposition is not supported by independent initial-state evidence in the current result contract; the empty post-operation observation reflects only the state after execution.': 'La classificazione come già vuoto non è supportata da prove indipendenti sullo stato iniziale nel contratto di risultato corrente; l\'osservazione post-operazione di Cestino vuoto riflette solo lo stato successivo all\'esecuzione.',
    'Already-empty disposition was not supported by post-operation Recycle Bin verification.': 'La classificazione come già vuoto non è stata confermata dalla verifica post-operazione del Cestino.',
    'Operation was cancelled in the native Windows Shell confirmation dialog and is not reported as completed.': 'L\'operazione è stata annullata nella finestra di conferma nativa di Windows Shell e non viene segnalata come completata.',
    'Shell execution returned generic error E_UNEXPECTED (0x8000FFFF); the empty post-operation observation reflects only the state after execution and does not establish whether the Recycle Bin was already empty beforehand or whether deletion occurred.': 'L\'esecuzione Shell ha restituito l\'errore generico E_UNEXPECTED (0x8000FFFF); l\'osservazione post-operazione di Cestino vuoto riflette solo lo stato successivo all\'esecuzione e non stabilisce se il Cestino fosse già vuoto prima né se sia avvenuta un\'eliminazione.',
    'Completion could not be verified: native confirmation may have been declined, emptying may have been partial, or live contents may have changed concurrently.': 'Impossibile verificare il completamento: la conferma nativa potrebbe essere stata rifiutata, lo svuotamento potrebbe essere stato parziale o il contenuto live potrebbe essere cambiato contemporaneamente.'
  };

  if (exactMap[s]) {
    return exactMap[s];
  }

  // Regex-driven dynamic runtime patterns (preserving dynamic values, IDs, volumes, exit codes)
  const patterns: Array<[RegExp, (...args: string[]) => string]> = [
    [
      /^Started (\d+) diagnostic check\(s\)\.$/i,
      (_, n) => `Avviate ${n} verifiche diagnostiche.`
    ],
    [
      /^Running (.+?)\.\.\.$/i,
      (_, name) => `Esecuzione di ${localizeRuntimeText('it', name)}...`
    ],
    [
      /^Read-only CHKDSK on ([A-Z]:) completed with no file system problems found\.$/i,
      (_, v) => `CHKDSK in sola lettura su ${v} completato: nessun problema rilevato nel file system.`
    ],
    [
      /^No file system errors detected on ([A-Z]:)$/i,
      (_, v) => `Nessun errore del file system rilevato su ${v}`
    ],
    [
      /^Read-only CHKDSK on ([A-Z]:) could not complete on the active volume \(exit code (-?\d+)\)\. This does not confirm filesystem corruption\.$/i,
      (_, v, c) => `CHKDSK in sola lettura su ${v} non è riuscito a completare il controllo sul volume attivo (codice di uscita ${c}). Questo non conferma una corruzione del file system.`
    ],
    [
      /^Read-only CHKDSK did not complete on ([A-Z]:) \(exit code (-?\d+)\)$/i,
      (_, v, c) => `CHKDSK in sola lettura non completato su ${v} (codice di uscita ${c})`
    ],
    [
      /^Read-only CHKDSK on ([A-Z]:) exited with code 3 without confirmed filesystem corruption in captured output\.$/i,
      (_, v) => `CHKDSK in sola lettura su ${v} terminato con codice 3 senza corruzione del file system confermata nell'output acquisito.`
    ],
    [
      /^Inconclusive CHKDSK exit code 3 on ([A-Z]:)$/i,
      (_, v) => `Codice di uscita CHKDSK 3 non conclusivo su ${v}`
    ],
    [
      /^Read-only CHKDSK on ([A-Z]:) reported potential file system findings \(exit code (-?\d+)\)\.$/i,
      (_, v, c) => `CHKDSK in sola lettura su ${v} ha segnalato potenziali anomalie del file system (codice di uscita ${c}).`
    ],
    [
      /^Read-only CHKDSK reported (?:potential )?findings on ([A-Z]:)$/i,
      (_, v) => `CHKDSK in sola lettura ha segnalato potenziali anomalie su ${v}`
    ],
    [
      /^Read-only CHKDSK on ([A-Z]:) exited with code (\d+), but no explicit corruption summary was matched in captured output\.$/i,
      (_, v, c) => `CHKDSK in sola lettura su ${v} terminato con codice ${c}, ma non è stato riscontrato un riepilogo esplicito di corruzione nell'output acquisito.`
    ],
    [
      /^Unconfirmed CHKDSK exit code (\d+) on ([A-Z]:)$/i,
      (_, c, v) => `Codice di uscita CHKDSK ${c} non confermato su ${v}`
    ],
    [
      /^Read-only CHKDSK on ([A-Z]:) failed \(exit code (-?\d+)\)\.$/i,
      (_, v, c) => `CHKDSK in sola lettura su ${v} non riuscito (codice di uscita ${c}).`
    ],
    [
      /^Read-only CHKDSK on ([A-Z]:) exited with code 0, but localized output could not be conclusively classified\.$/i,
      (_, v) => `CHKDSK in sola lettura su ${v} terminato con codice 0, ma l'output localizzato non può essere classificato in modo conclusivo.`
    ],
    [
      /^Opened Windows Volume Properties for ([A-Z]:)\.$/i,
      (_, v) => `Finestra Proprietà di Windows aperta per il volume ${v}.`
    ],
    [
      /^Opened File Explorer for ([A-Z]:) \(direct Properties sheet was unavailable\)\.$/i,
      (_, v) => `Esplora file aperto per ${v} (la scheda Proprietà diretta non era disponibile).`
    ],
    [
      /^Right-click local drive ([A-Z]:) in File Explorer -> Properties -> Tools -> Error checking\. Back up important files before running any disk repair\.$/i,
      (_, v) => `Fai clic destro sull'unità locale ${v} in Esplora file → Proprietà → Strumenti → Controllo errori. Esegui un backup dei file importanti prima di qualsiasi riparazione disco.`
    ],
    [
      /^Found (\d+) available update\(s\) \((\d+) selectable\)(?:; (\d+) package\(s\) with unknown versions omitted)?\.$/i,
      (_, total, sel, unk) =>
        `Trovati ${total} aggiornamenti disponibili (${sel} selezionabili)` +
        (unk ? `; ${unk} pacchetti con versione sconosciuta esclusi.` : '.')
    ],
    [
      /^Started sequential WinGet update for (\d+) package\(s\)\.$/i,
      (_, n) => `Avviato aggiornamento sequenziale WinGet per ${n} pacchetto/i.`
    ],
    [
      /^Starting sequential WinGet update for (\d+) selected package\(s\)\.\.\.$/i,
      (_, n) => `Avvio aggiornamento sequenziale WinGet per ${n} pacchetto/i selezionati...`
    ],
    [
      /^Updating (\d+) package\(s\) via WinGet$/i,
      (_, n) => `Aggiornamento di ${n} pacchetto/i tramite WinGet`
    ],
    [
      /^Updating (.+?) \((.+?) -> (.+?)\) \[(\d+)\/(\d+)\]\.\.\.$/i,
      (_, name, id, ver, cur, tot) => `Aggiornamento di ${name} (${id} → ${ver}) [${cur}/${tot}]...`
    ],
    [
      /^Refreshing available WinGet updates after installation\.\.\.$/i,
      () => 'Aggiornamento elenco pacchetti WinGet disponibili dopo l\'installazione...'
    ],
    [
      /^Finished (\d+) package update\(s\): (\d+) succeeded(.*)$/i,
      (_, tot, ok, rest) => {
        const translatedRest = rest
          .replace(/require manual restart/gi, 'richiedono riavvio manuale')
          .replace(/\bskipped\b/gi, 'saltati')
          .replace(/\binconclusive\b/gi, 'non conclusivi')
          .replace(/\bfailed\b/gi, 'non riusciti');
        return `Completati ${tot} aggiornamenti pacchetti: ${ok} riusciti${translatedRest}`;
      }
    ],
    [
      /^WinGet update rejected:\s*(.+)$/i,
      (_, reason) => `Aggiornamento WinGet rifiutato: ${localizeRuntimeText('it', reason)}`
    ],
    [
      /^Package '(.+?)' \((.+?) from '(.+?)'\) does not match the reviewed update list\. Refresh updates and try again\.$/i,
      (_, id, ver, src) => `Il pacchetto '${id}' (${ver} da '${src}') non corrisponde all'elenco revisionato. Aggiorna l'elenco e riprova.`
    ],
    [
      /^Select between 1 and (\d+) packages to update\.$/i,
      (_, max) => `Seleziona tra 1 e ${max} pacchetti da aggiornare.`
    ],
    [
      /^Found (\d+) startup entries \((\d+) enabled, (\d+) disabled by StartupApproved\)\.$/i,
      (_, total, en, dis) => `Trovate ${total} voci di avvio (${en} attive, ${dis} disabilitate da StartupApproved).`
    ],
    [
      /^(\d+) Windows restart indicator\(s\) detected\.$/i,
      (_, n) => `Rilevati ${n} indicatori di riavvio Windows in sospeso.`
    ],
    [
      /^No Windows Update\/CBS restart required \((\d+) routine PendingFileRenameOperations entries present\)\.$/i,
      (_, n) => `Nessun riavvio Windows Update/CBS richiesto (presenti ${n} voci di routine in PendingFileRenameOperations).`
    ],
    [
      /^SFC \/verifyonly did not complete cleanly \(exit code (-?\d+)\)\.$/i,
      (_, c) => `SFC /verifyonly non completato correttamente (codice di uscita ${c}).`
    ],
    [
      /^DISM \/(CheckHealth|ScanHealth) detected no component store corruption\.$/i,
      (_, cmd) => `DISM /${cmd}: nessun danneggiamento dell'archivio componenti rilevato.`
    ],
    [
      /^DISM \/(CheckHealth|ScanHealth) detected Windows component store corruption \(read-only check\)\.$/i,
      (_, cmd) => `DISM /${cmd} ha rilevato danneggiamenti nell'archivio componenti Windows (controllo di sola lettura).`
    ],
    [
      /^Preview ready:\s*(.+)$/i,
      (_, rest) => `Anteprima pronta: ${localizeRuntimeText('it', rest)}`
    ],
    [
      /^Started (.+?)\.$/i,
      (_, name) => `Avviato: ${localizeRuntimeText('it', name)}.`
    ],
    [
      /^No driverless NVML\/ADL2 vendor sensor provider is available for (.+?) adapters; Windows DXGI\/PDH utilization and memory remain active\.$/i,
      (_, vendor) => `Nessun provider sensori vendor NVML/ADL2 senza driver disponibile per adattatori ${vendor}; utilizzo e memoria Windows DXGI/PDH restano attivi.`
    ],
    [
      /^Recycle Bin emptying was cancelled in the native Windows Shell confirmation dialog \(HRESULT (0x[0-9A-F]+)\)\.(?: Post-operation observation shows ([\d,.]+) item\(s\) currently in the Recycle Bin\.)?$/i,
      (_, hr, count) =>
        `Svuotamento del Cestino annullato nella finestra di conferma nativa di Windows Shell (HRESULT ${hr}).` +
        (count ? ` L'osservazione post-operazione mostra attualmente ${count} elemento/i nel Cestino.` : '')
    ],
    [
      /^Windows Shell returned S_FALSE\. Post-operation inspection (?:observed ([\d,.]+) remaining item\(s\)|was unavailable)\. The deletion outcome is unconfirmed\.$/i,
      (_, count) => `Windows Shell ha restituito S_FALSE. ${count ? `Elementi residui osservati: ${count}.` : 'Verifica successiva non disponibile.'} Esito dello svuotamento non confermato.`
    ],
    [
      /^Windows Shell returned S_OK, but post-operation inspection still observed ([\d,.]+) item\(s\) in the Recycle Bin\. The native confirmation dialog may have been declined, emptying may have been partial, or new items may have been recycled concurrently\.$/i,
      (_, count) =>
        `Windows Shell ha restituito S_OK, ma l'ispezione post-operazione ha rilevato ancora ${count} elemento/i nel Cestino. La finestra di conferma nativa potrebbe essere stata rifiutata, lo svuotamento potrebbe essere stato parziale o nuovi elementi potrebbero essere stati spostati nel Cestino contemporaneamente.`
    ],
    [
      /^Windows Shell returned S_OK, but post-operation Recycle Bin verification failed \(HRESULT ([^)]+)\)\. Completion and deletion measurements could not be verified\.$/i,
      (_, hr) =>
        `Windows Shell ha restituito S_OK, ma la verifica post-operazione del Cestino non è riuscita (HRESULT ${hr}). Non è stato possibile verificare il completamento né le misure di eliminazione.`
    ],
    [
      /^Windows Shell returned E_UNEXPECTED \(HRESULT (0x[0-9A-F]+)\) while emptying the Recycle Bin\. Independent post-operation inspection observed 0 remaining items, which reflects only the state after execution and does not prove that the Recycle Bin was already empty beforehand or that items were deleted\.$/i,
      (_, hr) =>
        `Windows Shell ha restituito E_UNEXPECTED (HRESULT ${hr}) durante lo svuotamento del Cestino. L'ispezione post-operazione indipendente ha rilevato 0 elementi residui, dato che riflette solo lo stato dopo l'esecuzione e non dimostra che il Cestino fosse già vuoto prima né che siano stati eliminati elementi.`
    ],
    [
      /^Windows Shell failed to empty the Recycle Bin \(E_UNEXPECTED, HRESULT (0x[0-9A-F]+)\)\. Post-operation inspection still observed ([\d,.]+) item\(s\) remaining in the Recycle Bin\.$/i,
      (_, hr, count) =>
        `Windows Shell non è riuscito a svuotare il Cestino (E_UNEXPECTED, HRESULT ${hr}). L'ispezione post-operazione ha rilevato ancora ${count} elemento/i nel Cestino.`
    ],
    [
      /^Windows Shell failed to empty the Recycle Bin \(E_UNEXPECTED, HRESULT (0x[0-9A-F]+)\), and post-operation Recycle Bin inspection was unavailable \(HRESULT ([^)]+)\)\.$/i,
      (_, hr, postHr) =>
        `Windows Shell non è riuscito a svuotare il Cestino (E_UNEXPECTED, HRESULT ${hr}) e l'ispezione post-operazione del Cestino non è disponibile (HRESULT ${postHr}).`
    ],
    [
      /^Windows Shell failed to empty the Recycle Bin \(HRESULT (0x[0-9A-F]+)\)\.$/i,
      (_, hr) => `Windows Shell non è riuscito a svuotare il Cestino (HRESULT ${hr}).`
    ],
    [
      /^Windows Shell returned HRESULT (0x[0-9A-F]+) and independent post-operation inspection observed 0 remaining items, which does not establish whether the Recycle Bin was already empty before execution or whether items were deleted\.$/i,
      (_, hr) =>
        `Windows Shell ha restituito HRESULT ${hr} e l'ispezione post-operazione indipendente ha rilevato 0 elementi residui, dato che non stabilisce se il Cestino fosse già vuoto prima dell'esecuzione né se siano stati eliminati elementi.`
    ],
    [
      /^Recycle Bin already-empty classification could not be verified \(Shell HRESULT (0x[0-9A-F]+)\) and post-operation inspection did not observe an empty Recycle Bin\.$/i,
      (_, hr) =>
        `Impossibile verificare la classificazione del Cestino come già vuoto (HRESULT Shell ${hr}) e l'ispezione post-operazione non ha rilevato un Cestino vuoto.`
    ],
    [
      /^Live post-operation observation: ([\d,.]+) item\(s\) remaining(?: \(([^)]+)\))?\.$/i,
      (_, count, size) =>
        `Osservazione live post-operazione: ${count} elemento/i residui${size ? ` (${size})` : ''}.`
    ],
    [
      /^Live post-operation observation unavailable \(HRESULT ([^)]+)\)\.$/i,
      (_, hr) => `Osservazione live post-operazione non disponibile (HRESULT ${hr}).`
    ]
  ];

  for (const [regex, replacer] of patterns) {
    if (regex.test(s)) {
      return s.replace(regex, replacer);
    }
  }

  // Targeted inline clause replacements for recurring VERGIL caveat & recommendation fragments
  s = s
    .replace(
      'Note: Read-only CHKDSK on a live mounted volume can report transient inconsistencies caused by active writes. VERGIL never runs repair, dismount, or reboot-scheduled CHKDSK flags.',
      'Nota: CHKDSK in sola lettura su un volume attivo montato può segnalare incoerenze transitorie causate da scritture in corso. VERGIL non esegue mai flag di riparazione, smontaggio o riavvio.'
    )
    .replace(
      'Back up important data before running any offline Windows disk check. Repeat the read-only check when disk activity is idle, or open the volume\'s native Windows Properties -> Tools -> Error checking dialog to inspect the volume safely.',
      'Esegui il backup dei dati importanti prima di qualsiasi controllo disco offline di Windows. Ripeti la verifica in sola lettura a disco inattivo oppure apri Proprietà di Windows → Strumenti → Controllo errori del volume.'
    )
    .replace(
      'Windows CHKDSK exit code 3 can indicate an incomplete check, transient live-volume activity, or an unverified condition rather than confirmed filesystem corruption.',
      'Il codice di uscita 3 di Windows CHKDSK può indicare un controllo incompleto, scritture transitorie sul volume attivo o una condizione non verificata, non necessariamente corruzione confermata del file system.'
    )
    .replace(
      'The volume could not be checked completely while active.',
      'Impossibile completare il controllo del volume mentre è attivo.'
    )
    .replace(
      'Inspect the preserved final output summary to confirm whether findings are persistent.',
      'Ispeziona il riepilogo finale preservato nell\'output per verificare se i rilievi sono persistenti.'
    )
    .replace(
      'Review the preserved final output summary directly.',
      'Esamina direttamente il riepilogo finale preservato nell\'output.'
    )
    .replace(
      'Invalid or ambiguous WinGet package ID',
      'ID pacchetto WinGet non valido o ambiguo'
    )
    .replace(
      'is not in the approved sources list (winget, msstore).',
      'non rientra tra le origini approvate (winget, msstore).'
    )
    .replace(
      'Invalid or ambiguous target version',
      'Versione di destinazione non valida o ambigua'
    )
    .replace(
      'Exit code:',
      'Codice di uscita:'
    );

  return s;
}
