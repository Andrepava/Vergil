# VERGIL — Task 004: Hardware Engine & Live Monitoring

## Task

Implement the first real hardware monitoring engine for VERGIL and connect live hardware data to the existing Dashboard and Hardware sections.

Preserve the existing architecture, approved design system and mandatory safety guardrails.

The current application foundation has been successfully built, launched and visually inspected across all seven primary sections.

## Action

### 1. Review existing implementation

Inspect:

- docs/ARCHITECTURE.md
- docs/REQUIREMENTS.md
- docs/SAFETY_GUARDRAILS.md
- docs/design/DESIGN_SYSTEM.md
- docs/design/DESIGN_REVIEW_02.md
- Existing Core, Infrastructure, Desktop and React implementations.
- Existing WebView2 security and messaging contracts.

Extend the current architecture rather than replacing it.

### 2. Hardware monitoring dependencies

Evaluate the official LibreHardwareMonitorLib NuGet package.

Select a compatible stable version and pin it explicitly.

Inspect its dependencies, licensing, hardware access mechanisms and privilege requirements before integration.

Use supported Windows APIs where appropriate for information that LibreHardwareMonitor cannot reliably provide.

Do not install kernel drivers, privileged services or additional system utilities.

If a hardware access mechanism requires such changes, leave that capability unavailable and document the limitation.

Preserve applicable third-party license notices.

### 3. Hardware discovery

Implement hardware discovery for:

- CPU.
- Integrated and dedicated GPUs.
- Physical memory.
- Physical storage devices and logical volumes.
- Cooling sensors.
- Battery and power capabilities.
- Network interfaces.

Support Intel, AMD and NVIDIA hardware without hardcoding a specific computer configuration.

Support multiple GPUs and storage devices.

Assign stable device and sensor identifiers.

Distinguish hardware discovery from sensor availability.

Do not assume that every discovered device exposes all expected metrics.

### 4. Hardware monitoring service

Implement a centralized monitoring service.

Requirements:

- Initial sampling interval: 2 seconds.
- One shared monitoring source for all frontend pages.
- No duplicate sensor polling for different views.
- No overlapping sampling cycles.
- Asynchronous operation without blocking the WPF UI thread.
- Cancellation support.
- Predictable resource disposal.
- Graceful handling of individual sensor failures.
- Graceful application shutdown.
- Bounded memory usage.
- No uncontrolled retry loops.
- No unnecessary high-frequency hardware queries.

Keep inventory discovery separate from frequent telemetry sampling.

Measure actual sampling duration.

Track the timestamp of the latest successful measurement.

Distinguish current, stale and unavailable readings.

### 5. Telemetry contracts

Create strongly typed C# and TypeScript contracts for hardware telemetry.

Each relevant measurement should identify:

- Device identifier.
- Sensor identifier.
- Metric type.
- Numerical value, when available.
- Unit.
- Measurement timestamp.
- Data source.
- Availability state.

Support appropriate states such as:

- Available.
- Unsupported.
- Access denied.
- Temporarily unavailable.
- Stale.
- Error.

Use nullable values for missing measurements.

Never substitute unavailable data with zero.

Reject invalid or non-finite numerical values.

Do not label a metric unsupported merely because a single reading failed.

### 6. CPU monitoring

Implement supported CPU information:

- Processor model.
- Physical core count.
- Logical processor count.
- Overall utilization.
- Per-core or logical processor utilization.
- Current temperature.
- Operating frequencies.
- Package power consumption.
- Thermal throttling status when reliably detectable.
- Additional supported processor details.

Distinguish physical cores from logical processors.

Do not confuse temperature sensors with one another.

Identify the source of the primary CPU temperature.

### 7. GPU monitoring

Implement supported GPU information:

- GPU model.
- Integrated or dedicated GPU identification when reliable.
- GPU utilization.
- Temperature.
- Hotspot temperature.
- Core and memory frequencies.
- VRAM capacity and usage.
- Power consumption.
- Fan speed.
- Driver information.

Support multiple GPU selection.

Avoid unnecessarily waking sleeping dedicated GPUs.

Evaluate the power-management impact of the monitoring library.

If safe passive monitoring cannot be guaranteed, disable the affected polling capability by default and document the limitation.

Never present shared system memory as dedicated VRAM.

### 8. Memory and storage

Implement supported memory information:

- Total memory.
- Used memory.
- Available memory.
- Utilization percentage.
- Memory module information when accessible.
- Memory type and configured frequency when reliably available.

Implement supported storage information:

- Physical drive identification.
- Logical volume capacity.
- Used and available space.
- Drive temperature.
- Available health and SMART information.
- Read and write statistics.
- Transfer rates when available.

Distinguish physical disks from logical volumes.

Avoid double-counting storage capacity.

Do not invent drive health percentages or SMART assessments.

Do not run disk diagnostics or repair commands.

### 9. Cooling, battery, power and network

Implement supported information:

- Fan speeds in RPM.
- Additional available thermal sensors.
- Battery presence.
- Charge percentage.
- Charging and discharging state.
- Design capacity and current full charge capacity.
- AC adapter connection state.
- Battery wear and charge cycles when supported.
- Active network interfaces.
- Upload and download rates.
- Session traffic statistics.

Hide battery-specific information when battery hardware is absent.

Do not infer fan or airflow health without reliable supporting measurements.

Do not actively probe unsupported motherboard or embedded controller interfaces.

### 10. Process monitoring

Implement a read-only process list.

Include supported information such as:

- Process name.
- Process identifier.
- CPU usage.
- Memory usage.

Support search and sorting.

Handle protected and inaccessible processes gracefully.

Calculate resource usage using appropriate sampling intervals and counter differences.

Do not terminate, suspend or modify processes.

Do not collect unnecessary command-line arguments or private process information.

### 11. Session history

Implement bounded in-memory telemetry history.

Include:

- Current values.
- Minimum values.
- Average values.
- Maximum values.
- Temperature history charts.

Calculate statistics only from valid available samples.

Support 5-minute, 15-minute and 1-hour session history ranges when sufficient data exists.

Keep longer persistent history ranges unavailable until SQLite persistence is implemented.

Do not extrapolate missing historical samples.

Do not smooth or interpolate readings in a way that misrepresents actual measurements.

### 12. Secure WebView2 integration

Extend the existing allowlisted messaging protocol with narrowly scoped hardware telemetry actions.

Reuse the existing security boundaries.

- Validate message origins.
- Validate message structures.
- Limit message sizes and frequencies.
- Use structured serialization.
- Do not expose arbitrary native host objects.
- Do not expose arbitrary hardware control or shell commands.

Send hardware snapshots to the frontend using a controlled update mechanism.

Frontend navigation must not create additional hardware monitoring instances.

### 13. Dashboard and Hardware UI

Replace existing hardware placeholders with actual measured values.

Preserve the approved visual design.

Dashboard:

- CPU overview.
- GPU overview.
- Memory overview.
- Storage overview.
- Conditional battery information.
- Actual temperature history.
- Accurate monitoring status.
- Latest successful update timestamp.

Hardware:

- CPU.
- GPU.
- Memory.
- Storage.
- Cooling.
- Power.
- Network.
- Processes.

Replace generic PRIMARY METRIC labels with meaningful component-specific labels.

Implement device selectors when multiple devices are present.

Preserve progressive disclosure of advanced information.

Clearly represent unavailable, stale and unsupported metrics.

Do not display simulated data in the normal application.

Keep unrelated diagnostic, maintenance, security and settings functionality disabled until implemented.

### 14. Safety and verification

Before executing hardware monitoring on the host computer, review the library initialization and hardware access mechanisms.

Confirm that the implementation does not install drivers, register services or change hardware settings.

If this cannot be established, do not execute the affected integration.

Implement automated tests where practical for:

- Missing sensor values.
- Sensor mapping.
- Invalid measurements.
- Session statistics.
- Bounded history.
- Sampling cancellation.
- Concurrent sampling prevention.
- Hardware availability states.
- Telemetry message validation.

Build the frontend and .NET solution.

Perform standard-user runtime verification where safe.

Report:

- Detected hardware categories.
- Successfully acquired metrics.
- Unavailable metrics and reasons.
- Actual sampling duration.
- Application CPU and memory usage when measurable.
- Any observed hardware power-management effects.
- Any privilege limitations.
- Build and test results.

Do not run stress tests or artificial hardware workloads.

Do not claim universal hardware compatibility based on testing a single computer.

### 15. Documentation

Update README.md and docs/ARCHITECTURE.md with the actual monitoring implementation and current limitations.

Document data sources, sampling behavior, supported metrics and verified capabilities.

Update the prompt index using the existing selective archival policy.

Do not publish actual machine telemetry, hardware serial numbers or private system information.

## Guardrails

- Hardware monitoring must remain strictly read-only.
- Preserve the asInvoker application manifest.
- Do not request administrator privileges.
- Do not install kernel drivers.
- Do not register system services.
- Do not modify BIOS, firmware, clock speeds, power limits, voltages or fan curves.
- Do not perform overclocking or undervolting.
- Do not access undocumented hardware control interfaces.
- Do not modify Windows settings.
- Do not execute maintenance or repair commands.
- Do not terminate or modify processes.
- Do not transmit hardware telemetry externally.
- Do not introduce external runtime CDN dependencies.
- Do not fabricate hardware readings or test results.
- Do not introduce universal thermal warning thresholds.
- Do not implement SQLite persistence during this task.
- Do not implement unrelated application functionality.
- Do not create commits or push to GitHub.

## Goal

Deliver a functioning, read-only hardware monitoring engine with real hardware data displayed in the existing Dashboard and Hardware sections.

Maintain a responsive, secure and visually consistent application.

Report exact implementation results, acquired metrics, unavailable capabilities, dependencies, build results, test results, measured resource consumption and remaining limitations.

Stop after completing this task.