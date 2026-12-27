# VERGIL

VERGIL is a local-first hardware monitor and system management desktop application for **Windows 11 x64**. It is an educational project developed for the Boolean AI Web Developer course.

**Published educational pre-release** — [0.1.0-alpha](https://github.com/Andrepava/Vergil/releases/tag/v0.1.0-alpha). The [014D report](docs/reviews/014D-final-acceptance.md) covers its original installer.

**Current educational pre-release** — [0.1.1-alpha](https://github.com/Andrepava/Vergil/releases/tag/v0.1.1-alpha), published on 27 December 2026. Packaging and owner acceptance passed for source commit `13db7e2`. See the [final acceptance report](docs/reviews/015L_final_release_acceptance.md) and [release evidence](docs/RELEASE_STATUS.md). The application remains unsigned and is not approved for production use.

The Dashboard and Hardware views show live readings and history where Windows, firmware and drivers expose usable measurements. Diagnostics runs read-only checks. Maintenance supports selected temporary-file cleanup, direct Recycle Bin emptying and confirmed Windows servicing. Security & Updates offers Microsoft Defender operations and confirmed, sequential WinGet batches of up to 20 selectable updates and separate retry review. Activity Log and Settings provide local history, export, notifications, startup and tray preferences. The interface supports English and Italian.

Run the WPF/WebView2 desktop as a standard user. Advanced Monitoring is opt-in for each session. A protected native launcher requests UAC for the separate worker when an operation needs elevation. The packaged desktop requires the Evergreen WebView2 Runtime. The installer flattens `Desktop\` directly into `C:\Program Files\VERGIL\` and places the worker and launcher in `Elevated\`.

VERGIL stores settings and history under `%LOCALAPPDATA%\VERGIL`. The current SQLite database uses WAL mode and schema version 9. Upgrades from version 7 pass through version 8, which distinguishes an unknown deletion total from a measured zero. Version 9 preserves WinGet restart dispositions in history and recovery records.

External network traffic DOES occur when Windows components retrieve packages, Defender intelligence or repair content. VERGIL binaries and scripts are unsigned. SHA-256 checks depend on a trusted reference digest and establish no publisher identity.

Start with the [documentation index](docs/README.md), [build and deployment guide](docs/BUILD_AND_DEPLOYMENT.md), or [release evidence and open acceptance requirements](docs/RELEASE_STATUS.md). The repository contains [third-party notices](THIRD_PARTY_NOTICES.md). VERGIL's own code is distributed under the [MIT License](LICENSE).

## Development approach

VERGIL was developed as an educational AI-assisted Vibe Coding
project for the Boolean AI Web Developer course, using ChatGPT,
Google Stitch, Google Antigravity (Gemini), and OpenAI Codex.

Product direction, safety constraints, scope approval, critical
review, and final release decisions remain under human control.

See the [AI workflow](docs/AI_WORKFLOW.md) for historical
development methodology and responsibilities.
