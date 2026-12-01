# VERGIL — Independent Audit Findings Assessment

## 1. Assessment metadata

| Field | Value |
|---|---|
| Project | VERGIL |
| Release | 0.1.0-alpha |
| Assessment date | 2026-12-01 |
| Audited branch | main |
| Audited commit | 3908abdde341d86ab2b1633b1dd249f7f68d4bfa |
| Original auditor | OpenAI Codex — GPT-6.2-Astra, Extra High |
| Secondary reviewer | ChatGPT — source-level assessment through GitHub |
| Implementation agent | Google Antigravity / Gemini |
| Original audit | 001_independent_audit_report.md |
| Assessment status | Complete |
| Remediation status | Not started |
| Release decision | NO-GO |

## 2. Purpose

This document records the secondary technical assessment of all 31 findings identified during the independent comprehensive pre-release audit of VERGIL.

Its purpose is to:

- Validate the original findings against the audited source revision.
- Distinguish confirmed defects from conditional risks.
- Preserve the original severity classification.
- Identify mandatory release corrections.
- Establish minimum regression and acceptance requirements.
- Prevent unnecessary architectural changes and scope expansion.

The original Codex report remains unchanged and is the authoritative historical record of the initial audit.

## 3. Assessment methodology and limitations

The secondary assessment was performed through direct inspection of relevant repository source files at the audited commit.

The assessment was static and read-only.

No application binaries, Windows maintenance operations, antivirus actions, installers, uninstallers, or project tests were executed.

No repository files were modified during the assessment.

The local release archive was not independently inspected by the secondary reviewer. Binary metadata and archive integrity observations therefore remain attributed to the original Codex audit.

Confirmation of a source-level defect does not establish successful exploitation, runtime prevalence, or measured operational impact.

External Microsoft documentation was consulted to clarify NVMe health information, battery capacity units, and fan speed semantics.

This assessment is not a security certification.

## 4. Assessment summary

### Original severity distribution

| Severity | Count |
|---|---:|
| P0 — Critical | 0 |
| P1 — High | 12 |
| P2 — Medium | 17 |
| P3 — Low | 2 |
| Total | 31 |

### Secondary assessment distribution

| Classification | Count |
|---|---:|
| Confirmed source-level findings | 28 |
| Conditional risks | 2 |
| Partially independently confirmed | 1 |
| Rejected findings | 0 |
| Total | 31 |

All original finding identifiers and severity classifications are retained.

A confirmed finding may still have environmental prerequisites or unverified runtime consequences.

## 5. Group A — Security & Privilege Hardening

### V-02 — Elevated desktop execution

**Severity:** P1  
**Assessment:** Confirmed  
**Release disposition:** Blocking

Evidence:
- src/Vergil.Desktop/app.manifest:8
- src/Vergil.Desktop/App.xaml.cs:13–33
- src/Vergil.Desktop/MainWindow.xaml.cs:55–73

The asInvoker execution level inherits the launching process privileges. Desktop startup does not explicitly reject an elevated process token.

Required correction:
- Reject elevated desktop execution before application services are initialized.
- Provide clear standard-user launch instructions.
- Preserve the dedicated native launcher and elevated worker architecture.

Acceptance requirements:
- Standard Explorer launch succeeds.
- Elevated parent launch is rejected.
- Explicit administrator launch is rejected.
- No desktop monitoring, persistence, maintenance, or WebView services initialize before rejection.

### V-03 — Inconsistent deployment ACL validation

**Severity:** P1  
**Assessment:** Confirmed  
**Release disposition:** Blocking

Evidence:
- src/Vergil.Infrastructure/Privilege/TrustedDeploymentValidator.cs:615–657
- src/Vergil.Launcher/LauncherSecurity.cpp:345–431
- scripts/Install-Vergil.ps1:474–509

Runtime validation relies on a limited denylist of security principals and does not consistently enforce trusted ownership.

Required correction:
- Establish a consistent trusted-owner and write-principal policy across installer, managed validator, and native launcher.
- Cover relevant ancestors and privileged runtime load inputs.
- Reject unsafe or unverifiable security descriptors.

Acceptance requirements:
- Unexpected ownership is rejected.
- Individual-user and custom-group write permissions are rejected.
- Writable privileged dependencies are rejected.
- Correctly protected installations remain functional.

### V-04 — Bootstrap token pathname race

**Severity:** P1  
**Assessment:** Confirmed; impact conditional  
**Release disposition:** Blocking

Evidence:
- src/Vergil.Infrastructure/Privilege/ElevatedHelperClient.cs:809–833
- src/Vergil.Elevated/Program.cs:88–110,251–263

Token validation, reading, and deletion are separate pathname-based operations. Reading is not bounded before content validation.

Arbitrary privileged file deletion has not been demonstrated.

Required correction:
- Bind token validation and bounded reading to the verified object.
- Avoid privileged deletion through a mutable user-controlled pathname.
- Establish restrictive permissions before exposing token contents.
- Keep token lifecycle and cleanup deterministic.

Acceptance requirements:
- Changed token identity is rejected.
- Oversized token files are rejected safely.
- Invalid token contents cannot trigger unintended deletion.
- Bootstrap remains compatible with supported UAC configurations.

### V-05 — Servicing log protection failure

**Severity:** P1  
**Assessment:** Confirmed  
**Release disposition:** Blocking

Evidence:
- src/Vergil.Elevated/ElevatedDiagnosticRunner.cs:441–472
- src/Vergil.Elevated/ServicingProcessLauncher.cs:81–103

The servicing log directory can remain in use after ACL configuration fails. The complete filesystem chain and ownership are not sufficiently established.

Required correction:
- Verify the protected servicing directory hierarchy.
- Fail closed on ownership, ACL, or filesystem validation failures.
- Create output capture files exclusively.
- Separate test fixtures from production security policy.

Acceptance requirements:
- Unsafe ancestors and ownership are rejected.
- ACL application failures prevent servicing startup.
- Unexpected existing capture files are not overwritten.
- Normal servicing capture remains functional.

### V-06 — Elevated Defender command provenance

**Severity:** P1  
**Assessment:** Conditional risk  
**Release disposition:** Blocking for elevated Defender fallback

Evidence:
- src/Vergil.Elevated/ElevatedDiagnosticRunner.cs:271–282,382–398
- src/Vergil.Launcher/LauncherSecurity.cpp:583–632

The fixed System32 PowerShell executable and sanitized environment are positive controls. However, the source of the resolved Defender commands is not explicitly established.

No substituted command execution has been demonstrated.

Required correction:
- Establish verified provenance of the Defender command provider.
- Disable elevated Defender fallback if sufficient provenance cannot be established.

Acceptance requirements:
- Verified command resolution under supported elevation configurations.
- Unverified providers cannot execute elevated Defender operations.
- Standard monitoring remains functional when elevated fallback is unavailable.

### V-13 — Incomplete bidirectional IPC authentication

**Severity:** P2  
**Assessment:** Confirmed  
**Release disposition:** Required before distribution

Evidence:
- src/Vergil.Infrastructure/Privilege/ElevatedHelperClient.cs:723–767
- src/Vergil.Elevated/PrivilegedRequestDispatcher.cs:47–74
- src/Vergil.Core/Privilege/PrivilegedContracts.cs:253–294
- src/Vergil.Launcher/LauncherSecurity.cpp:490–578

The existing PID and token checks provide meaningful protection. However, endpoint provenance, response correlation, and duplicate mutating request handling remain incomplete.

Required correction:
- Verify both communication endpoints.
- Correlate responses with request identifiers and expected operations.
- Prevent duplicate execution of mutating requests.
- Establish the intended authorization scope of elevated sessions.

Acceptance requirements:
- Unexpected endpoints are rejected.
- Mismatched responses are rejected.
- Duplicate requests cannot repeat a mutating operation.
- Diagnostic-only authorization does not silently expand into unrelated privileged actions.

### V-14 — Unbounded IPC reads and incomplete deadlines

**Severity:** P2  
**Assessment:** Confirmed  
**Release disposition:** Blocking for elevated IPC

Evidence:
- src/Vergil.Elevated/ElevatedPipeServer.cs:42–85
- src/Vergil.Infrastructure/Privilege/ElevatedHelperClient.cs:703–753
- src/Vergil.Core/Privilege/PrivilegedContracts.cs:219–235

Message limits are applied after complete input reads. Client response reads lack explicit bounded deadlines.

Required correction:
- Apply size limits during message reception.
- Reject unexpected peers before reading request bodies.
- Establish bounded and cancellable read/write deadlines.

Acceptance requirements:
- Oversized frames are rejected.
- Incomplete frames cannot indefinitely occupy the server.
- Unresponsive peers cannot indefinitely block desktop shutdown or monitoring.
- Valid IPC requests continue to function.

### V-15 — Best-effort process containment

**Severity:** P2  
**Assessment:** Confirmed; detached recovery requires runtime verification  
**Release disposition:** Required before distribution

Evidence:
- src/Vergil.Launcher/main.cpp:136–185
- src/Vergil.Elevated/ElevatedDiagnosticRunner.cs:313–356

Job Object configuration, worker assignment, and thread resumption results are not sufficiently validated.

Detached servicing operations also lack established durable completion reconciliation.

Required correction:
- Require successful containment before worker execution.
- Handle process creation and resumption failures safely.
- Persist and reconcile unfinished servicing operation state.
- Preserve the prohibition against forcibly terminating active Windows servicing.

Acceptance requirements:
- Injected containment failures prevent worker startup.
- Normal worker lifecycle remains functional.
- Detached servicing can continue safely after desktop exit.
- Unfinished operations are accurately represented after restart.

## 6. Group B — Maintenance & Update Safety

### V-07 — Recycle Bin preview mismatch

**Severity:** P1  
**Assessment:** Confirmed  
**Release disposition:** Blocking

Evidence:
- src/Vergil.Infrastructure/Maintenance/WindowsRecycleBinProvider.cs:23–52
- src/Vergil.Infrastructure/Maintenance/MaintenanceService.cs:203–215,338–376

Recycle Bin execution affects current contents rather than a verified snapshot of reviewed items.

Reported deletion counts can also be incorrect.

Required correction:
- Bind deletion to explicitly authorized contents, or use an explicit native whole-bin confirmation with clearly defined live scope.
- Alternatively, retain read-only analysis and delegate emptying to Windows.
- Do not report preview estimates as verified deletion results.

Acceptance requirements:
- Empty preview followed by new items.
- Changed contents with unchanged item count.
- Accurate cancellation and completion reporting.
- No irreversible deletion outside the authorized scope.

### V-10 — WinGet timeout and overlapping operations

**Severity:** P1  
**Assessment:** Confirmed  
**Release disposition:** Blocking

Evidence:
- src/Vergil.Infrastructure/Security/SecurityUpdateService.cs:470–487,978–1086

A timed-out WinGet process may continue running while the batch advances or releases its busy state.

The reported installed version is inferred rather than independently observed.

Required correction:
- Introduce an explicit indeterminate or pending-reconciliation state.
- Prevent subsequent installations while a previous operation remains unresolved.
- Reconcile interrupted operations after application restart.
- Record observed installed versions or mark them unknown.

Acceptance requirements:
- An update exceeding its timeout is not forcibly terminated.
- A second package cannot start while the first remains unresolved.
- Retrying cannot create overlapping installations.
- Reported final versions reflect verified observations.

### V-17 — WinGet verified-target binding

**Severity:** P2  
**Assessment:** Conditional risk  
**Release disposition:** Required before distribution

Evidence:
- src/Vergil.Infrastructure/Security/SecurityUpdateService.cs:126–150,325–351,433–464

The implementation verifies App Installer provenance but subsequently launches the mutable execution alias.

Publisher identification also relies partly on a certificate subject substring.

Required correction:
- Use a supported Windows mechanism that maintains verified package identity at execution.
- Strengthen publisher identity verification.
- Preserve standard-user execution and normal installer authorization requirements.

Acceptance requirements:
- Unexpected alias changes are rejected or safely reconciled.
- Invalid package identity prevents execution.
- Valid Microsoft App Installer configurations remain supported.

### V-18 — Contradictory antivirus classification

**Severity:** P2  
**Assessment:** Confirmed  
**Release disposition:** Required before distribution

Evidence:
- src/Vergil.Core/Security/DefenderStatus.cs:52–81
- src/Vergil.Infrastructure/Security/WindowsDefenderMonitor.cs:195–206
- src/Vergil.Elevated/ElevatedDefenderProvider.cs:86–95

Contradictory protection indicators may produce an Active Defender classification.

Product identification based on display-name substring matching is insufficiently reliable.

Required correction:
- Establish reliable product identity.
- Represent conflicting or unavailable protection information explicitly.
- Block Defender actions whenever authorization cannot be established.

Acceptance requirements:
- Defender-only configuration.
- Active third-party antivirus.
- Passive Defender configuration.
- Contradictory protection indicators.
- Ambiguous product identity.

VERGIL must never modify antivirus policies or enable protection automatically.

### V-27 — Personal-document cleanup exclusion

**Severity:** P2  
**Assessment:** Confirmed  
**Release disposition:** Required before distribution

Evidence:
- docs/SAFETY_GUARDRAILS.md:44–54
- src/Vergil.Infrastructure/Maintenance/SafeTempCleanupEngine.cs:29–60,174–185,427–449,560–572

The extension denylist does not sufficiently enforce the documented personal-document exclusion.

Only a limited subset of cleanup candidates is presented in the preview.

Required correction:
- Establish restrictive eligibility criteria and approved cleanup locations.
- Prefer explicitly eligible file classes over broad exclusion rules.
- Make the complete candidate set reviewable.
- Preserve existing handle-based identity validation.
- Document the limits of file-type-based classification.

Acceptance requirements:
- Personal documents in approved temporary directories remain protected.
- Unknown or ambiguous file types are handled conservatively.
- Changed candidates are rejected.
- Reparse points, hard links, active files, and locked files remain excluded.
- Only authorized candidates are removed.

## 7. Group C — Telemetry & Diagnostic Correctness

### V-11 — NVMe health evidence lost in transit

**Severity:** P1  
**Assessment:** Confirmed and extended  
**Release disposition:** Blocking

Evidence:
- src/Vergil.Elevated/AdvancedSensorProvider.cs:196–225,269–295
- src/Vergil.Core/Privilege/PrivilegedContracts.cs:162–169
- src/Vergil.Infrastructure/Hardware/StorageMonitor.cs:284–309
- src/Vergil.Infrastructure/Diagnostics/DiagnosticsService.cs:904–949
- tests/Vergil.Tests/PrivilegeAndDefenderTests.cs:362–390

CriticalWarning and AvailableSpare are not preserved throughout the telemetry pipeline. MediaErrors is represented as ReadErrorsTotal.

Additional assessment:
- PercentageUsed values exceeding 100 are incorrectly rejected.
- The controller-reported AvailableSpareThreshold is not preserved.
- An existing parser test reinforces the incorrect upper-limit assumption.

Microsoft documents that PercentageUsed may legitimately exceed 100 and represents an endurance estimate rather than proof of device failure.

Required correction:
- Preserve typed NVMe health fields across acquisition, IPC, monitoring, diagnostics, notifications, and persistence.
- Preserve controller-reported spare thresholds.
- Retain correct PercentageUsed semantics.
- Distinguish partial coverage from fully evaluated supported health indicators.
- Do not equate endurance consumption alone with confirmed device failure.

Acceptance requirements:
- Nonzero CriticalWarning.
- Nonzero MediaErrors.
- Available spare below the reported threshold.
- PercentageUsed values of 100, 120, and 255.
- Partial or unavailable health data.
- Correct final diagnostic result and persisted evidence.

### V-19 — Incorrect GPU identity attribution

**Severity:** P2  
**Assessment:** Confirmed  
**Release disposition:** Required before distribution

Evidence:
- src/Vergil.Infrastructure/Hardware/GpuMonitor.cs:343–363
- src/Vergil.Infrastructure/Hardware/WindowsHardwareTelemetryProvider.cs:146–166
- src/Vergil.Core/Persistence/TelemetryPersistenceExtractor.cs:31–53
- src/Vergil.Infrastructure/Persistence/SqlitePersistenceStore.cs:798–815
- src/vergil-ui/src/components/hardware/GpuHardwareView.tsx:210–224

GPU matching and historical aggregation rely on names, vendors, or adapter roles that do not uniquely identify every physical adapter.

Required correction:
- Carry verified adapter identity through collection, IPC, storage, and rendering.
- Keep per-adapter histories independent.
- Reject ambiguous associations.
- Preserve ambiguous legacy data without falsely assigning it to individual devices.

Acceptance requirements:
- Hybrid integrated/dedicated GPU configuration.
- Two GPUs of the same vendor and role.
- Identically named adapters.
- Device replacement or enumeration-order changes.
- Safe handling of legacy history.

### V-20 — Unsupported battery measurement units

**Severity:** P2  
**Assessment:** Confirmed  
**Release disposition:** Required before distribution

Evidence:
- src/Vergil.Infrastructure/Hardware/NativeMethods.cs:108–123
- src/Vergil.Infrastructure/Hardware/BatteryMonitor.cs:119–145,239–244,317–375

Battery capability flags are not sufficiently considered before interpreting capacity and rate as physical units.

Detailed readings from a single battery can also be combined with system-wide measurements.

Required correction:
- Honor BATTERY_CAPACITY_RELATIVE.
- Display absolute units only when supported.
- Calculate ratios from compatible measurements.
- Preserve device identity or explicitly limit multi-battery support.

Acceptance requirements:
- Absolute-capacity battery.
- Relative-capacity battery.
- Missing capacity information.
- Multiple batteries.
- No battery present.

### V-21 — Desired fan speed represented as measured RPM

**Severity:** P2  
**Assessment:** Confirmed  
**Release disposition:** Required before distribution

Evidence:
- src/Vergil.Elevated/AdvancedSensorProvider.cs:123–135
- src/Vergil.Infrastructure/Hardware/CoolingMonitor.cs:20–36

Win32_Fan.DesiredSpeed represents a requested speed, not an actual tachometer measurement.

Required correction:
- Remove desired-speed values from measured RPM telemetry.
- Retain only verified measured fan speeds.
- Represent unsupported measurements as unavailable.
- Introduce no additional drivers.

Acceptance requirements:
- Desired speed available without measured speed.
- Actual tachometer reading available.
- Unsupported cooling hardware.
- Correct adaptive interface visibility.

### V-22 — Missing evidence classified as a passing diagnostic

**Severity:** P2  
**Assessment:** Confirmed  
**Release disposition:** Required before distribution

Evidence:
- src/Vergil.Infrastructure/Diagnostics/DiagnosticsService.cs:533–542,593–625,1131–1169

Failed registry reads and unavailable battery wear measurements can produce a Passed result.

Required correction:
- Track observation coverage independently of detected findings.
- Return Inconclusive when required evidence is unavailable.
- Preserve actual warnings even when other observations are incomplete.

Acceptance requirements:
- Inaccessible registry indicators.
- Partially available restart information.
- Present battery with unavailable health data.
- Complete healthy observations.
- Confirmed abnormal observations.

### V-23 — Incorrect localized SFC classification

**Severity:** P2  
**Assessment:** Confirmed  
**Release disposition:** Required before distribution

Evidence:
- src/Vergil.Core/Diagnostics/DiagnosticOutputClassifier.cs:33–85
- tests/Vergil.Tests/DiagnosticsTests.cs:136–159

The German clean-result phrase contains the substring used to identify detected violations.

Required correction:
- Eliminate overlapping clean and positive match conditions.
- Define explicit failure and ambiguity handling.
- Preserve conservative classification for unknown outputs.

Acceptance requirements:
- Recognized German clean output.
- Recognized German violation output.
- Existing supported languages.
- Conflicting output.
- Unknown localized output.
- Nonzero exit codes.

### V-25 — Stale or mismatched historical data

**Severity:** P2  
**Assessment:** Confirmed  
**Release disposition:** Required before distribution

Evidence:
- src/vergil-ui/src/App.tsx:203–216,380–388
- src/Vergil.Infrastructure/Persistence/SqlitePersistenceStore.cs:974–994
- src/Vergil.Core/Telemetry/TelemetryHistory.cs:393–407

Failed and out-of-order history requests can display unrelated historical ranges. Persisted Current values may represent an earlier valid observation instead of the latest sampling state.

Required correction:
- Correlate history responses with the active request.
- Distinguish failed, empty, and unavailable ranges.
- Preserve measurement timestamps and freshness.
- Distinguish current values from last-known valid values.

Acceptance requirements:
- Failed history request.
- Out-of-order responses.
- Rapid range switching.
- Missing latest sample.
- Historical data retained without representing it as current.

### V-28 — Hardware-independent thermal severity

**Severity:** P2  
**Assessment:** Confirmed requirements inconsistency  
**Release disposition:** Required before distribution

Evidence:
- docs/SAFETY_GUARDRAILS.md:37–39
- src/Vergil.Core/Settings/SettingsContracts.cs:60–68
- src/Vergil.Infrastructure/Notifications/NotificationService.cs:351–391

A configurable temperature threshold plus a fixed offset determines Critical severity without establishing a device-specific safety limit.

Required correction:
- Preserve configurable temperature notifications.
- Distinguish personal threshold violations from verified hardware-critical conditions.
- Do not present generic thresholds as universal physical safety limits.

Acceptance requirements:
- User-defined threshold exceeded.
- Identical temperatures on devices with different operating limits.
- Unknown hardware limits.
- Verified device-reported critical thermal condition.
- Existing cooldown and hysteresis behavior preserved.

## 8. Group D — Persistence & Reliability

### V-12 — Persistence queue integrity

**Severity:** P1  
**Assessment:** Confirmed  
**Release disposition:** Blocking

Evidence:
- src/Vergil.Infrastructure/Persistence/SqlitePersistenceStore.cs:63–68,435–484,1090–1101,1534–1599
- src/Vergil.Desktop/Services/WebViewHostSecurity.cs:610–617

The DropOldest queue can silently discard operational records and synchronization markers.

Independent clear operations can race with pending writes.

Required correction:
- Prevent silent eviction of operational results and synchronization requests.
- Make telemetry loss observable.
- Serialize clear operations with relevant pending writes.
- Synchronize persisted and in-memory history.
- Report persistence failures explicitly.

Acceptance requirements:
- Saturated queue.
- Stalled writer.
- Flush during saturation.
- Clear with pending writes.
- Database unavailable or temporarily locked.
- Application shutdown with outstanding records.

### V-24 — Slow work on the WPF dispatcher

**Severity:** P2  
**Assessment:** Confirmed  
**Release disposition:** Required before distribution

Evidence:
- src/Vergil.Desktop/MainWindow.xaml.cs:387–419
- src/Vergil.Desktop/Services/WebViewHostSecurity.cs:301–324,402–416,808–836

Background dispatch is selected by raw JSON substring matching. Several potentially slow operations remain synchronous on the UI thread.

Required correction:
- Validate and deserialize requests before selecting execution context.
- Move appropriate slow operations off the dispatcher.
- Keep native dialogs and UI updates on their required thread.
- Preserve synchronization and lifecycle guarantees.

Acceptance requirements:
- Delayed database provider.
- Delayed filesystem preview.
- Delayed Defender provider.
- Unrelated request fields containing action names.
- Responsive UI during supported operations.

### V-26 — False-success activity export

**Severity:** P2  
**Assessment:** Confirmed  
**Release disposition:** Required before distribution

Evidence:
- src/Vergil.Infrastructure/Persistence/SqlitePersistenceStore.cs:1056–1086
- src/Vergil.Desktop/Services/WebViewHostSecurity.cs:503–533

Database query failures are represented as empty results. Export can subsequently report success.

Row limits may truncate reports without explicit disclosure.

Required correction:
- Return structured query status and truncation metadata.
- Distinguish empty results from query failures.
- Preserve existing destination files when export fails.
- Report actual exported record counts.

Acceptance requirements:
- Successful nonempty export.
- Successful empty export.
- Failed database query.
- More than 10,000 matching records.
- Failed destination write.
- Existing export preserved after failure.

### V-29 — Startup registration and settings consistency

**Severity:** P2  
**Assessment:** Confirmed and extended  
**Release disposition:** Required before distribution

Evidence:
- src/Vergil.Desktop/Services/WebViewHostSecurity.cs:1100–1139
- src/Vergil.Infrastructure/Settings/WindowsStartupRegistrar.cs:153–205

Registry modification precedes settings persistence. A settings save failure can leave inconsistent startup configuration.

Additional assessment: both deletion and creation can affect an unrelated same-name registration.

Required correction:
- Verify existing startup entry ownership before modification.
- Introduce safe compensation or explicit reconciliation after partial failure.
- Reconcile actual Windows registration with stored settings.
- Never overwrite unrelated registration entries.

Acceptance requirements:
- Failed settings save after registry modification.
- Failed registry update.
- Unrelated same-name startup entry.
- Existing VERGIL registration.
- Startup reconciliation after restart.

## 9. Group E — Deployment & Release

### V-01 — Unverified release provenance

**Severity:** P1  
**Assessment:** Partially independently confirmed  
**Release disposition:** Blocking

Evidence:
- scripts/package-alpha-release.ps1:23–69
- Vergil.slnx:2–9
- src/Vergil.Desktop/Vergil.Desktop.csproj:39–43
- Original Codex archive metadata observations

The packager accepts an existing native launcher binary without establishing its source revision.

Codex additionally identified managed assembly revision stamps that differ from the audited commit.

The exact binary discrepancy was not independently rechecked because the local archive was unavailable through GitHub.

Required correction:
- Build all release components from one clean, identified revision.
- Record relevant toolchain and dependency versions.
- Prevent stale frontend, managed, and native artifacts from entering the package.
- Verify release provenance and complete archive integrity.

Acceptance requirements:
- Dirty or unverified build inputs rejected.
- Stale native launcher rejected.
- All release components built from recorded inputs.
- Release manifest and archive verified.
- Release candidate uniquely identified by commit and SHA-256 hash.

### V-08 — Unverified ownership of installed content

**Severity:** P1  
**Assessment:** Confirmed and extended  
**Release disposition:** Blocking

Evidence:
- scripts/Install-Vergil.ps1:571–576,650–685
- scripts/Uninstall-Vergil.ps1:393–413

Filesystem security checks do not establish application ownership of every file within the installation directory.

Additional assessment: the installer can overwrite an unrelated same-name Start Menu shortcut.

Required correction:
- Establish persistent installation identity and inventory.
- Preserve or refuse unexpected content.
- Verify shortcut ownership before modification.
- Define safe handling of legacy installations without sufficient identity information.

Acceptance requirements:
- Unrelated protected directory.
- Valid installation containing extra files.
- Missing or invalid installation inventory.
- Unrelated same-name shortcut.
- Valid upgrade and uninstall.

### V-09 — Incomplete installation recovery

**Severity:** P1  
**Assessment:** Confirmed  
**Release disposition:** Blocking

Evidence:
- scripts/Install-Vergil.ps1:579–585,650–715
- scripts/Uninstall-Vergil.ps1:378–413

Directory replacement involves separate rename operations without durable recovery state or a shared transaction lock.

Rollback success may be reported without verified restoration.

Required correction:
- Serialize installation and removal operations.
- Establish durable transaction phase tracking.
- Preserve a verified previous installation until the replacement is committed.
- Verify actual restoration before reporting rollback success.
- Separate committed installation state from backup cleanup failures.

Acceptance requirements:
- Interruption after each transaction phase.
- Concurrent install and uninstall.
- Locked files.
- Failed directory replacement.
- Failed backup cleanup.
- Recovery after process termination or restart.

### V-16 — Unsafe packaging destination construction

**Severity:** P2  
**Assessment:** Confirmed  
**Release disposition:** Required before using the release packager

Evidence:
- scripts/package-alpha-release.ps1:7–37

An unconstrained version parameter is interpolated into paths used for destructive cleanup.

Required correction:
- Validate the release version against a defined grammar or fixed authoritative source.
- Validate canonical output containment.
- Reject unsafe filesystem ancestors before removal.
- Restrict packaging cleanup to verified generated artifacts.

Acceptance requirements:
- Malformed version rejected.
- Unexpected output root rejected.
- Redirected or reparse-point ancestor rejected.
- Existing unrelated files preserved.

### V-30 — Documentation and release interface mismatch

**Severity:** P3  
**Assessment:** Confirmed and extended  
**Release disposition:** Required before publication of release instructions

Evidence:
- README.md:155–193
- scripts/Install-Vergil.ps1:606–611,732–735
- scripts/Uninstall-Vergil.ps1:14–15,470–475
- src/vergil-ui/package.json
- src/vergil-ui/package-lock.json

The documentation describes outdated installation paths, process behavior, and uninstall parameters.

Additional inconsistencies include incomplete network activity disclosure, frontend version metadata, and manual startup-removal instructions without ownership validation.

Required correction:
- Align documentation with the final implementation.
- Distinguish local-first architecture from absence of all network traffic.
- Document actual data preservation and clearing behavior.
- Provide safe installation and removal instructions.
- Align release version metadata.
- Clearly disclose unsigned release limitations.

Acceptance requirements:
- Documented paths and parameters match implementation.
- Network activity descriptions reflect supported Windows operations.
- No unsupported safety or security claims.
- Release instructions reviewed against the final package.

### V-31 — Localization and modal accessibility

**Severity:** P3  
**Assessment:** Confirmed in markup  
**Release disposition:** Correct during final consolidation

Evidence:
- src/vergil-ui/index.html:2
- src/vergil-ui/src/i18n/I18nContext.tsx:41–71
- src/vergil-ui/src/pages/SettingsPage.tsx:1012–1064

The document language does not follow the selected application language.

Confirmation dialogs lack explicit accessible-name associations.

Required correction:
- Synchronize document language with application language.
- Associate dialog titles and descriptions.
- Implement appropriate keyboard focus and restoration behavior.

Acceptance requirements:
- English and Italian document language.
- Accessible dialog names.
- Keyboard-only confirmation and cancellation.
- Correct focus entry, trapping, and restoration.
- Verification in the packaged WebView.

## 10. Consolidated assessment register

| ID | Severity | Group | Assessment |
|---|---|---|---|
| V-01 | P1 | E | Partial confirmation |
| V-02 | P1 | A | Confirmed |
| V-03 | P1 | A | Confirmed |
| V-04 | P1 | A | Confirmed |
| V-05 | P1 | A | Confirmed |
| V-06 | P1 | A | Conditional risk |
| V-07 | P1 | B | Confirmed |
| V-08 | P1 | E | Confirmed and extended |
| V-09 | P1 | E | Confirmed |
| V-10 | P1 | B | Confirmed |
| V-11 | P1 | C | Confirmed and extended |
| V-12 | P1 | D | Confirmed |
| V-13 | P2 | A | Confirmed |
| V-14 | P2 | A | Confirmed |
| V-15 | P2 | A | Confirmed |
| V-16 | P2 | E | Confirmed |
| V-17 | P2 | B | Conditional risk |
| V-18 | P2 | B | Confirmed |
| V-19 | P2 | C | Confirmed |
| V-20 | P2 | C | Confirmed |
| V-21 | P2 | C | Confirmed |
| V-22 | P2 | C | Confirmed |
| V-23 | P2 | C | Confirmed |
| V-24 | P2 | D | Confirmed |
| V-25 | P2 | C | Confirmed |
| V-26 | P2 | D | Confirmed |
| V-27 | P2 | B | Confirmed |
| V-28 | P2 | C | Confirmed requirements inconsistency |
| V-29 | P2 | D | Confirmed and extended |
| V-30 | P3 | E | Confirmed and extended |
| V-31 | P3 | E | Confirmed |

All findings remain open pending implementation and verification.

## 11. Architectural decisions

The assessment does not establish a need for a complete application rewrite.

The following architectural choices should be preserved:

- Local-first application architecture.
- Standard-user desktop execution.
- Dedicated native C++ elevation launcher.
- Isolated administrative worker.
- Strictly allowlisted IPC operations.
- Fixed Windows maintenance command templates.
- Handle-based temporary-file deletion.
- Explicit authorization for system-modifying operations.
- SQLite local persistence.
- Adaptive representation of unsupported hardware.
- No bundled or automatically installed kernel drivers.
- No hardware tuning or automatic corrective actions.
- No automatic reboot or forced termination of active servicing.
- English and Italian localization.

Remediation must address demonstrated defects without introducing unrelated functionality.

## 12. Regression and verification policy

Every correction must include reproducible evidence.

New regression tests must be version-controlled within the repository.

Temporary scripts and agent-reported assertion counts alone are insufficient.

Tests must distinguish:

- Passed.
- Failed.
- Skipped.
- Not executed.
- Unsupported environment.

Mocked tests must not be presented as evidence of actual Windows integration behavior.

Destructive and privileged integration tests must use controlled fixtures, disposable environments, or appropriate virtual-machine snapshots.

Each remediation group requires:

1. Defined finding scope.
2. Implementation specification.
3. Targeted regression tests.
4. Source review.
5. Dedicated Git commit.
6. Independent verification.
7. Explicit acceptance or documented residual limitations.

A finding cannot be marked closed solely because the implementation agent reports completion.

## 13. Technical reference documentation

- Microsoft Learn — NVME_HEALTH_INFO_LOG:
  https://learn.microsoft.com/en-us/windows/win32/api/nvme/ns-nvme-nvme_health_info_log

- Microsoft Learn — BATTERY_INFORMATION:
  https://learn.microsoft.com/en-us/windows/win32/power/battery-information-str

- Microsoft Learn — BATTERY_STATUS:
  https://learn.microsoft.com/en-us/windows/win32/power/battery-status-str

- Microsoft Learn — Win32_Fan:
  https://learn.microsoft.com/en-us/windows/win32/cimwin32prov/win32-fan

## 14. Final assessment decision

**NO-GO FOR DISTRIBUTION**

The secondary source-level assessment supports the original independent audit recommendation.

The current release candidate must not be treated as approved for installation or public distribution.

The project remains suitable for continued isolated development and educational demonstration, subject to clear disclosure of its current validation status.

A new release decision requires:

- Resolution or explicit withholding of all blocking functionality.
- Completion of the approved remediation plan.
- Reproducible regression evidence.
- Independent verification of the corrected implementation.
- Controlled Windows acceptance testing.
- A newly generated and traceable release artifact.
- Explicit approval from the project owner.

The next project document is:

docs/audits/001_remediation_plan.md

No remediation implementation is authorized by this assessment document alone.
