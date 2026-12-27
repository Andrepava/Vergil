# VERGIL — 015L: Final Release Acceptance

## Approved candidate

- Version: `0.1.1-alpha`
- Source commit: `13db7e2ec70da9d34ef7f66624778a7ed82f0f77`
- Candidate: `VERGIL-candidate-13db7e2-20261227-010443`
- SHA-256: `d2d45582c5239775853ae15afecaecbcf4ac664980a81a96a8fe523722355930`
- 015K packaging verdict: PASS.

The owner explicitly authorizes controlled installation on the current Windows machine.

## Execution

1. Clarify the denied command reported during 015K and verify that no mandatory check was omitted.
2. Verify the approved package checksum and installation prerequisites.
3. Preserve the existing installation and user data according to the established recovery and rollback procedure.
4. Install the approved candidate using the official installer.
5. Verify native desktop startup, installed version, application integrity and essential functionality.
6. Perform targeted, non-destructive functional acceptance, including restart guidance, notifications, update actionability and privilege boundaries.
7. Verify installation permissions, Start Menu shortcut security and recovery readiness.
8. Record any antivirus or SmartScreen interference without bypassing security controls.
9. Archive the prompt and acceptance report.

Use the established acceptance procedures. Do not repeat previously completed audits or full regression suites.

## Constraints

- No production source modifications.
- No actual system maintenance, third-party application updates or system restarts.
- No destructive operations.
- No antivirus or SmartScreen bypass.
- No Git commits, tags, push or publication.
- No deletion of previous candidates.
- Request owner interaction when elevation or manual confirmation is required.
- Stop on any blocking discrepancy.

## Deliverables

- Final acceptance PASS/FAIL.
- Production release GO/NO-GO.
- Installation and functional verification results.
- Remaining limitations.
- Final Git status.

Stop and await publication approval.
