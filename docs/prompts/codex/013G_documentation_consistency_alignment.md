# Task 013G — Documentation Consistency, Alignment & Organization

## 1. Objective

Perform a comprehensive documentation consistency, alignment, and structural organization review following the completion of Task 013F-R1.

The objective is to ensure that VERGIL's documentation is:

- Accurate and aligned with the consolidated implementation.
- Internally consistent.
- Technically precise.
- Professionally organized.
- Easily navigable by external developers.
- Explicit about supported functionality, safety guarantees, limitations, and release readiness.
- Historically traceable.
- Appropriate for a public GitHub repository.

This is exclusively a documentation task.

Production source code is authoritative evidence and must remain read-only.

Global release status remains NO-GO pending Task 014 acceptance.

## 2. Baseline verification

Before starting:

- Record the current branch and full HEAD commit SHA.
- Verify that the working tree is clean, apart from this task prompt if untracked.
- Confirm that Task 013F and Task 013F-R1 have been consolidated.
- Identify the current location of documentation, review materials, and Stitch design assets.
- Preserve all existing repository content.

If the expected remediation baseline cannot be established, report the discrepancy rather than assuming completion.

## 3. Execution strategy and resource discipline

Perform one systematic documentation review.

Use the following sequence:

1. Inventory and classify existing documentation.
2. Identify current authoritative documents and historical records.
3. Identify inconsistencies, outdated statements, duplication, and structural problems.
4. Consult relevant production source sections to establish the correct behavior.
5. Correct current documentation.
6. Reorganize documentation where justified.
7. Update affected references and navigation.
8. Perform one final consistency and integrity verification.

Avoid repeated full-repository exploration.

Do not read entire production subsystems when targeted source inspection is sufficient.

Reuse previously established evidence where it remains applicable.

Do not independently repeat completed technical audits or remediation investigations.

Do not spend resources overcoming sandbox limitations that are irrelevant to documentation.

If an environmental limitation prevents a particular verification, record it and continue with the remaining documentation work.

## 4. Documentation inventory and classification

Identify all relevant version-controlled documentation and classify it according to its purpose.

### 4.1 Current authoritative documentation

Review documents covering:

- Project description and README.
- Supported functionality.
- Architecture and component responsibilities.
- Security and privilege separation.
- Hardware acquisition and telemetry.
- Diagnostics and maintenance.
- Software and security updates.
- Data persistence and privacy.
- Build and runtime requirements.
- Packaging, installation, upgrade, recovery, and uninstallation.
- Known limitations.
- Release readiness.
- Licensing and third-party notices.

### 4.2 Historical documentation

Identify and preserve:

- Original task prompts.
- Development reports.
- Independent audits.
- Findings assessments.
- Remediation plans.
- Code reviews.
- Historical verification results.
- Previous architectural decisions.
- Original Stitch design references.

Historical documents must remain faithful to the implementation and evidence available at the time they were produced.

Do not rewrite historical findings to make them appear consistent with subsequent corrections.

Clearly distinguish historical evidence from current authoritative documentation.

## 5. Documentation consistency review

Compare current documentation against other documents and the actual consolidated production implementation.

Classify confirmed discrepancies using the following categories.

### DOC-CONTRADICTION

Two documents make incompatible claims about the same current behavior.

### DOC-OBSOLETE

A document describes behavior, architecture, requirements, or limitations that have changed.

### DOC-OMISSION

An important implemented capability, operational requirement, restriction, or known limitation is missing.

### DOC-UNSUPPORTED

A document makes a claim that is not supported by the implementation or available verification evidence.

### DOC-REFERENCE

An internal link, file path, command, component name, task identifier, or documentation reference is incorrect or obsolete.

### DOC-AMBIGUITY

Wording creates a materially misleading interpretation of functionality, safety, compatibility, or release readiness.

### DOC-ORGANIZATION

Documentation placement, naming, duplication, or navigation unnecessarily impairs discoverability or creates uncertainty about authoritative information.

Do not classify differences between historical and current states as contradictions unless their presentation incorrectly implies that both describe the current implementation.

## 6. Priority verification areas

### 6.1 Architecture and privilege separation

Verify the documented responsibilities of:

- Standard-user desktop application.
- WPF and WebView2 host.
- React and TypeScript frontend.
- Managed core and infrastructure components.
- Native launcher.
- Elevated worker.
- Authenticated IPC.
- Advanced Monitoring.

Ensure that documentation does not incorrectly imply that the entire desktop application requires administrator privileges.

### 6.2 Functional capabilities

Verify the documented behavior and limitations of:

- Hardware monitoring.
- CPU, GPU, memory, storage, and battery telemetry.
- Hardware identity and historical telemetry.
- Diagnostics.
- SFC and DISM operations.
- Temporary-file cleanup.
- Recycle Bin cleanup.
- Microsoft Defender operations.
- WinGet software updates.
- Notifications.
- Startup preferences.
- Local data storage.
- History clearing and export.
- Application shutdown.
- Interrupted-operation recovery.

Ensure that supported operations are not incorrectly described as unavailable following their remediation.

Do not claim universal hardware compatibility or guaranteed availability of individual sensor readings.

Distinguish unavailable, temporarily unavailable, unsupported, and successfully measured telemetry where applicable.

### 6.3 Security and safety

Verify claims concerning:

- User consent.
- Privilege elevation.
- Scope restrictions.
- Filesystem containment.
- ACL and ownership validation.
- Reparse-point and hard-link rejection.
- Installation identity.
- Authenticated communication.
- Transactional deployment and rollback.
- Operation interruption and recovery.
- Preservation of unrelated files and user data.

Distinguish implemented safeguards from guarantees that still require live-system acceptance.

Do not describe VERGIL as completely secure, production-proven, or incapable of failure.

### 6.4 Build and distribution

Verify:

- Supported operating system and architecture.
- Actual .NET and native toolchain requirements.
- Frontend dependency restoration.
- PowerShell compatibility.
- Documented build commands.
- Packaging requirements.
- Clean Git working-tree requirements.
- Release versioning and embedded source revision.
- Distribution layout.
- SHA-256 integrity verification.
- Provenance metadata.
- Installation, upgrade, recovery, and uninstallation instructions.

Distinguish unsigned package integrity verification from publisher authenticity.

Do not imply that code signing is present if it is not.

### 6.5 Verification and release readiness

Reconcile current documentation with:

- Original independent audit findings.
- Subsequent verification findings.
- Tasks 013A through 013F-R1.
- Recorded regression test results.
- Outstanding Task 014 acceptance requirements.

Distinguish clearly between:

- Implemented corrections.
- Reviewed corrections.
- Consolidated corrections.
- Successfully executed automated tests.
- Verification limited by environmental restrictions.
- Unexecuted real-system acceptance tests.
- Known hardware-dependent limitations.

Do not convert an unexecuted or environmentally blocked test into a successful verification.

Do not declare release readiness before Task 014.

### 6.6 Licensing and attribution

Verify consistency between the declared project license, third-party notices, distributed dependencies, and redistribution statements.

Preserve applicable third-party license texts and attribution.

Retain unresolved redistribution eligibility requirements explicitly, including the actual Visual C++ toolchain and runtime.

Do not make unsupported legal compliance declarations.

## 7. Documentation structural organization

Evaluate the current repository documentation structure and reorganize it where necessary.

The objective is a clear, predictable hierarchy that separates current authoritative documentation from historical development evidence.

Use the existing repository structure as the starting point.

The following is a reference organization, not a mandatory directory layout:

```text
VERGIL/
├── README.md
├── LICENSE
├── THIRD_PARTY_NOTICES.md
└── docs/
    ├── README.md
    ├── architecture/
    ├── security/
    ├── guides/
    ├── release/
    ├── audits/
    ├── reviews/
    ├── prompts/
    │   └── codex/
    └── design/
```

Adapt this structure to the repository's actual contents.

Do not create empty directories or unnecessary organizational layers.

### 7.1 Repository root

Keep essential public-facing documents at the repository root where appropriate.

Preserve the expected location of files required by GitHub conventions, packaging scripts, licensing obligations, or build tooling.

Do not relocate a document if doing so would require production source, build, configuration, or packaging-script modifications.

### 7.2 Current documentation

Group current authoritative documents according to their responsibilities.

Avoid maintaining multiple independent descriptions of the same technical behavior.

Prefer one authoritative document for each major subject, with references from other documents where appropriate.

Preserve useful distinctions between introductory documentation, technical reference material, and operational instructions.

### 7.3 Audits and reviews

Organize historical audit and review materials separately from current operational documentation.

Evaluate the existing review directory and consolidate its organizational placement where appropriate.

Preserve:

- Original filenames where meaningful.
- Original task identifiers.
- Original findings identifiers.
- Original review content.
- Original verification evidence.
- Historical chronology.

Historical documents may be relocated without modifying their contents.

Do not remove reviews merely because their findings have been resolved.

### 7.4 Task prompts

Preserve the existing task identifiers, prompt chronology, and established prompt naming conventions.

Do not rewrite previously executed prompts.

Do not consolidate separate historical prompts into rewritten summaries.

Preserve this task prompt at its established location.

### 7.5 Stitch and design assets

Evaluate the current location and organization of Stitch-related materials.

Where appropriate, consolidate documentation and design references into a clearly identified design area.

Preserve original assets, screenshots, exported design references, and associated content.

Do not modify, regenerate, compress, or redesign original Stitch assets.

Before moving a design directory, establish whether its existing location is referenced by source code, build tooling, or configuration.

If relocation would require changes outside documentation scope, preserve its existing location and document its purpose instead.

### 7.6 Naming conventions

Apply consistent naming conventions to current documentation where justified.

Prefer descriptive, stable filenames.

Avoid unnecessary renaming of historical documents.

Do not rename files solely for cosmetic uniformity when the change provides no meaningful improvement.

### 7.7 File movement safeguards

Before moving or renaming any documentation or design asset:

- Identify existing repository references.
- Check whether production source or tooling depends on its location.
- Check for destination conflicts.
- Preserve original file contents when the file is historical.
- Preserve binary asset contents exactly.
- Avoid overwriting existing files.
- Maintain Git history traceability where practical.

Relocation must not introduce broken build, packaging, installation, or runtime dependencies.

Record all original and final file paths.

Do not stage, commit, or push changes.

## 8. Documentation navigation

Create or update a documentation index, preferably at `docs/README.md` if compatible with the existing structure.

The index should provide a concise navigation entry point containing:

- Current authoritative documentation.
- Architecture and security references.
- Build and operational guides.
- Release and acceptance information.
- Historical audit records.
- Historical code reviews.
- Development and remediation prompts.
- Design references.

Clearly label historical material.

Update the root README with an appropriate link to the documentation index.

The root README should remain a concise public-facing introduction rather than duplicating the complete technical documentation.

Do not create redundant indexes if an existing authoritative index already serves this purpose.

## 9. Documentation corrections

Correct confirmed discrepancies directly in current authoritative documentation.

Prefer updating existing documents rather than creating duplicate descriptions.

Maintain consistent technical terminology.

Preserve the intended audience of each document.

Where appropriate, use internal references instead of duplicating detailed explanations.

Do not remove documented functionality merely to eliminate inconsistencies.

Do not change source code to make inaccurate documentation appear correct.

If documentation review reveals a potential implementation defect, record it separately as an observation requiring owner evaluation.

Do not investigate or correct implementation defects as part of this task.

## 10. Historical traceability

Preserve original audit, review, remediation, and task records.

If historical material could reasonably be mistaken for current documentation, clarify its historical status through an appropriate current index or contextual reference.

Do not alter:

- Original findings.
- Historical test outcomes.
- Completed task instructions.
- Original review conclusions.
- Historical source evidence.

Historical documents may be moved for organizational purposes but must retain their original contents.

Where useful, establish references between original findings, completed remediation tasks, and outstanding acceptance requirements.

Avoid inventing historical evidence or reconstructing unavailable reports from assumptions.

## 11. Public repository and privacy review

Treat all repository documentation and committed design and review materials as publicly accessible.

Inspect the material within scope for accidental disclosure of:

- Credentials and access tokens.
- API keys.
- Personal email addresses.
- Personal filesystem paths.
- Actual account identifiers and SIDs.
- Private diagnostic output.
- Unnecessary machine-specific information.
- Confidential third-party information.

Do not reproduce sensitive values in the final report.

If sensitive material is discovered, identify the affected document and category of exposure without repeating its contents.

Distinguish genuinely sensitive information from ordinary technical references, public repository URLs, commit hashes, and synthetic test data.

Do not rewrite Git history, delete historical documents, or perform destructive remediation without explicit owner authorization.

## 12. Final verification

After applying documentation corrections and organizational changes:

- Recheck corrected statements against relevant production source evidence.
- Verify current documentation consistency.
- Verify internal Markdown links.
- Verify relative paths and image references.
- Verify applicable file and directory references.
- Verify documented commands and requirements without executing builds or deployment operations.
- Verify that moved files remain accessible from the documentation index.
- Verify that no production source or tooling references were broken.
- Confirm that historical documents retain their original contents.
- Confirm that relocated binary design assets retain their original contents.
- Confirm that no documentation was unintentionally lost.
- Confirm that no production source, configuration, dependency, test, or release artifact was modified.
- Run git diff --check.
- Inspect the final working-tree status.

Distinguish historical references intentionally describing previous repository states from broken references in current authoritative documentation.

Use targeted static checks only.

Do not execute the complete test suite.

Do not perform managed builds, frontend builds, native builds, packaging, installation, or deployment.

## 13. Final report

Return a consolidated documentation review and organization report.

### A. Baseline

- Branch.
- Starting and final HEAD.
- Starting and final working-tree status.

### B. Documentation coverage

- Documents inspected.
- Their classification as current or historical.
- Any inaccessible or excluded material.

### C. Consistency findings

For each confirmed discrepancy, provide:

- Unique documentation finding identifier.
- Category.
- Affected documents and sections.
- Supporting source evidence.
- Correction applied.
- Verification result.

### D. Structural organization

Provide:

- Previous documentation structure.
- Final documentation structure.
- Rationale for significant organizational decisions.
- Complete list of moved or renamed files.
- Original and final paths.
- Any files intentionally retained at their existing locations.
- Any unresolved relocation constraints.

### E. Modified files

List all modified and newly created documentation files.

Explain why each change was necessary.

Distinguish content modifications from organizational moves.

### F. Historical preservation

Confirm whether original audit, review, remediation, prompt, and design evidence was preserved.

Report any exceptions explicitly.

### G. Reference integrity

Report:

- Internal references updated.
- Broken references corrected.
- Remaining unresolved references.
- Documentation index verification.
- Production and tooling path dependency preservation.

### H. Privacy and licensing

Report any remaining privacy, attribution, or redistribution concerns without exposing sensitive information.

### I. Remaining acceptance requirements

Identify unresolved Task 014 requirements.

Do not present them as newly discovered defects unless supported by evidence.

### J. Conclusion

State whether the current documentation is ready for targeted review and owner-authorized consolidation.

## 14. Binding restrictions

- Documentation-only scope.
- Documentation and design asset relocation is authorized subject to the safeguards above.
- No production code changes.
- No configuration changes.
- No dependency changes.
- No test modifications.
- No new application features.
- No architectural redesign.
- No additional general technical audit.
- No modification of original Stitch design asset contents.
- No alteration of historical review evidence.
- No destructive documentation cleanup.
- No weakening or removal of existing functionality.
- No unsupported security or release-readiness claims.
- No repeated unrelated investigations.
- No staging, commit, or push.
- No production packaging.
- No installation or deployment.
- Do not begin Task 014.

Preserve this task prompt.

Stop after returning the final consolidated documentation consistency and organization report.

Global release status remains NO-GO.