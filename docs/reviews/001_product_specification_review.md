# 001 — Product Specification Review

- **Date**: November 28, 2026
- **Task Reference**: Task 002 / Task 002B
- **Initial Report Source**: Antigravity (reported inconsistencies and ambiguities upon completing Task 002)
- **Evaluation & Refinement Proposals**: ChatGPT (evaluated findings and proposed specification refinements)
- **Status**: Planning-phase specification alignment; proposed refinements have **not** been independently tested in implementation.

## Review Scope

This review covers the initial foundational documentation populated in Task 002:

- [README.md](../../README.md)
- [Project Vision](../PROJECT_VISION.md)
- [Requirements](../REQUIREMENTS.md)
- [Safety Guardrails](../SAFETY_GUARDRAILS.md)
- [AI Workflow](../AI_WORKFLOW.md)

## Findings Reported by Antigravity & Evaluation

1. **Inconsistent `"when supported"` qualifiers across hardware metrics (`REQUIREMENTS.md`)**
   - **Finding**: CPU power consumption, GPU hotspot/fan speed, and battery charge cycles/power carried *"when supported"* qualifiers, whereas GPU power consumption, Storage drive temperatures, and Storage SMART metrics did not.
   - **Evaluation (ChatGPT)**: Hardware telemetry availability depends on hardware presence, OS/driver exposure, and permissions across all components, not only a subset of metrics.
   - **Resolution**: Added a general hardware capability rule in `REQUIREMENTS.md` establishing that all metrics, sensor readings, device-specific information, and monitoring capabilities are conditional on hardware, OS, driver support, permissions, and reliable data availability, and must never be fabricated or represented as zero.

2. **Process termination wording mismatch (`REQUIREMENTS.md` vs. `SAFETY_GUARDRAILS.md`)**
   - **Finding**: `REQUIREMENTS.md` stated *"No process termination functionality"*, while `SAFETY_GUARDRAILS.md` only prohibited *"Automatic process termination"*, leaving manual termination ambiguous.
   - **Evaluation (ChatGPT)**: Both documents should reflect the same read-only boundary for process monitoring.
   - **Resolution**: Clarified in `REQUIREMENTS.md` that process monitoring is strictly read-only and both manual and automatic process termination are outside current scope; updated `SAFETY_GUARDRAILS.md` to explicitly prohibit both manual and automatic process termination and prevent force-closing applications.

3. **Undefined criteria for cooling anomalies and thermal warnings (`REQUIREMENTS.md` & `SAFETY_GUARDRAILS.md`)**
   - **Finding**: *"Detection of measurable cooling-related anomalies"* lacked defined thresholds or criteria.
   - **Evaluation (ChatGPT)**: Thresholds cannot be safely hardcoded without hardware-specific technical grounding and must not be invented during planning.
   - **Resolution**: Clarified in `REQUIREMENTS.md` that cooling anomaly detection criteria remain pending technical validation, and thermal thresholds must be hardware-specific and backed by reliable technical information (aligned with `SAFETY_GUARDRAILS.md`).

4. **Online CHKDSK scanning side effects vs. no-disk-repair guardrail (`REQUIREMENTS.md` & `SAFETY_GUARDRAILS.md`)**
   - **Finding**: *"Online CHKDSK scanning"* did not specify command parameters or safeguards against triggering disk repair or dismounts.
   - **Evaluation (ChatGPT)**: Even `CHKDSK /scan` behavior and NTFS volume applicability require careful verification before implementation; strictly read-only behavior must not be assumed without validation.
   - **Resolution**: Restricted online CHKDSK scanning in `REQUIREMENTS.md` to supported NTFS volumes, explicitly prohibited assuming `CHKDSK /scan` guarantees strictly read-only behavior, required pre-implementation command and side-effect validation, and prohibited automatic disk repair, forced volume dismounts, or scheduled repairs in both documents.

5. **Windows component store cleanup parameters (`REQUIREMENTS.md`)**
   - **Finding**: *"Windows component store cleanup"* did not specify which DISM cleanup option is allowed given the prohibition on `DISM /ResetBase`.
   - **Evaluation (ChatGPT)**: The allowed operation should be scoped explicitly to `/StartComponentCleanup` pending validation.
   - **Resolution**: Scoped Windows component store cleanup in `REQUIREMENTS.md` to `DISM /Online /Cleanup-Image /StartComponentCleanup` (subject to implementation validation) and reiterated that `DISM /ResetBase` is prohibited.

6. **Unspecified file cleanup safety exclusions (`REQUIREMENTS.md` & `SAFETY_GUARDRAILS.md`)**
   - **Finding**: *"Explicit safety exclusions"* for temporary file cleanup were referenced without concrete rules.
   - **Evaluation (ChatGPT)**: File deletion requires strict canonical path validation, reparse-point safety, allowlist scoping, and preview/revalidation safeguards prior to feature enablement.
   - **Resolution**: Added a preliminary file cleanup policy and additional operational restrictions to `SAFETY_GUARDRAILS.md`, noting that the exact cleanup allowlist and implementation safeguards must be defined and tested before enabling the feature.

7. **Default interface language not specified (`REQUIREMENTS.md`)**
   - **Finding**: Localization listed English and Italian without stating the default or fallback language.
   - **Evaluation (ChatGPT)**: A deterministic default/fallback language should be documented for planning completeness.
   - **Resolution**: Documented English as the proposed default and fallback interface language, with Italian selectable via application settings.

8. **Unexpanded prompt framework acronyms (`AI_WORKFLOW.md`)**
   - **Finding**: `C.A.S.P.E.R.` and `T.A.G.` were cited without their full expansions or clear role separation.
   - **Evaluation (ChatGPT)**: Documenting the full structure improves clarity and methodology traceability.
   - **Resolution**: Expanded `C.A.S.P.E.R.` (Context, Audience, Style, Platform, Elements, Requirements) for UI/UX design/prototyping and `T.A.G.` (Task, Action, Goal) for structured technical tasks, noting they are supplemented with explicit guardrails and completion criteria.

## Specification Changes Introduced by Task 002B

- Updated [Requirements](../REQUIREMENTS.md) with the general hardware capability rule and clarifications for process monitoring, cooling/thermal thresholds, online CHKDSK scanning, DISM component store cleanup, and localization defaults.
- Updated [Safety Guardrails](../SAFETY_GUARDRAILS.md) to align process termination prohibitions, establish the preliminary file cleanup policy, and add explicit operational restrictions.
- Updated [AI Workflow](../AI_WORKFLOW.md) with expanded `C.A.S.P.E.R.` and `T.A.G.` definitions and usage guidance.
- Created this review record at [001_product_specification_review.md](001_product_specification_review.md).

## Decisions Pending Technical Validation

The following items remain unresolved at the implementation level and require technical validation before code or features using them are enabled:

- Exact cooling anomaly detection criteria and hardware-specific thermal threshold sources.
- Exact `CHKDSK` diagnostic command parameters, NTFS volume constraints, and runtime side effects (do not assume `CHKDSK /scan` is strictly read-only).
- Validation of `DISM /Online /Cleanup-Image /StartComponentCleanup` execution, privilege handling, and error reporting.
- Definition and testing of the exact temporary file cleanup allowlist, canonical path validation, and reparse-point safeguards prior to enabling cleanup.
- Technology stack selection and empirical validation of monitoring intervals/retention (`2s` UI refresh, `30s` sampling, `7d`/`90d` retention) and sensor/power-management behavior.

## Official Technical References

- Microsoft Learn — `chkdsk`: https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/chkdsk
- Microsoft Learn — Clean Up the WinSxS Folder: https://learn.microsoft.com/en-us/windows-hardware/manufacture/desktop/clean-up-the-winsxs-folder
