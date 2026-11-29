# VERGIL — Task 004B: Hardware Audit & Corrections

## Task

Perform a focused technical audit and corrective iteration of the existing VERGIL hardware monitoring implementation.

Task 004 has been implemented by Gemini 4 Neon High. Compilation succeeded and 18 automated tests passed.

However, subsequent manual inspection revealed invalid measurements and several implementation inconsistencies.

Do not consider the previous implementation report sufficient evidence of measurement accuracy or safety.

Preserve all existing functionality, architectural boundaries, approved visual design and mandatory safety guardrails.

Work sequentially without parallel subagents.

## Action

### 1. Hardware access safety audit

Inspect the existing LibreHardwareMonitor adapter, initialization sequence, dependency mechanisms and disposal behavior.

Specifically investigate LibreHardwareMonitorLib 0.9.6 and its PawnIO integration.

Determine:

- Which hardware access mechanisms are actually initialized.
- Whether an existing PawnIO driver is accessed.
- Whether initialization attempts to install or load drivers.
- Whether privileged services are accessed or registered.
- Whether unavailable low-level access can produce misleading numerical readings.

The absence of embedded SYS files is not sufficient evidence that kernel-level access does not occur.

Do not install, load or activate drivers.

Do not execute an unverified hardware access path.

If an existing implementation violates the approved guardrails, disable the affected capability and document the finding.

### 2. CPU measurement correction

The project owner observed the following values on an AMD Ryzen 9 5900HX laptop:

- CPU temperature: 0.0°C.
- CPU package power: 0.0 W.
- Temperature history: continuously 0.0°C.
- Temperature statistics: minimum, average and maximum all 0.0°C.

Investigate the complete measurement pipeline:

- Sensor initialization.
- Sensor availability.
- Hardware update behavior.
- Raw sensor values.
- Sensor mapping.
- Backend validation.
- JSON serialization.
- Frontend formatting.
- Session history inclusion.

Identify the actual cause before implementing corrections.

Use metric-specific and source-specific validation.

Do not globally reject zero values: zero CPU utilization, network throughput and disk activity may be valid.

Invalid or unverified CPU thermal and power readings must be represented as unavailable, with an appropriate reason.

Never replace the CPU package temperature with an unrelated ACPI thermal zone reading.

Only display CPU temperature and package power when their source and validity can be established.

### 3. Session history integrity

Ensure that:

- Invalid readings are excluded from numerical statistics.
- Unavailable readings remain missing samples.
- Stale readings are not recorded as fresh measurements.
- Missing samples produce appropriate chart gaps.
- Minimum, average and maximum statistics use valid samples only.
- Empty histories display an honest unavailable state.

Review the existing 1,800-sample history buffer and its timestamp handling.

Add regression tests reproducing the observed invalid CPU measurements.

### 4. GPU telemetry audit

The existing implementation disables active GPU vendor polling on hybrid laptop configurations.

Investigate whether supported GPU temperature and other sensor readings can be acquired safely without waking an inactive dedicated GPU.

Evaluate documented vendor APIs and existing Windows data sources.

Distinguish integrated GPU monitoring from dedicated GPU monitoring.

Do not assume that the presence of a battery means that the computer is currently running on battery power.

Do not enable unvalidated active polling mechanisms.

Do not introduce drivers or privileged hardware access.

If safe acquisition cannot be established, preserve the current passive monitoring behavior.

Document possible future approaches separately.

### 5. Storage corrections

The current interface displays "Healthy" and "Unsupported" simultaneously in the Drive Health card.

Separate:

- Windows-reported storage health status.
- SMART telemetry availability.
- Remaining-life estimates.
- Temperature availability.

Do not present Windows-reported Healthy as proof that all SMART attributes are normal.

Verify the distinction between decimal GB and binary GiB.

Use accurate capacity units consistently.

### 6. Memory corrections

The current implementation displays both installed memory modules as DIMM 0.

Investigate available SMBIOS device locator and bank locator information.

Do not invent slot identifiers.

Distinguish:

- Physically installed memory.
- OS-visible physical memory.
- Used memory.
- Available memory.

Use MT/s for DDR effective transfer rates when appropriate.

Do not incorrectly label the effective DDR transfer rate as physical clock frequency.

### 7. Network corrections

The current Network page selects a virtual WSL Hyper-V interface as the primary interface instead of the active Wi-Fi connection.

Improve primary interface selection using reliable Windows routing