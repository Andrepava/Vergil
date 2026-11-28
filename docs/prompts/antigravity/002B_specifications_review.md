# VERGIL — Task 002B: Product Specifications Review

## Task

Resolve the inconsistencies and ambiguities identified during Task 002.

Preserve the approved product scope and document the specification review as part of the project's Vibe Coding methodology.

## Action

### 1. Update docs/REQUIREMENTS.md

Introduce a general hardware capability rule:

All hardware metrics, sensor readings, device-specific information and monitoring capabilities are conditional upon hardware presence, operating system support, driver support, permissions and reliable data availability.

Unavailable metrics must never be fabricated or represented as zero.

Clarify the following requirements:

- Process monitoring is strictly read-only. Manual and automatic process termination are outside the current product scope.
- Cooling anomaly detection criteria remain pending technical validation.
- Thermal thresholds must be hardware-specific and supported by reliable technical information.
- Online CHKDSK scanning is restricted to supported NTFS volumes. The exact diagnostic command and its side effects must be validated before implementation.
- Do not assume that CHKDSK /scan guarantees strictly read-only behavior.
- No automatic disk repair, forced dismount or scheduled repair.
- Windows component store cleanup is restricted to DISM /Online /Cleanup-Image /StartComponentCleanup, subject to implementation validation.
- DISM /ResetBase is prohibited.
- English is the proposed default and fallback interface language.
- Italian is selectable through application settings.

### 2. Update docs/SAFETY_GUARDRAILS.md

Align process monitoring restrictions with REQUIREMENTS.md.

Prohibit both manual and automatic process termination through VERGIL.

Introduce the following preliminary file cleanup policy:

- Use explicitly approved cleanup locations only.
- Validate canonical target paths before deletion.
- Never delete the cleanup root directory itself.
- Never follow symbolic links, junctions or other reparse points.
- Skip locked or inaccessible files.
- Never force deletion by changing file ownership or permissions.
- Never delete personal documents, downloads, application installations or arbitrary user directories.
- Never delete Windows Update caches or protected system directories through generic recursive cleanup.
- Display a preview before requesting confirmation.
- Revalidate deletion targets immediately before execution.
- Record skipped files, failures and operation results.

The exact cleanup allowlist and implementation safeguards must be defined and tested before enabling the feature.

Add the following operational restrictions:

- Do not automatically restart or shut down the computer.
- Do not force-close applications.
- Do not schedule disk repairs.
- Do not force volume dismounts.
- Do not execute commands constructed from unrestricted user input.
- Do not automatically execute corrective actions in response to hardware warnings.
- Disable operational features whose safety requirements have not been validated.

### 3. Update docs/AI_WORKFLOW.md

Expand the prompt engineering frameworks.

C.A.S.P.E.R.:

- Context
- Audience
- Style
- Platform
- Elements
- Requirements

T.A.G.:

- Task
- Action
- Goal

Explain that C.A.S.P.E.R. is used for UI/UX design and prototyping, while T.A.G. is used for structured technical tasks.

Clarify that these frameworks are supplemented with explicit guardrails and completion criteria.

### 4. Create docs/reviews/001_product_specification_review.md

Document the actual review performed during Task 002.

Include:

- Date: November 28, 2026.
- Review scope.
- Findings reported by Antigravity.
- Evaluation of each finding.
- Specification changes introduced by Task 002B.
- Decisions that remain pending technical validation.
- References to the updated project documentation.

Clearly identify Antigravity as the source of the initial inconsistency report.

Identify ChatGPT as the assistant responsible for evaluating the findings and proposing specification refinements.

Do not present proposed refinements as independently tested implementation results.

Include the following official technical references:

https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/chkdsk

https://learn.microsoft.com/en-us/windows-hardware/manufacture/desktop/clean-up-the-winsxs-folder

## Guardrails

- Documentation changes only.
- Preserve existing approved requirements.
- Do not implement application functionality.
- Do not invent technical thresholds or test results.
- Do not execute CHKDSK, DISM or any maintenance operation.
- Do not install dependencies.
- Do not select a technology stack.
- Do not modify the archived prompt files.
- Do not modify the existing design prototype.
- Do not create commits.
- Do not push to GitHub.
- Do not modify Git configuration.
- Do not modify files outside the current workspace.

## Goal

Produce internally consistent foundational documentation and preserve a traceable record of the specification review.

Report all modified and created files, resolved inconsistencies and remaining open technical decisions.

Stop after completing this task.
