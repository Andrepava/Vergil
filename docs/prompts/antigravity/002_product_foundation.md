# VERGIL — Task 002: Product Foundation

## Task

Populate the existing project documentation using the approved product specifications provided below.

This task documents decisions already established during the initial planning phase on November 28, 2026.

All documentation must be written in professional, concise English using Markdown.

Clearly distinguish planned features from implemented and validated features. Application development has not started yet.

## Action

Populate the following existing files.

### 1. README.md

Product name: VERGIL

Description: Hardware Monitoring & System Management

VERGIL is a planned local-first Windows desktop application designed to centralize hardware monitoring, system diagnostics, maintenance, security and software updates.

The project originated as an educational Vibe Coding project during the Boolean AI Web Developer course.

Development methodology:

- Application code generated through AI-assisted Vibe Coding.
- Human-led product decisions and requirements.
- Structured Prompt Engineering.
- Iterative design and development.
- Human-supervised review and validation.

Tools involved:

- ChatGPT: product planning, Prompt Engineering and technical review.
- Google Stitch: UI/UX design and prototyping.
- Google Antigravity: implementation and debugging.
- Git and GitHub: version control and project documentation.

Include links to the four foundational documents in the docs directory.

Current status: product planning and UI/UX prototyping.

Do not include installation instructions, download links, release badges or claims of operational functionality.

### 2. docs/PROJECT_VISION.md

Document the following approved product vision.

VERGIL aims to provide a unified control center for Windows computers, reducing the need to switch between hardware monitoring applications, manufacturer-specific utilities, Windows Task Manager and native system maintenance tools.

The product is intended for desktop and laptop users, gaming enthusiasts, developers, IT professionals and users interested in maintaining their computers.

Core product principles:

- Completeness: centralize relevant system management functionality.
- Safety: prevent uncontrolled and destructive system modifications.
- Efficiency: minimize monitoring-related resource consumption.
- Transparency: clearly explain operations and record their results.
- Independence: local operation without mandatory accounts, cloud services or subscriptions.
- Hardware adaptability: automatically adapt to detected hardware and available sensors.

The objective is not to introduce a commercially innovative product but to build a practical application while demonstrating a structured Vibe Coding methodology.

Visual identity:

- Product name: VERGIL.
- Description: Hardware Monitoring & System Management.
- Professional, contemporary desktop interface.
- Dark graphite and steel-blue color palette.
- Minimal geometric V logo, pending final design approval.
- No marketing slogans or taglines.
- No decorative gaming aesthetics.
- Clear typography and balanced information density.
- Every interface element must serve a practical purpose.

### 3. docs/REQUIREMENTS.md

Document the following planned functional requirements.

#### Platform

- Windows 10 and Windows 11.
- Desktop and laptop computers.
- Intel, AMD and NVIDIA hardware configurations.
- Local-first operation.
- No mandatory user accounts.
- No mandatory cloud services.
- Internet connectivity required only for operations that depend on external services.

#### Application sections

1. Dashboard
2. Hardware
3. Diagnostics
4. Maintenance
5. Security & Updates
6. Activity Log
7. Settings

#### Hardware monitoring

CPU:

- Hardware identification.
- Current temperature.
- Minimum, average and maximum temperatures.
- Overall and per-core utilization.
- Operating frequencies.
- Power consumption when supported.
- Thermal throttling detection when supported.

GPU:

- Hardware identification.
- Support for integrated and dedicated GPUs.
- Multiple GPU support.
- Current, minimum, average and maximum temperatures.
- GPU utilization.
- Core and memory frequencies.
- VRAM utilization and capacity.
- Power consumption.
- Hotspot temperature when supported.
- Fan speed when supported.
- Driver information.

Memory:

- Total, used and available memory.
- Memory utilization.
- Installed modules.
- Memory type and configured frequency.
- Process-level memory consumption.

Storage:

- Multiple physical drive support.
- Used and available capacity.
- Drive temperatures.
- Drive health information.
- Available SMART metrics.
- Operating hours.
- Read and write statistics.
- Real-time read and write rates.

Battery and power, when supported:

- Battery charge.
- Charging and discharging status.
- Design capacity and current full charge capacity.
- Battery wear.
- Charge cycles when supported.
- Estimated remaining battery life.
- Charging and discharging power when supported.
- AC adapter connection events.

Cooling:

- Fan speeds in RPM when supported.
- Available additional thermal sensors.
- Detection of measurable cooling-related anomalies.
- Read-only operation.

Network:

- Current upload and download rates.
- Active network interface.
- Session traffic statistics.
- Connection status.

Processes:

- Complete running process list.
- Search and sorting.
- Resource consumption information.
- No process termination functionality.

#### Hardware adaptability

- Discover installed hardware automatically.
- Detect available monitoring capabilities.
- Hide sections for components that are not installed.
- Support multiple GPUs, drives and sensors.
- Display unsupported or inaccessible metrics explicitly.
- Never substitute missing sensor readings with zero.
- Distinguish unavailable hardware from unavailable sensor data.
- Continue operating when individual sensors cannot be read.
- Adapt the layout to desktop and laptop configurations.

#### Monitoring behavior

- Real-time monitoring.
- Session statistics.
- Persistent local historical data.
- Background monitoring through the Windows system tray.
- Optional startup with Windows.
- Configurable notifications.
- Internal notification history.
- Local data export.

Proposed initial monitoring configuration, subject to technical validation:

- Interface refresh interval: 2 seconds.
- Historical sampling interval: 30 seconds.
- Detailed data retention: 7 days.
- Aggregated data retention: 90 days.
- Historical ranges: 5 minutes, 15 minutes, 1 hour, 24 hours and 7 days.
- Minimum, average and maximum statistics.
- CSV export for monitoring data.

Monitoring must not unnecessarily wake sleeping hardware or prevent normal power-saving behavior.

#### System diagnostics

- System information.
- Pending restart detection.
- Disk capacity analysis.
- Physical disk health.
- Windows battery report when supported.
- Running process diagnostics.
- Startup program inspection.
- Windows system error inspection.
- DISM component store analysis.
- Online CHKDSK scanning.
- General diagnostic workflow without destructive operations.

#### System maintenance

- Temporary file cleanup with preview and path validation.
- Recycle Bin cleanup with explicit confirmation.
- Windows component store cleanup.
- DISM RestoreHealth.
- SFC /scannow.
- Individual operations.
- Guided maintenance workflow with explicit confirmation.
- Operation-specific privilege requirements.

#### Security and updates

- Microsoft Defender status.
- Microsoft Defender signature updates.
- Microsoft Defender quick scans.
- WinGet software update discovery.
- User-selected software updates.
- Explicit confirmation before installation.

#### Activity and reporting

- Operation timestamps.
- Operation results and errors.
- Hardware warning history.
- Diagnostic reports.
- Maintenance history.
- Local report storage.
- CSV, TXT and HTML report export.

#### Localization

- English and Italian.
- User-selectable interface language.

All requirements describe the intended product scope. Hardware compatibility, sensor availability and operational feasibility must be validated during implementation.

### 4. docs/SAFETY_GUARDRAILS.md

Document the following mandatory safety constraints.

VERGIL must not perform uncontrolled or destructive system modifications.

Prohibited functionality:

- Registry cleaning.
- Windows service disabling.
- Prefetch directory cleanup.
- BIOS or firmware modification.
- Overclocking.
- Undervolting.
- Hardware power or frequency limit modification.
- Fan curve modification.
- Automatic driver installation.
- Automatic process termination.
- DISM /ResetBase.
- Automatic disk repair.
- System-modifying background maintenance.
- External transmission of hardware telemetry.
- Arbitrary command execution through the application interface.

Mandatory safety behavior:

- Hardware monitoring must remain read-only.
- Administrator privileges must be requested only when required.
- System-modifying operations require explicit user confirmation.
- Maintenance actions must never be preselected for automatic execution.
- File cleanup requires preview, validated paths and explicit safety exclusions.
- Recursive cleanup must account for Windows reparse points and actual target paths.
- Software updates must be individually selectable.
- Operations must report their outcome and errors.
- Unsupported sensors must never produce fabricated readings.
- System health must not be represented through arbitrary numerical scores.
- Thermal warnings must account for hardware-specific characteristics.
- Diagnostic, maintenance and repair operations must be clearly distinguished.

Safety constraints are requirements to be implemented and verified, not guarantees of absolute system safety.

### 5. docs/AI_WORKFLOW.md

Document the project development methodology.

VERGIL is an educational Vibe Coding project developed during the Boolean AI Web Developer course.

Human responsibilities:

- Product direction.
- Requirement approval.
- Safety constraint approval.
- Visual design decisions.
- Critical evaluation of AI-generated outputs.
- Final acceptance of implementation results.

AI responsibilities:

- Structured technical assistance.
- Prompt formulation.
- UI/UX generation.
- Code generation.
- Debugging assistance.
- Documentation assistance.
- Technical review.

Prompt Engineering methodologies introduced during the course:

- C.A.S.P.E.R. for UI/UX design and prototyping.
- T.A.G. for technical implementation tasks.
- Specific objectives.
- Relevant context.
- Explicit constraints and guardrails.
- Task decomposition.
- Clear completion criteria.

Development cycle:

1. Define the objective.
2. Establish requirements and constraints.
3. Prepare a structured prompt.
4. Generate an output using the appropriate AI tool.
5. Review the output.
6. Identify technical or design issues.
7. Refine the prompt or implementation.
8. Validate the result.
9. Document the iteration.
10. Create a Git commit.

Documentation policy:

- Preserve prompts as actually used.
- Record significant project decisions and their motivations.
- Preserve relevant design iterations, including rejected prototypes.
- Distinguish human decisions from AI proposals.
- Distinguish planned, implemented and validated functionality.
- Document issues and failed iterations.
- Maintain documentation throughout development.
- Avoid publishing raw conversations, personal data or unauthorized course materials.

Git policy:

- Create meaningful commits after significant milestones.
- Use descriptive commit messages.
- Do not commit local monitoring data, private credentials or personal information.
- Do not create artificial historical commits.
- Do not commit or push without explicit authorization.

## Guardrails

- Use only the project specifications provided in this prompt.
- Do not invent features, benchmarks, implementation results or test outcomes.
- Do not select a technology stack.
- Do not generate application code.
- Do not install dependencies.
- Do not modify the existing prompt archive or design review files.
- Do not modify .gitignore during this task.
- Do not modify Git configuration.
- Do not create commits.
- Do not push to GitHub.
- Do not modify files outside the current workspace.

## Goal

Complete the five foundational documentation files with clear, consistent and accurate project specifications.

At completion, report:

- Files updated.
- Summary of their contents.
- Any inconsistencies or ambiguities identified.

Stop after completing this task.
