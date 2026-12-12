# Task 013G documentation consistency and organization review

## A. Baseline

Branch `main` tracked `origin/main`. Starting and final HEAD were `cd4d667c72d523b173c233a55de7b5ad25e6a258`. The initial status contained only the untracked [013G prompt](../prompts/codex/013G_documentation_consistency_alignment.md).

Commit `12e8edf` consolidated 013F and R1. All eight final blob IDs in the archived R1 diff match that commit, including both deployment scripts, the packager and the recovery fixture. Commit `6d95fd2` preserved the prompts. The starting HEAD preserved review and design materials. The final tree has four modified tracked documents and seven untracked documents, including the original prompt. Section E enumerates them. No staged changes, commit or push.

## B. Coverage

The starting inventory contained 165 tracked files in scope, plus the 013G prompt. The distinction between current reference and historical evidence is documented in the [index](../README.md).

| Starting collection | Count | Review treatment |
| --- | ---: | --- |
| Root README and third-party notices | 2 | Current public introduction and packaging input |
| Architecture, requirements, project vision, safety guardrails, AI workflow | 5 | Architecture mixed implementation claims with dated verification. The other four retain original planning, policy and workflow context. |
| Audit, findings assessment and remediation plan | 3 | Historical finding IDs, evidence and original release decision |
| Narrative product and hardware reviews | 2 | Historical decisions, measurements and execution reports |
| Root `Vergil Review/` | 29 | 011 and 013 source diffs for review, including follow-ups |
| `docs/prompts/` | 66 | One archive index, 13 Stitch prompts, 35 Antigravity prompts and 17 tracked Codex prompts. The 013G prompt was additional. |
| `docs/design/`, `stitch/`, `docs/screenshots/` | 58 | Three design documents, two sets of 24 export files, seven earlier application screenshots |

Production inspection was limited to the contracts, service and host paths, build definitions, scripts and fixture assertions relevant to the claims below. Existing restore metadata and local SDK license text informed the dependency check. Generated release artifacts, owner-local materials outside the tracked inventory, live services and external accounts were outside scope. Separate 012 execution reports or a cumulative 013F-R1 run transcript were not present in the tracked collections. Findings assigned by the corrective prompts remain traceable without reconstructing missing reports.

## C. Consistency findings

Each result below is a static documentation verification against the stated evidence. Multiple symptoms are grouped where they have the same correction.

| ID and category | Affected document and discrepancy | Evidence, correction and verification |
| --- | --- | --- |
| G-01 · DOC-CONTRADICTION | README storage and architecture baseline gave schema v7 and v5 respectively. | The SQLite store declares v8 and migrates deletion metric availability. README and Operations now describe v8 and the v7 upgrade. Confirmed both the constant and migration SQL. [Store](../../src/Vergil.Infrastructure/Persistence/SqlitePersistenceStore.cs) |
| G-02 · DOC-OBSOLETE | Architecture responsibilities still described unbuilt subsystems. Original requirements and vision described an earlier Windows 10/11 planning target. | The metadata provider marks all seven sections available. The distribution targets Windows 11 x64. Replaced the current architecture and labeled the dated plans in navigation. Checked the seven entries, release notes template and platform target. [Metadata](../../src/Vergil.Infrastructure/FoundationMetadataProvider.cs) · [Packager](../../scripts/package-alpha-release.ps1) |
| G-03 · DOC-OMISSION | README and architecture privilege diagrams omitted the effective-token guard, scoped mutations and authenticated responses. | Current Architecture covers startup checks, native consent, authenticated pipe endpoints and request/response proofs, plus one mutation per authorized scope. Checked the entry point, transport and dispatcher. [Guard](../../src/Vergil.Desktop/Services/DesktopElevationGuard.cs) · [Transport](../../src/Vergil.Infrastructure/Privilege/ElevatedPipeTransport.cs) · [Dispatcher](../../src/Vergil.Elevated/PrivilegedRequestDispatcher.cs) |
| G-04 · DOC-OMISSION | README Maintenance omitted direct Recycle Bin emptying. Its temporary cleanup description omitted the single verified root and selected-file limit. | Operations describes native Shell confirmation and post-state checks, plus bounded temp preview, selection, handle revalidation and skips. Confirmed the Shell result branches and cleanup root and cap. [Recycle Bin](../../src/Vergil.Infrastructure/Maintenance/WindowsRecycleBinProvider.cs) · [Temporary cleanup](../../src/Vergil.Infrastructure/Maintenance/SafeTempCleanupEngine.cs) |
| G-05 · DOC-AMBIGUITY | README Security & Updates did not explain how Defender can proceed after access denial, or how uncertain WinGet dispatch affects retries. | Operations documents the standard attempt, scoped elevated WMI fallback, separate standard-user WinGet path and durable reconciliation. Checked both dispatch paths and the indeterminate state. [Security and updates](../../src/Vergil.Infrastructure/Security/SecurityUpdateService.cs) · [Defender provider](../../src/Vergil.Elevated/ElevatedDefenderProvider.cs) |
| G-06 · DOC-OMISSION | README Hardware, Diagnostics and charts lacked the distinction between historical GPU role and verified device identity, unit-compatible battery evidence and qualified SFC outcomes. | Operations explains those distinctions, the six metric states, partial SMART coverage and hardware-dependent limits. Confirmed range-specific identity selection, battery units, availability enum and SFC classifier. [History selection](../../src/vergil-ui/src/utils/historyRequestController.ts) · [Battery monitor](../../src/Vergil.Infrastructure/Hardware/BatteryMonitor.cs) · [SFC evidence](../../src/Vergil.Core/Diagnostics/SfcEvidence.cs) |
| G-07 · DOC-AMBIGUITY | README Local Data grouped history, export and clearing in a way that implied all tables shared the same controls. Architecture described graceful exit without explaining pending work. | Operations identifies exactly which records each clear affects, export truncation reporting, retention, startup read uncertainty and the distinction between tray close, coordinated exit and durable handoff. Checked DELETE targets, host export handling and window close path. [Store](../../src/Vergil.Infrastructure/Persistence/SqlitePersistenceStore.cs) · [Host actions](../../src/Vergil.Desktop/Services/WebViewHostSecurity.cs) · [Window](../../src/Vergil.Desktop/MainWindow.xaml.cs) |
| G-08 · DOC-OMISSION | README Build listed Visual Studio editions without specifying the separate native target, v143 and Windows SDK requirements. The frontend test example covered only a subset of files. | Build guide distinguishes managed solution and native project, shows the actual targets, explains npm restoration and identifies the separate test families. Checked solution membership, native Release configuration, desktop frontend targets and script names. [Solution](../../Vergil.slnx) · [Native project](../../src/Vergil.Launcher/Vergil.Launcher.vcxproj) · [Desktop project](../../src/Vergil.Desktop/Vergil.Desktop.csproj) |
| G-09 · DOC-REFERENCE | Architecture packaging section put deployment scripts under a package `scripts/` directory. | The guide distinguishes checkout and extracted-package paths and records the flattened installed layout. Checked support-file staging, package validation and installed script location. [Packager](../../scripts/package-alpha-release.ps1) · [Installer](../../scripts/Install-Vergil.ps1) |
| G-10 · DOC-OMISSION | README deployment did not explain candidate identity checks, interrupted shortcut writes, resumable packaging cleanup, or recovery refusal on conflicting evidence. | Build guide documents verified inventory, journal, recovery-only invocation, prefix validation, cleanup receipt and uninstall ownership checks. Checked both recovery entry points and the separate packaging receipt. [Installer](../../scripts/Install-Vergil.ps1) · [Uninstaller](../../scripts/Uninstall-Vergil.ps1) · [Packager](../../scripts/package-alpha-release.ps1) |
| G-11 · DOC-UNSUPPORTED | Architecture described reproducible packaging as complete and presented Task 010 test counts under a current architecture heading. README did not identify Task 014 as the release gate. | Preserved the original measurements verbatim in the snapshot. Release Status ties reported passes to their own revisions, tracks 011–013 corrections and names the environment-limited and live cases separately. Checked against the audit, 011E-R2 baseline, 013F-R1 prompt and Git ancestry. [Release evidence](../RELEASE_STATUS.md) |
| G-12 · DOC-UNSUPPORTED | Notices §2 identified a specific Visual Studio release as the compiler used. The public introduction linked dependency licenses without stating the project's own license status. | The project selects v143 and Release /MT. Local prior-build state identifies VC tools 14.44.35207, which does not establish a future candidate's edition or eligibility. Updated sections 1–2 and the README. Confirmed no tracked project license and preserved the license and attribution block. [Native project](../../src/Vergil.Launcher/Vergil.Launcher.vcxproj) · [Notices](../../THIRD_PARTY_NOTICES.md) |
| G-13 · DOC-ORGANIZATION | Root README duplicated technical material. Its navigation and the early prompt index did not distinguish current references, the full task series, two review collections and both design trees. | Added navigation organized by reader need, linked both historical collections and made the early prompt table's coverage explicit. Verified local reference targets and the historical snapshot's original relative review link. [Index](../README.md) · [Prompt archive](../prompts/README.md) |
| G-14 · DOC-REFERENCE | The historical organized dashboard v01 HTML references the same absent local logo placeholder twice. | Preserved the export and documented the limitation in the index, with a working link to the original screenshot. Confirmed both references existed at starting HEAD and the target was absent there. The image dependency in the historical HTML remains unresolved. [Export](../design/dashboard/v01/code.html) · [Screenshot](../design/dashboard/v01/screen.png) |

## D. Structure and path decisions

Previously the README served as introduction, operating manual and release guide. The flat `docs/` directory mixed dated plans and architecture with historical subdirectories. The final structure keeps current architecture, operations, build/deployment and release status beside the documentation index. A reader can reach the original plans, reports and assets through its historical section.

**Complete move list:** `docs/ARCHITECTURE.md` → `docs/ARCHITECTURE-task-010.md`. A new current reference occupies the original architecture path so existing links still resolve. Keeping the snapshot in the same directory preserves its own relative links. The destination was absent before the move.

The root README and notices stay at their tested and packaged locations. The original task filenames, audit directory, narrative reviews and screenshots stay in place. Historical prompts name `Vergil Review/`; the index connects its diffs to the narrative reviews. The frontend stylesheet refers to `docs/design/DESIGN_SYSTEM.md`. The dashboard v01 HTML differs between the two export trees, so deleting either as a duplicate would lose evidence. Both trees are indexed. There is no remaining required relocation.

## E. Final documentation changes

| File | Change and purpose |
| --- | --- |
| [README](../../README.md) | Modified. Public introduction, supported platform and operations, schema transition, network disclosure, unsigned status, gate and navigation. |
| [Third-party notices](../../THIRD_PARTY_NOTICES.md) | Modified. Clarified project license status and actual-toolchain eligibility. |
| [Architecture](../ARCHITECTURE.md) | Replaced at the established path with current component responsibilities and security boundaries. |
| [Prompt index](../prompts/README.md) | Modified navigation only. Original tables and conventions retained. |
| [Task 010 snapshot](../ARCHITECTURE-task-010.md) | Untracked destination of the sole organizational move. Original contents preserved. |
| [Documentation index](../README.md) | New. Current references and historical entry points. |
| [Operations](../OPERATIONS.md) | New. Authoritative guide to functionality, evidence limits, local data and lifecycle. |
| [Build and deployment](../BUILD_AND_DEPLOYMENT.md) | New. Commands, requirements, distribution layout and recovery. |
| [Release status](../RELEASE_STATUS.md) | New. Historical verification, consolidated corrections and acceptance gate. |
| [013G report](013G_documentation_review.md) | New. Review findings, disposition and static verification. |
| [013G prompt](../prompts/codex/013G_documentation_consistency_alignment.md) | Already untracked at start. Preserved at the established location. |

## F. Historical preservation

The Task 010 snapshot matches the starting architecture Git blob `529439e0a3e38df36230553197a6cb7a99d709b6`. The audits, findings, plans, review patches, prior prompts and design evidence retain their baseline contents. No binary asset moved. The pre-existing 013G prompt's SHA-256 remained `d35d9105eb2514549bcda07ac8f513cd883d7efbca3addfcce16091895bcc66c`. Historical review outcomes and task instructions were left intact.

## G. Reference and integrity checks

Checked local Markdown navigation, relative targets, image references, paths in the current guides, build project membership, scripted package layout, script parameters and source references. The index reaches the moved snapshot, its linked review, both design trees and both review collections. No unresolved internal Markdown target was identified. The only unresolved local image target was the historical HTML placeholder in G-14. Old prompts still refer to the layout and line numbers of their time. External websites and live tool invocations were outside these checks.

The changed paths are documentation only. No source, configuration, dependency, test or release artifact was changed. The required root README and notices remain in place. `git diff --check` and the supplementary whitespace check on new Markdown passed. No build, test suite, packaging, installation or deployment ran.

**Owner observation.** The V-30.2 deployment fixture still expects README literals describing v7. The README accurately retains the v7 migration context, but the assertion cannot establish the current schema. The SQLite implementation is authoritative. [Fixture](../../tests/PowerShell/DeploymentReleaseIntegrity011E.Tests.ps1) · [Migration](../../src/Vergil.Infrastructure/Persistence/SqlitePersistenceStore.cs)

## H. Privacy, attribution and licensing

The text scan covered tracked documentation, review diffs and prototype HTML. It screened for common credential and key formats, email addresses, profile paths, account SIDs and network or machine identifiers. SID, path and example email hits in review patches appeared in fixture code. Screenshot inspection covered the seven shell captures and eight distinct design images. OCR was unavailable in the inspection environment, so visual review does not certify every small label.

The [historical hardware validation](002_hardware_engine_validation.md), [Task 004B prompt](../prompts/antigravity/004b_hardware_audit.md) and [Task 010 snapshot](../ARCHITECTURE-task-010.md) contain machine-specific hardware or runtime observations. These serve as dated verification context. The original dashboard v01 HTML references externally hosted icon resources. Their continued availability and redistribution rights were not established here. No credential, actual account SID, personal email or confidential third-party content was confirmed. No history or asset was redacted.

The frontend lockfile agrees with the listed runtime package versions. The notice retains the WebView2 BSD text, MIT and ISC attributions, full SQLitePCLRaw Apache 2.0 text and font licenses. A project-wide license and the actual candidate's Visual C++ redistribution eligibility remain owner decisions. **Owner observation:** the English and Italian Settings About strings use a generic Microsoft license label for the WebView2 SDK, while the resolved SDK's license text and distributed notice contain the BSD terms. The application wording remains for owner evaluation. [Translations](../../src/vergil-ui/src/i18n/translations.ts) · [Notices](../../THIRD_PARTY_NOTICES.md)

## I. Remaining acceptance

Task 014 still requires the identified unsigned candidate, active endpoint protections, real filesystem and deployment recovery, UAC, representative hardware, maintenance, Defender/WinGet, persistence, shutdown and live EN/IT WebView2 accessibility evidence. The [release status](../RELEASE_STATUS.md) distinguishes those requirements from implemented corrections and recorded automated passes.

## J. Conclusion

The current documentation is ready for targeted review and owner-authorized consolidation. Global release status remains **NO-GO**. Task 014 has not begun.
