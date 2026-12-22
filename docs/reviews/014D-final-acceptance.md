# Task 014D - Final Educational Alpha Acceptance

## Candidate identity

- Product: VERGIL
- Version: 0.1.0-alpha
- Target: Windows 11 x64
- Source commit: 3a502f6c6621bcb9b89de961b560f9e656eb5a10
- Archive SHA-256: 5cb3e2f8c0d563214d9e0e8d962632aad633c2103d4f8e9751960bc7157b80bc
- Signing status: unsigned
- Final live acceptance date: 2026-12-22

## Recorded evidence

| Verification | Result |
| --- | --- |
| Managed Release build | PASS |
| Managed regression | 488 passed, 0 failed |
| Frontend regression | 27 passed, 0 failed |
| Browser regression | 1 passed, 0 failed |
| Dashboard rendering regression | 2 passed, 0 failed |
| Archive integrity and provenance | PASS |
| Manifest-verified package files | 775 |
| Installer and installed content verification | PASS |
| Installed inventory | 775 owned entries, 0 missing |
| Start Menu shortcut ownership and ACL | PASS |
| Installed executable SHA-256 correspondence | PASS |
| Updated Avast targeted scan | No threats detected |
| Standard-user live application launch | PASS |
| Dashboard and live monitoring | Successful observation |
| Temporary-file cleanup | Successful owner observation |
| Application exit | No residual Vergil processes observed |

These results are limited to the recorded candidate, test coverage,
and observed Windows environment. They do not establish exhaustive
functional, hardware, security, or compatibility validation.

## Finding 014D-F01

Status: resolved.

Start Menu shortcut ACL remediation was independently exercised
through successful live installation and post-install verification.

## Finding 014D-F02

Status: operationally resolved; original detection not reproduced.

Avast reported IDP.HELU.PSD11 on 2026-12-12.
A suspected false-positive report was submitted to Avast.

No official classification response was received.

On 2026-12-22, Avast was updated and the original archive and
installed executable hashes were verified. A targeted scan
reported no threats. Live startup, monitoring and temporary-file
cleanup completed without an observed new Avast detection.

No antivirus protection was disabled. No exclusion was configured.
The original quarantined file was not restored.

This evidence does not establish an official false-positive
classification or guarantee future antivirus compatibility.

## Distribution decision

The project owner elects to distribute an unsigned educational
alpha as a GitHub pre-release.

The candidate is not approved as production-ready software.

Outstanding acceptance coverage, including broader hardware
validation, deployment lifecycle scenarios, privileged operations,
Windows servicing, software updates and accessibility, is not
represented as completed without corresponding execution evidence.

The original verified binaries and candidate archive remain unchanged.
Third-party license obligations and the project MIT license must
accompany the public distribution.

No future maintenance commitment is implied.
