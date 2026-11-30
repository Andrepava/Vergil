# VERGIL — Task 005: Local Persistence & Activity Log

## Objective

Implement local SQLite persistence, historical hardware telemetry and a functional Activity Log using the existing application architecture and UI.

Implement directly. Read only the project files and requirements relevant to this task.

## 1. SQLite persistence

Use Microsoft.Data.Sqlite with a local database stored under the current user's LocalApplicationData VERGIL directory.

Implement:

- Versioned database schema and safe migrations.
- Asynchronous, serialized database writes.
- Parameterized SQL queries.
- Transactional batch inserts.
- Appropriate indexes and WAL mode.
- Graceful database error handling and shutdown.
- Standard-user operation without elevation.

Database failures must not interrupt live hardware monitoring.

## 2. Persistent hardware history

Preserve the existing two-second live sampling and in-memory session history.

Persist validated telemetry at 30-second intervals, including supported CPU, GPU, memory, storage, network and battery metrics.

- Store UTC timestamps, stable hardware and sensor identifiers, units and measurement provenance.
- Never store unavailable, invalid or stale readings as valid numerical samples.
- Preserve missing-data gaps.
- Distinguish integrated and dedicated GPU sensor series.
- Correct the existing Dashboard issue where NVIDIA temperature readings may be incorrectly labeled as AMD GPU readings.
- Keep statistics explicitly associated with their respective sensor series.
- Activate the 24h and 7d history ranges using persisted data.
- Use bounded queries and appropriate chart downsampling.
- Restore historical measurements across application restarts.

Apply the retention periods already defined in project requirements. If unspecified, use seven days for hardware telemetry and ninety days for activity events.

## 3. Activity Log

Implement the existing Activity Log interface with real persisted events:

- Application startup and shutdown.
- Monitoring mode changes.
- Elevation requests, successful connections, denials and failures.
- Monitoring errors and provider availability changes.
- Defender status changes.
- Persistence errors where recording remains possible.

Provide structured event categories, severity, timestamps, descriptions and results.

Do not generate an event for every telemetry sample or repeatedly log unchanged states.

Implement existing search, category, severity, date-range filters and pagination.

Connect the Dashboard Recent Activity section to the database.

Prepare the event service for future diagnostics, maintenance and security operations.

## 4. Export and data management

Implement Activity Log export in CSV, TXT and self-contained HTML through explicit user-selected destinations.

Escape HTML content and prevent CSV formula injection.

Connect Settings -> Data & Storage to real database information, including storage location, size, record counts and retention periods.

Any manual history deletion must require explicit confirmation and affect only VERGIL-owned data.

## 5. Verification

Add focused tests for:

- Database initialization and migrations.
- Persistence across restarts.
- Valid and invalid telemetry handling.
- Correct sensor identity and GPU attribution.
- Retention enforcement.
- Event filtering and pagination.
- Safe exports.
- Database failure recovery.

Build the frontend and .NET solution and run the test suite.

Perform a short standard-user runtime verification, including closing and reopening VERGIL to confirm persistence.

Update only directly affected documentation.

## Constraints

- No changes to the privilege architecture.
- No new administrative operations.
- No PawnIO or additional drivers.
- No fabricated telemetry or events.
- No cloud storage, accounts or external telemetry.
- No broad repository review.
- No parallel subagents.
- No unrelated refactoring.
- No commits or pushes.

Deliver working functionality and a concise report of implementation, tests, runtime verification and remaining limitations.