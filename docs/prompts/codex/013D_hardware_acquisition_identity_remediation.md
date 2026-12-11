# Task 013D — Hardware Acquisition & Identity Remediation

## 1. Objective

Implement the six assigned hardware acquisition and identity corrections identified during independent verification Task 012D.

Correct the underlying production defects while preserving the existing hardware monitoring, diagnostic, persistence, and presentation capabilities of VERGIL.

This is a bounded implementation task, not a new audit, architectural redesign, or feature-development initiative.

Global release status remains NO-GO.

## 2. Baseline

Expected branch:

main

Expected HEAD:

d7fcfadc649d762ff2c13125986f6efd466e4713

Previously consolidated remediation:

- Task 013A — Lifecycle & Persistence.
- Task 013B — Security & Privilege.
- Task 013C — Maintenance & Updates.
- Task 013C-R1 — Process exit observation race correction.

Verify the branch, HEAD, and working-tree status before implementation.

The following untracked directories are owner-managed and explicitly outside scope:

- Vergil Review/
- stitch/

Preserve their contents. Do not inspect, modify, stage, relocate, or delete them.

The current task prompt may also be untracked.

Preserve unrelated working-tree contents.

If unexpected tracked changes or a baseline mismatch exist, report the discrepancy rather than resetting or overwriting anything.

## 3. Authoritative evidence

Locate and consult the original Task 012D independent verification report and directly relevant existing remediation documentation.

The assigned finding identifiers are:

- IV-012D-01.
- IV-012D-02.
- IV-012D-03.
- IV-012D-04.
- IV-012D-05.
- IV-012D-11.

Use the original findings, current production implementation, authoritative platform documentation, and installed Windows SDK definitions to establish the required corrections.

Previously reported file locations and line numbers are investigative references, not immutable implementation requirements.

Do not reopen previously consolidated findings unless a direct dependency is necessary to complete the assigned correction.

## 4. Binding implementation requirements

Preserve the functional purpose of VERGIL.

The following are explicitly prohibited:

- Disabling existing functionality as a substitute for correcting defects.
- Removing hardware monitoring capabilities to simplify identity handling.
- Replacing available hardware measurements with permanently unavailable placeholders.
- Hiding functional controls to avoid fixing their underlying behavior.
- Inventing measurements, device identities, health classifications, or hardware capabilities.
- Treating unavailable, malformed, contradictory, or unsupported evidence as a confirmed healthy state.
- Introducing disproportionate restrictions that unnecessarily reduce legitimate hardware compatibility.
- Weakening existing security, authorization, privacy, or persistence guarantees.
- Adding drivers, privileged hardware-control mechanisms, or hardware tuning features.
- Introducing unrelated architectural changes.
- Performing destructive database migrations.
- Modifying hardware configuration, firmware, power policies, or Windows security settings.

Unsupported hardware or unavailable provider evidence may legitimately produce an explicit unavailable, unknown, or inconclusive result.

However, these states must reflect actual limitations rather than implementation shortcuts.

When a genuine platform limitation prevents the requested behavior, report the limitation and a viable technical alternative. Do not independently authorize a functional downgrade.

Use the smallest coherent production correction that resolves each finding across its affected data flow.

## 5. Checkpoint D1 — GPU Identity and Historical Isolation

Assigned finding:

IV-012D-01.

### Defect

GPU candidates rejected during discovery because of duplicate or conflicting identity evidence may be reconstructed during subsequent sampling and persistence.

This can allow multiple physical adapters to share the same logical sensor identity and contaminate historical measurements.

The frontend may also associate historical requests or displayed data with a different adapter when inventory ordering or availability changes.

### Relevant production areas

- GpuMonitor.cs.
- HardwareInventory.cs.
- TelemetryPersistenceExtractor.cs.
- SqlitePersistenceStore.cs.
- historyRequestController.ts.
- GpuHardwareView.tsx.

Inspect directly affected supporting contracts and tests where necessary.

### Required correction

Establish GPU identity uniqueness across the complete relevant inventory.

Do not merely accept the first candidate and reject subsequent duplicates when the first candidate's identity is equally ambiguous.

Ensure the identity decision established during discovery remains authoritative during:

- Hardware inventory construction.
- Sensor sampling.
- Enrichment from additional providers.
- Telemetry extraction.
- SQLite persistence.
- Historical queries.
- Frontend adapter selection.
- History request construction and response handling.

A candidate with ambiguous identity must not silently recover a verified identity through a later acquisition or enrichment path.

Prevent measurements from distinct physical adapters from being combined under a falsely shared identity.

Preserve legitimate GPU monitoring wherever device identity can be established.

Where identity cannot be verified, preserve independently supported observations without assigning them to a falsely verified adapter.

Additional provider enrichment must require an unambiguous association with the intended device.

Frontend selection must depend on verified adapter identity rather than array position or display order.

If the selected adapter disappears or its identity becomes unavailable, represent that condition explicitly.

Do not silently substitute another adapter's measurements or history.

Preserve valid existing historical data.

Do not retroactively label legacy or potentially mixed historical rows as verified measurements from a particular physical adapter.

Do not delete historical data as a substitute for representing its identity limitations.

### Required verification

Use controlled hardware inventory and telemetry fixtures.

Cover at minimum:

- Two distinct adapters with conflicting candidate identities.
- Reversed discovery order.
- Duplicate identity rejection affecting the first and subsequent candidates.
- Attempted enrichment of a rejected or ambiguous candidate.
- Sampling and persistence after identity rejection.
- Prevention of mixed-adapter historical aggregation.
- Distinct verified adapters as a positive control.
- Adapter disappearance or inventory reordering.
- Historical response association with the originally requested adapter.
- Preservation of legitimate historical data and current-session observations.

Do not require the test machine to contain multiple physical GPUs.

Report any remaining real-hardware acceptance requirements separately.

## 6. Checkpoint D2 — NVMe Diagnostic Evidence and Storage Temperature

Assigned findings:

- IV-012D-02.
- IV-012D-03.

### D2.1 — IV-012D-02: NVMe health evidence

Relevant production areas:

- StorageMonitor.cs.
- DiagnosticsService.cs.
- MemoryStorageViews.tsx.

Inspect supporting contracts and acquisition providers as necessary.

### Defect

A known NVMe device may receive a successful health assessment based on generic operating-system evidence despite missing essential NVMe controller health information.

Missing WMI health properties may also be interpreted as the numeric value representing Healthy.

The presentation layer may incorrectly identify the source of health evidence.

### Required correction

Keep operating-system health indications separate from controller-specific health evidence.

Represent missing WMI health properties as unavailable rather than implicitly converting them to Healthy.

A known NVMe device must not receive a confirmed controller-health pass solely because a generic reliability counter reports zero errors.

Determine which controller-specific evidence is necessary for the existing diagnostic to establish its claimed result.

If essential evidence is unavailable, produce an appropriately scoped inconclusive or unavailable diagnostic result.

Preserve independently confirmed warning and failure evidence.

A missing measurement must not suppress a genuine warning obtained from another valid source.

Ensure the frontend identifies the actual evidence source accurately.

Do not label generic operating-system information as NVMe SMART or controller-log evidence.

Preserve supported non-NVMe storage monitoring and diagnostics.

### Required verification

Cover:

- Known NVMe device with unavailable controller health evidence.
- Generic reliability counter equal to zero without controller evidence.
- Missing WMI HealthStatus.
- Explicit valid Healthy status.
- Confirmed controller warning with other measurements unavailable.
- Confirmed healthy NVMe evidence.
- Accurate frontend source attribution.
- Non-NVMe positive controls.

### D2.2 — IV-012D-03: Storage temperature acquisition

Relevant production area:

- AdvancedSensorProvider.cs.

Inspect directly affected storage acquisition contracts and callers.

### Defect

The Windows storage temperature acquisition path uses incorrect property identifiers or descriptor offsets.

This can result in temperature readings being derived from unrelated fields or from incorrectly sized descriptors.

### Required correction

Verify the authoritative definitions in the installed Windows SDK, particularly:

- STORAGE_PROPERTY_ID.
- STORAGE_TEMPERATURE_DATA_DESCRIPTOR.
- STORAGE_TEMPERATURE_INFO.

Use the correct storage temperature property identifier.

Use verified descriptor layout, field offsets, sensor counts, and buffer-size requirements.

Validate the returned data before reading temperature fields.

Account for descriptors containing one or multiple temperature sensor entries.

Reject truncated, malformed, unsupported, or inconsistent descriptors without manufacturing a temperature reading.

Preserve valid temperature readings from supported Windows storage APIs.

Preserve independently established WMI or NVMe temperature acquisition paths.

Do not replace an otherwise supported temperature path with permanent unavailability.

Do not read outside the returned valid buffer.

### Required verification

Use synthetic binary fixtures derived from authoritative structure definitions.

Cover:

- Correct single-sensor descriptor.
- Correct multiple-sensor descriptor.
- Truncated header.
- Truncated sensor entry.
- Invalid sensor count.
- Incorrect property or descriptor type.
- Unsupported or invalid temperature value.
- Valid independent fallback evidence.

No physical disk modification is permitted.

## 7. Checkpoint D3 — Battery Acquisition and Presence Detection

Assigned findings:

- IV-012D-04.
- IV-012D-05.

### D3.1 — IV-012D-04: WMI battery evidence and unit consistency

Relevant production area:

- BatteryMonitor.cs.

Inspect supporting contracts and battery data-source abstractions where necessary.

### Defect

Battery fallback logic may combine independently selected measurements from different physical battery packs.

The implementation may also assume absolute capacity or rate units when the underlying unit semantics are unknown or relative.

Unsupported sentinel values may be interpreted as legitimate capacities, producing invalid wear or rate calculations.

### Required correction

Establish a consistent battery-pack identity across measurements used together.

Do not construct a synthetic battery pack by independently selecting the first available positive value from unrelated WMI results.

Combine measurements only where their common battery identity is established.

Verify the units and semantics of the relevant Windows battery interfaces.

Distinguish:

- Absolute capacity measurements.
- Relative capacity measurements.
- Unknown or unsupported capacity units.
- Absolute charge or discharge rates.
- Unsupported or sentinel values.

Reject unsupported sentinel values before calculating derived metrics.

In particular, verify the documented meaning of unsigned maximum values such as 0xFFFFFFFF.

Calculate battery wear, health ratios, and rate conversions only when the required source measurements and unit semantics support the calculation.

Do not calculate a plausible-looking percentage from incompatible or unverified inputs.

Preserve independently valid battery readings even when a derived metric cannot be established.

A relative-capacity battery must not unnecessarily lose all monitoring functionality.

Preserve legitimate battery percentage, status, and other independently supported measurements.

### Required verification

Cover:

- Matching capacity measurements from the same battery pack.
- Multiple packs returned in different provider orders.
- Missing or ambiguous battery identity.
- Incompatible measurements from different packs.
- Absolute-capacity positive controls.
- Relative-capacity evidence.
- Unknown unit semantics.
- Unsupported sentinel values.
- Invalid wear calculations prevented.
- Valid independently supported measurements preserved.

### D3.2 — IV-012D-05: Battery presence and recovery

Relevant production areas:

- BatteryMonitor.cs.
- HardwareMonitoringService.cs.
- DiagnosticsService.cs.

### Defect

An unsuccessful or unknown initial battery-presence observation may be interpreted as confirmed absence.

This can prevent later discovery or acquisition even when a battery becomes detectable.

### Required correction

Distinguish confirmed absence from unknown or unavailable presence evidence.

Verify the documented meaning of Windows battery-presence indicators, including BatteryFlag value 255.

Do not permanently suppress battery discovery solely because the initial provider query failed or returned an unknown state.

Allow subsequent valid provider evidence to establish battery presence.

Integrate recovery with the existing monitoring lifecycle.

Use the existing acquisition cadence or an appropriately bounded retry strategy.

Do not introduce excessive polling or unnecessary provider queries.

Ensure diagnostics and frontend-facing status distinguish:

- Battery confirmed present.
- Battery confirmed absent.
- Battery presence unknown or unavailable.

Preserve legitimate no-battery desktop behavior.

### Required verification

Cover:

- Initial provider failure followed by valid battery evidence.
- Initial unknown presence followed by confirmed presence.
- Confirmed absence.
- Repeated unavailable evidence.
- Recovery without restarting VERGIL.
- Diagnostic classification for unknown versus absent batteries.
- Bounded acquisition behavior.

## 8. Checkpoint D4 — Individual Battery-Pack Status

Assigned finding:

IV-012D-11.

### Relevant production areas

- BatteryMonitor.cs.
- SystemPeripheralViews.tsx.

### Defect

An individual battery pack may inherit the overall system charging state even when that specific pack is idle, discharging, or has unavailable status evidence.

This creates inaccurate per-pack reporting on systems with multiple batteries.

### Required correction

Keep system-level power and charging observations separate from individual battery-pack status.

Derive an individual pack's state from evidence associated with that pack.

Do not infer that every battery pack is charging merely because the system-level charging state is active.

Preserve known individual states, including idle, charging, and discharging where supported.

When individual status cannot be established, represent it as unknown or unavailable.

Preserve the system-level charging summary independently.

Ensure the frontend displays individual pack status without misleading substitution of the system-wide state.

### Required verification

Use controlled multipack fixtures.

Cover:

- One charging pack and one idle pack.
- One charging pack and one discharging pack.
- System charging with unavailable individual pack status.
- Single-pack positive controls.
- System-wide summary preservation.
- Accurate frontend representation of individual states.

## 9. Cross-layer consistency

For each correction, verify the directly affected data flow:

Hardware provider → acquisition → identity and validity assessment → domain contract → persistence where applicable → diagnostic classification → frontend representation.

Do not stop at correcting the acquisition layer if downstream components continue to interpret unavailable or ambiguous values incorrectly.

Maintain compatibility with previously consolidated persistence and lifecycle corrections.

Preserve existing data-retention behavior.

The dashboard-wide historical role aggregation and unrelated presentation findings assigned to Task 013E are outside scope.

Only correct shared contracts or directly necessary downstream behavior required by the six assigned findings.

Do not begin Task 013E.

## 10. Verification strategy

Use controlled, deterministic fixtures wherever practical.

Do not perform destructive or system-modifying operations.

Do not rely exclusively on the actual hardware configuration of the development machine.

A successful compilation alone is not sufficient evidence of a corrected hardware acquisition defect.

Where practical, establish a regression fixture that demonstrates the incorrect behavior and verifies the corrected behavior.

Preserve meaningful existing assertions.

Do not weaken expected values, remove failing assertions, or convert genuine failures into skipped tests merely to obtain a passing suite.

Clearly distinguish:

- Confirmed production defects.
- Corrected defects with controlled verification.
- Environment-dependent verification limitations.
- Unexecuted real-hardware acceptance.
- Existing unrelated test failures.

Use the established MXC-compatible managed build configuration:

```powershell
dotnet build tests/Vergil.Tests/Vergil.Tests.csproj --no-restore -m:1 -p:TargetPlatformMoniker=Windows%2CVersion=v7.0 -p:BuildInParallel=false -v:minimal
```

Use focused test filters appropriate to each checkpoint:

```powershell
dotnet test tests/Vergil.Tests/Vergil.Tests.csproj --no-restore -m:1 -p:TargetPlatformMoniker=Windows%2CVersion=v7.0 -p:BuildInParallel=false -p:SkipFrontendBuild=true --verbosity minimal --filter $filter
```

Run directly relevant frontend tests and the existing frontend production build when frontend code changes.

Use freshly built artifacts for verification.

Do not treat results from stale cached binaries as evidence of the final implementation.

If a build or test is blocked by the sandbox, identify the specific limitation and use established safe workarounds where available.

Do not weaken production security or modify operating-system protections to bypass sandbox restrictions.

## 11. Checkpoint execution protocol

Work in this order:

1. D1 — GPU identity.
2. D2 — NVMe health evidence and storage temperature.
3. D3 — Battery acquisition and presence.
4. D4 — Individual battery-pack status.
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

If interrupted by the usage limit, preserve the current working tree.

Do not roll back completed work.

Upon resumption, continue from the last completed checkpoint and inspect any partially implemented changes before proceeding.

Do not restart the entire task.

## 12. Final cumulative verification

After D1–D4 are completed:

- Build the final managed implementation.
- Run a focused cumulative regression batch covering all six findings and directly affected existing behavior.
- Run relevant frontend tests and production build.
- Confirm previously supported acquisition paths remain reachable.
- Confirm unavailable and contradictory evidence remains accurately represented.
- Confirm valid hardware observations are not unnecessarily discarded.
- Confirm historical data is not destructively modified.
- Run git diff --check.
- Review final working-tree status.

Avoid unrelated test-suite expansion unless a concrete shared dependency justifies it.

If cumulative verification exposes a regression introduced by this task, correct the underlying cause and rerun the affected tests.

## 13. Final implementation report

Return a single consolidated report covering:

### A. Baseline

- Starting and final HEAD.
- Branch.
- Working-tree status.
- Modified files.
- Newly created files.

### B. Finding-by-finding results

For each of the six assigned findings, provide:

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

- Verified GPU monitoring and historical isolation.
- Legitimate GPU observations with unavailable identity.
- NVMe and non-NVMe storage monitoring.
- Supported storage temperature acquisition.
- Absolute and relative battery evidence.
- Battery-presence recovery.
- Individual and system-level battery status.
- Existing persistence and data-retention behavior.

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

Identify real-hardware verification that must be performed during Task 014.

Distinguish limitations requiring representative hardware from defects that remain in the implementation.

### F. Conclusion

State whether Task 013D is ready for targeted code review and owner-authorized consolidation.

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
- Real device serial numbers or other sensitive hardware identifiers.

Use synthetic device identifiers in controlled fixtures.

Do not modify unrelated documentation.

Do not commit.

Do not push.

Do not package.

Do not install.

Do not deploy.

Do not modify the owner-managed untracked directories.

Do not begin Task 013E.

Stop after returning the final Task 013D implementation report.

Global release status remains NO-GO.