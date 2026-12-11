# Task 013E — Diagnostics & Presentation Remediation

## 1. Objective

Implement the five remaining diagnostics and presentation corrections identified during independent verification Task 012D.

Correct the underlying production defects while preserving the existing diagnostic, monitoring, notification, persistence, and presentation capabilities of VERGIL.

This is a bounded implementation task, not a new audit, architectural redesign, or feature-development initiative.

Global release status remains NO-GO.

## 2. Baseline

Expected branch:

main

Expected HEAD:

2164becc0534c5adb23757f8b0799a772689c53b

Previously consolidated remediation:

- Task 013A — Lifecycle & Persistence.
- Task 013B — Security & Privilege.
- Task 013C — Maintenance & Updates.
- Task 013C-R1 — Process exit observation race correction.
- Task 013D — Hardware Acquisition & Identity.
- Task 013D-R1 — Battery evidence verification and correction.

Verify the branch, HEAD, and working-tree status before implementation.

The following untracked directories are owner-managed and explicitly outside scope:

- Vergil Review/
- stitch/

Preserve their contents. Do not inspect, modify, stage, relocate, or delete them.

The current task prompt may also be untracked.

Preserve unrelated working-tree contents.

If unexpected tracked changes or a baseline mismatch exist, report the discrepancy rather than resetting or overwriting anything.

## 3. Authoritative evidence

Consult the original Task 012D independent verification report.

The report was previously recovered successfully from the earlier Codex session transcript during Task 013D.

The report was not required to be stored inside the repository.

Do not inspect the owner-managed excluded directories to locate it.

The assigned finding identifiers are:

- IV-012D-06.
- IV-012D-07.
- IV-012D-08.
- IV-012D-09.
- IV-012D-10.

Use the original findings, current production implementation, authoritative platform documentation, and installed Windows resources to establish the required corrections.

The defect descriptions below are implementation guidance and must be reconciled with the actual production code and original finding evidence.

Previously reported file locations and line numbers are investigative references, not immutable implementation requirements.

Do not reopen previously consolidated findings unless a direct dependency is necessary to complete an assigned correction.

## 4. Binding implementation requirements

Preserve the functional purpose of VERGIL.

The following are explicitly prohibited:

- Disabling existing diagnostic or monitoring functionality as a substitute for correcting defects.
- Replacing actionable operations with external shortcuts.
- Removing notifications to avoid correcting notification classification.
- Hiding graphs or historical measurements to avoid fixing their attribution.
- Deleting historical data as a substitute for correcting its interpretation.
- Inventing measurements, diagnostic outcomes, hardware identities, or precision.
- Treating unavailable, malformed, contradictory, or unsupported evidence as confirmed healthy or clear.
- Introducing disproportionate restrictions that unnecessarily reduce legitimate functionality.
- Weakening existing security, authorization, privacy, or persistence guarantees.
- Introducing unrelated architectural changes.
- Performing destructive database migrations.
- Modifying hardware configuration, firmware, Windows security settings, or production registry state.

Unavailable or inconclusive results are legitimate when supported by actual evidence limitations.

They must not be used as shortcuts to avoid implementing supported functionality.

When a genuine platform limitation prevents the requested behavior, report the limitation and a viable technical alternative.

Do not independently authorize a functional downgrade.

Use the smallest coherent production correction that resolves each finding across its affected data flow.

## 5. Checkpoint E1 — SFC Diagnostic Classification

Assigned finding:

IV-012D-06.

### Relevant production areas

- DiagnosticOutputClassifier.cs.
- MaintenanceOutputClassifier.cs.
- Directly affected diagnostic and maintenance tests.

### Defect

Authentic SFC output can contain an apparently successful integrity statement followed by a qualification indicating that complete integrity verification could not be established.

A clean-result prefix may incorrectly take precedence over a later disclaimer or incomplete-verification statement.

Localized SFC classification may also fail to recognize authentic Windows wording.

The original finding identified differences between actual Italian SFC resource text and existing synthetic fixtures, including integrity-violation and partial-repair messages.

### Required correction

Inspect the complete SFC classification paths used by diagnostics and maintenance.

Consult authentic Windows SFC message resources where available, including installed sfc.exe.mui files, and authoritative Microsoft documentation.

Establish the distinction between:

- Confirmed clean integrity verification.
- Confirmed corruption detected and successfully repaired.
- Corruption detected but only partially repaired.
- Corruption detected and not repaired.
- Incomplete or unconfirmed integrity verification.
- Execution failure.
- Unrecognized or unsupported localized output.

Ensure that contradictory or qualifying evidence takes appropriate precedence over apparently successful prefixes.

An output containing a clean-result statement must not receive an unconditional successful classification when the complete output explicitly undermines that conclusion.

Do not use exit status alone as proof that system integrity was verified.

Preserve supported successful and repaired outcomes when the evidence genuinely supports them.

Ensure that diagnostic and maintenance classifications remain consistent in their interpretation of the same evidence, while preserving their existing domain-specific outcome contracts.

Support authentic Italian output and preserve existing English and German coverage.

Do not introduce a general-purpose localization redesign.

### Required verification

Use controlled output fixtures.

Cover at minimum:

- Authentic English clean outcome.
- Clean-result prefix followed by an explicit integrity-verification disclaimer.
- Authentic Italian clean outcome.
- Authentic Italian corruption-detected and repaired outcome.
- Authentic Italian partial-repair outcome.
- Authentic Italian unrepaired-corruption outcome.
- Relevant German positive and negative controls.
- Contradictory output containing both positive and negative evidence.
- Unrecognized or incomplete output.
- Existing valid successful and repaired outcomes.
- Consistency between diagnostic and maintenance classification.

Document the origin of authentic message fixtures without including machine-specific sensitive information.

Do not invent localized Windows wording and present it as authentic.

Do not execute live SFC repair, DISM repair, or other system-modifying servicing operations.

## 6. Checkpoint E2 — Dashboard Historical Consistency

Assigned finding:

IV-012D-07.

### Relevant production areas

- DashboardPage.tsx.
- SqlitePersistenceStore.cs.
- historyRequestController.ts.
- Directly affected telemetry history contracts and tests.

### Defect

Dashboard GPU history may combine measurements originating from different hardware identities or historical provenance while presenting the name of the currently detected adapter.

The underlying historical points and calculated statistics may also represent different measurement populations.

The original finding identified role-level historical selection that could choose legacy or verified adapter values on a per-bucket basis while statistics were calculated using a different population.

Task 013D introduced explicit separation between verified adapter history and older unverified historical series.

Preserve that distinction.

### Required correction

Inspect the complete data flow from persisted history queries to dashboard graph labels, points, and statistics.

Establish explicit and consistent semantics for each displayed GPU history series.

A displayed historical series must represent either:

- A specifically identified and verified adapter.
- An explicitly identified role-level aggregate with defined population semantics.
- A separately identified legacy or unverified historical series.

Do not label role-level or legacy measurements as belonging to a specific current physical adapter unless that attribution is established.

Ensure that graph labels, displayed points, sample counts, minimum, average, maximum, and other associated range statistics refer to the same underlying selected measurement population.

Preserve existing statistical semantics, including sample weighting where applicable.

Do not calculate raw-sample statistics from bucket averages unless that is explicitly the established contract.

Do not silently substitute another adapter's measurements when the selected historical identity is unavailable.

Do not silently mix legacy and verified per-adapter measurements.

Do not display the name of a replacement GPU above measurements belonging to its predecessor.

Preserve legitimate role-level history where its aggregate semantics are explicitly represented.

Preserve valid per-adapter monitoring and historical access.

Preserve Task 013D's verified sensor keys, unverified historical provenance, and identity-conflict handling.

Do not perform destructive historical migrations.

Ensure selected-range statistics do not silently fall back to unrelated session statistics.

### Required verification

Use controlled historical telemetry and SQLite fixtures.

Cover:

- Adapter A replaced by adapter B.
- Both adapters belonging to the same GPU role.
- Historical measurements belonging only to the previous adapter.
- Legacy and verified measurements within the same selected range.
- Mixed historical buckets.
- Unequal numbers of samples per bucket.
- Multiple verified adapters of the same role.
- Missing selected-adapter history.
- Adapter disappearance and inventory reordering.
- Current-session versus persisted-range selection.
- Agreement between displayed series identity, points, and statistics.
- Preservation of valid historical rows after database reopen.

Use the previously established retention-compatible fixture strategy.

Do not introduce fixed historical timestamps that expire under the production retention policy.

Do not weaken the GPU identity regression assertions introduced during Task 013D.

## 7. Checkpoint E3 — Storage Alerts & Precision

Assigned findings:

- IV-012D-08.
- IV-012D-09.

### E3.1 — IV-012D-08: Storage thermal notifications

Relevant production areas:

- NotificationService.cs.
- DiagnosticsService.cs.
- Directly affected notification and diagnostic tests.

### Defect

Storage temperature notifications may be incorrectly suppressed by unrelated SMART health configuration.

Additionally, an NVMe controller temperature warning can remain unreported when a numeric temperature reading is unavailable.

The NVMe temperature critical-warning bit indicates a controller-reported temperature threshold condition and does not, by itself, establish whether the condition is excessive or insufficient temperature.

Existing diagnostics may incorrectly describe this evidence as necessarily indicating overheating.

### Required correction

Inspect the relationship between storage temperature notification policy, SMART health notification policy, numeric temperature measurements, and NVMe critical-warning evidence.

Ensure the existing storage thermal notification behavior remains available under its intended configuration.

Do not inadvertently disable storage temperature notifications solely because an unrelated SMART health notification setting is disabled.

Preserve intentional user-configured notification controls and documented policy semantics.

Allow a valid NVMe controller-reported temperature warning to remain actionable when no valid numeric temperature is available.

Do not invent a numeric temperature value.

Do not classify a bit-only temperature warning as confirmed overheating or under-temperature without directional evidence.

Use appropriately neutral wording when the controller warning does not establish direction.

When valid directional or numeric evidence exists, preserve the supported diagnostic and notification detail.

Maintain existing cooldown, hysteresis, deduplication, and notification suppression behavior where applicable.

Do not generate repeated notifications on every monitoring cycle.

Do not introduce automatic hardware control or thermal intervention.

### Required verification

Cover:

- Valid high storage temperature with the applicable thermal notification policy enabled.
- Thermal notification behavior when SMART health notifications are disabled.
- Thermal notification policy explicitly disabled, where supported.
- NVMe temperature-warning bit with unavailable numeric temperature.
- NVMe temperature-warning bit with valid temperature evidence.
- Direction-neutral diagnostic and notification wording for bit-only evidence.
- Healthy controller with no thermal warning.
- Unsupported or malformed temperature evidence.
- Cooldown and repeated observations.
- Hysteresis and recovery behavior.
- Preservation of unrelated SMART health notifications.

Use controlled telemetry and notification fixtures.

Do not modify actual storage hardware or system configuration.

### E3.2 — IV-012D-09: NVMe media-error precision preservation

Relevant production areas:

- AdvancedSensorProvider.cs.
- TelemetryPersistenceExtractor.cs.
- SqlitePersistenceStore.cs.
- Directly affected telemetry contracts, historical presentation, and tests.

### Defect

NVMe media-error counters can exceed the exact integer representation available in the existing floating-point measurement format.

The acquisition layer already identifies approximate values, but the precision qualifier may be lost during persistence or historical retrieval.

A historical representation may consequently present an approximate value as an exact integer.

### Required correction

Inspect the existing precision metadata produced by NVMe acquisition.

Preserve the approximation qualifier through the affected data flow:

Acquisition → domain telemetry → persistence extraction → SQLite storage → historical retrieval → affected presentation or export paths.

Use the existing metadata model wherever practical.

Do not claim to reconstruct an exact original integer from an already rounded floating-point representation.

Preserve the actual available numeric approximation and clearly retain its precision limitation.

When legacy rows lack precision metadata, do not retrospectively invent a guarantee of exactness.

If persistence changes are required, use a compatible, non-destructive schema evolution.

Preserve existing databases, retention behavior, and telemetry history.

Do not introduce a general arbitrary-precision telemetry architecture.

### Required verification

Cover:

- Small exactly representable media-error counter.
- Counter at the relevant binary floating-point exact-integer boundary.
- Counter of 2^53 + 1 originating from raw NVMe evidence.
- Correct approximation qualification.
- Persistence extraction.
- SQLite write, close, reopen, and readback.
- Existing historical rows without the new qualifier.
- Affected historical presentation or export behavior where applicable.
- Preservation of other telemetry measurements and retention behavior.

Construct the boundary fixture from an integer or raw binary representation that actually retains the original value before conversion.

Do not construct the source counter as an already rounded floating-point literal.

## 8. Checkpoint E4 — Pending Reboot Evidence

Assigned finding:

IV-012D-10.

### Relevant production areas

- DiagnosticsService.cs.
- Directly affected registry evidence readers and diagnostic tests.

### Defect

A malformed or unexpected registry value associated with pending file rename operations may be treated as equivalent to an absent value.

This can produce an incorrectly clear pending-reboot assessment.

### Required correction

Inspect the complete pending-reboot evidence collection and classification path.

Distinguish:

- Confirmed absent registry value.
- Valid empty REG_MULTI_SZ value.
- Valid populated REG_MULTI_SZ value.
- Present value with an unexpected registry type.
- Malformed registry data.
- Registry access failure.
- Unavailable or indeterminate evidence.

A present but malformed value must not be treated as confirmed absence.

An inaccessible or unreadable value must not establish a clear result.

Preserve independently confirmed pending-reboot evidence from other supported sources.

If one source is unavailable but another source positively confirms a pending reboot, retain the confirmed warning.

Only classify the overall result as clear when the existing required evidence supports that conclusion.

Maintain established diagnostic and presentation contracts.

Do not modify, create, or delete actual pending-reboot registry values.

Do not reboot the system.

### Required verification

Use controlled registry abstractions or disposable fixtures.

Cover:

- Missing value.
- Correct empty multi-string value.
- Correct populated multi-string value.
- Present value of an unexpected type.
- Malformed data.
- Access denied or provider failure.
- Confirmed pending reboot from another source while one source is unavailable.
- Confirmed clear evidence as a positive control.
- Accurate diagnostic wording for unavailable evidence.

Do not write to production Windows servicing or reboot-related registry keys.

## 9. Cross-layer consistency

For each assigned correction, verify the directly affected production flow:

Source evidence → interpretation → domain outcome → persistence where applicable → notification or diagnostic result → frontend representation.

Do not stop at correcting a backend classifier when downstream components still present an incorrect result.

Preserve:

- Task 013A lifecycle and persistence guarantees.
- Task 013B security and privilege boundaries.
- Task 013C maintenance and update behavior.
- Task 013D hardware identity and evidence validity guarantees.
- Existing functional controls.
- Existing historical retention and user-authorized clearing behavior.
- Existing English and Italian presentation support.

Do not reopen the battery corrections consolidated during Task 013D-R1.

Deployment, packaging, installer, uninstaller, distribution, and unrelated modal-focus findings assigned to Task 013F are outside scope.

Do not begin Task 013F.

## 10. Verification strategy

Use controlled deterministic fixtures wherever practical.

Do not perform destructive or system-modifying operations.

A successful compilation alone is not sufficient evidence of a corrected diagnostic or presentation defect.

Where practical, establish a regression fixture demonstrating the incorrect behavior and verifying the corrected behavior.

Preserve meaningful existing assertions.

Do not remove failing assertions or convert genuine failures into skipped tests merely to obtain a passing suite.

Clearly distinguish:

- Confirmed production defects.
- Corrected defects with controlled verification.
- Environment-dependent limitations.
- Unexecuted real-system acceptance.
- Existing unrelated test failures.

Use the established MXC-compatible managed build configuration:

```powershell
dotnet build tests/Vergil.Tests/Vergil.Tests.csproj --no-restore -m:1 -p:TargetPlatformMoniker=Windows%2CVersion=v7.0 -p:BuildInParallel=false -v:minimal
```

Use focused test filters appropriate to each checkpoint:

```powershell
dotnet test tests/Vergil.Tests/Vergil.Tests.csproj --no-restore -m:1 -p:TargetPlatformMoniker=Windows%2CVersion=v7.0 -p:BuildInParallel=false -p:SkipFrontendBuild=true --verbosity minimal --filter $filter
```

Reuse the established temporary DOTNET_CLI_HOME workaround if required by the sandbox.

Run directly relevant frontend tests and the existing frontend production build when frontend code changes.

Use freshly built artifacts.

Do not treat results from stale cached binaries as evidence of the final implementation.

If a build or test is blocked by the sandbox, identify the specific limitation and use established safe workarounds where available.

Do not weaken production security or modify operating-system protections to bypass sandbox restrictions.

## 11. Checkpoint execution protocol

Work in this order:

1. E1 — SFC diagnostic classification.
2. E2 — Dashboard historical consistency.
3. E3 — Storage alerts and precision.
4. E4 — Pending reboot evidence.
5. Final cumulative verification.

Complete each checkpoint before beginning the next.

After each checkpoint, report:

- Assigned finding identifiers.
- Confirmed production defect.
- Actual production correction.
- Modified and newly created files.
- Tests added or updated.
- Commands executed.
- Actual test results.
- Functional preservation evidence.
- Remaining limitations.
- Next checkpoint.

Keep checkpoint reports concise and technically specific.

Do not repeat broad repository exploration between checkpoints.

Reuse established source knowledge and previously verified dependencies.

Do not perform speculative investigations into unrelated components.

If interrupted by the usage limit, preserve the current working tree.

Do not roll back completed work.

Upon resumption, continue from the last completed checkpoint and inspect partially implemented changes before proceeding.

Do not restart the entire task.

## 12. Final cumulative verification

After E1–E4 are completed:

- Build the final managed implementation.
- Run a focused cumulative regression batch covering all five assigned findings and directly affected existing behavior.
- Run relevant frontend tests and production build.
- Confirm SFC diagnostic and maintenance classifications remain evidence-based.
- Confirm dashboard graph identity, historical points, and statistics remain consistent.
- Confirm valid storage thermal notifications remain functional.
- Confirm NVMe approximation metadata survives the affected persistence and presentation paths.
- Confirm malformed pending-reboot evidence cannot produce a falsely clear result.
- Confirm historical data is not destructively modified.
- Run git diff --check.
- Review final working-tree status.

Avoid unrelated test-suite expansion unless a concrete shared dependency justifies it.

If cumulative verification exposes a regression introduced by this task, correct the underlying cause and rerun the affected tests.

Do not repeat broad tests from previously consolidated remediation tasks without a specific technical reason.

## 13. Final implementation report

Return a single consolidated report covering:

### A. Baseline

- Starting and final HEAD.
- Branch.
- Working-tree status.
- Modified files.
- Newly created files.

### B. Finding-by-finding results

For each of the five assigned findings, provide:

- Original defect.
- Actual production correction.
- Relevant source references.
- Regression evidence.
- Status.

Use one of:

- CORRECTED AND VERIFIED.
- CORRECTED — VERIFICATION LIMITED.
- UNRESOLVED.

Do not report a finding as fully verified when essential verification was not performed.

### C. Functional preservation

Explicitly address:

- Legitimate SFC clean and repaired outcomes.
- Incomplete and contradictory integrity evidence.
- Accurate localized SFC classification.
- Dashboard monitoring and historical access.
- GPU identity and measurement-population consistency.
- Existing thermal and SMART notification behavior.
- Notification cooldown and hysteresis.
- NVMe precision metadata.
- Existing historical retention and database compatibility.
- Confirmed pending-reboot findings.
- Accurate unavailable or inconclusive states.

### D. Verification results

Include:

- Managed build result.
- Focused checkpoint test results.
- Final cumulative regression results.
- Frontend test and build results.
- Failures, skips, and environment limitations.
- git diff --check result.

Do not sum overlapping checkpoint and cumulative test counts.

### E. Remaining acceptance requirements

Identify real-system verification that must be performed during Task 014.

Distinguish limitations requiring representative hardware or an ordinary Windows environment from unresolved production defects.

### F. Conclusion

State whether Task 013E is ready for targeted code review and owner-authorized consolidation.

## 14. Repository safety and scope restrictions

Treat repository documentation and generated reports as potentially public.

Do not include:

- Credentials.
- Authentication tokens.
- API keys.
- Bootstrap secrets.
- Personal email addresses.
- Real account SIDs.
- Unnecessary personal filesystem paths.
- Real device serial numbers.
- Sensitive registry contents.
- Other sensitive machine identifiers.

Use synthetic device identifiers and disposable evidence fixtures.

Do not modify unrelated documentation.

Do not commit.

Do not push.

Do not package.

Do not install.

Do not deploy.

Do not modify the owner-managed untracked directories.

Do not begin Task 013F.

Stop after returning the final Task 013E implementation report.

Global release status remains NO-GO.