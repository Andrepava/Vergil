# 01 Dashboard Initial

# VERGIL — Desktop Application UI/UX Design

## C — Context

Design the user interface of a Windows desktop application named **VERGIL**.

Product description: Hardware Monitoring & System Management.

VERGIL is a unified, local-first application that centralizes hardware monitoring, system diagnostics, Windows maintenance, security and software updates.

Its purpose is to reduce the need to switch between multiple hardware monitoring utilities, Windows system tools and manufacturer-specific applications.

The application prioritizes technical accuracy, reliability, security, usability and low resource consumption.

For this initial design iteration, focus exclusively on the global application layout, visual design system and main Dashboard.

## A — Audience

The application is intended for:

- Desktop and laptop users.
- PC gaming enthusiasts.
- Developers and IT professionals.
- Technically experienced users.
- Users who want to monitor and maintain their computers without requiring advanced technical knowledge.

The interface must accommodate both experienced and less experienced users without oversimplifying technical information.

## S — Style

Create a professional, modern, compact and technically oriented desktop interface.

Use the following visual design system:

- Main background: #0D1117
- Panel background: #161B22
- Borders and separators: #30363D
- Primary text: #E6EDF3
- Secondary text: #8B949E
- Primary accent: #58A6FF
- Normal status: #3FB950
- Warning status: #D29922
- Critical status: #F85149

Typography:

- Clean, highly readable sans-serif typography.
- Monospaced or tabular numerical typography for hardware metrics.
- Clear visual hierarchy.
- Compact spacing and balanced information density.

Visual characteristics:

- Dark mode by default.
- Matte graphite surfaces.
- Subtle borders.
- Moderately squared corners.
- Minimal geometric iconography.
- Compact technical charts.
- Consistent alignment and spacing.
- Original, minimal geometric V logo.

The visual identity should resemble a professional system management application rather than a gaming utility or a marketing website.

Do not use:

- RGB lighting effects.
- Neon effects.
- Excessive gradients.
- Glassmorphism.
- Oversized cards or headings.
- Excessive rounded corners.
- Decorative illustrations.
- Marketing slogans or taglines.
- Unnecessary welcome messages.
- Arbitrary system health scores.

Every visual element must serve a practical purpose.

## P — Platform

Design for a native-style Windows desktop application.

Target platforms:

- Windows 10.
- Windows 11.
- Desktop computers.
- Laptop computers.
- Intel, AMD and NVIDIA hardware configurations.

The application must adapt to different desktop window sizes, including maximized and non-maximized windows.

Use 1440 × 900 as the primary design reference.

Do not design a mobile application, website or landing page.

The application operates locally and does not require user accounts, cloud services or subscriptions.

## E — Elements

### Global application structure

Create a persistent left navigation sidebar containing:

1. Dashboard
2. Hardware
3. Diagnostics
4. Maintenance
5. Security & Updates
6. Activity Log
7. Settings

Display the VERGIL logo and application name at the top of the sidebar.

Use consistent, minimal icons for each navigation item.

Include a compact monitoring status indicator at the bottom of the sidebar.

### Main Dashboard

Create an information-dense but readable overview containing the following elements:

**System information**

- Computer name.
- Windows version.
- System uptime.
- Last monitoring update.

**CPU overview**

- Processor model.
- Current temperature.
- Current utilization.
- Operating frequency.
- Compact real-time chart.

**GPU overview**

- Graphics card model.
- Current temperature.
- Current utilization.
- VRAM usage.
- Compact real-time chart.

Support multiple GPUs when present.

**RAM overview**

- Total memory.
- Used memory.
- Available memory.
- Utilization percentage.
- Compact utilization chart.

**Storage overview**

- Available physical drives.
- Used and available storage.
- Drive temperature, when supported.
- Drive health status, when available.

**Battery and power overview — optional**

- Battery charge percentage.
- Charging or discharging status.
- Battery health, when available.
- AC adapter connection status.

Display this section only when compatible battery hardware is detected.

**Temperature history**

Create a compact multi-series line chart showing CPU, GPU and supported storage temperatures.

Include time range selectors:

- 5 minutes
- 15 minutes
- 1 hour
- 24 hours
- 7 days

Display current, minimum, average and maximum temperatures.

**Network overview**

- Active network connection.
- Current download rate.
- Current upload rate.

**System notifications**

Display relevant detected warnings and hardware alerts.

Do not display an invented overall health percentage.

**Recent activity**

Display recent monitoring events, diagnostic results and maintenance operations with timestamps and status indicators.

**Quick actions**

Provide compact shortcuts to:

- Run System Diagnostics.
- View Disk Health.
- View Running Processes.
- Open Maintenance.
- View Activity Log.

Quick actions must not automatically initiate destructive or system-modifying operations.

## R — Requirements

### Hardware-adaptive interface

The application must adapt dynamically to the hardware actually detected on the computer.

- Hide sections for hardware that is not installed.
- Support multiple GPUs and storage devices.
- Display unavailable sensors as unavailable rather than zero.
- Distinguish unsupported sensors from temporarily inaccessible sensors.
- Reorganize the Dashboard layout when optional sections are absent.
- Do not assume that every computer has a dedicated GPU, battery or accessible fan sensors.

### Monitoring behavior

The interface must support:

- Real-time hardware monitoring.
- Historical monitoring data.
- Session statistics.
- Background monitoring through the Windows system tray.
- Optional startup with Windows.
- Configurable notifications.
- Local data storage.
- Data export.

### Safety and transparency

VERGIL is a monitoring and system management application, not an overclocking or hardware tuning utility.

Do not include:

- Overclocking controls.
- Undervolting controls.
- Fan curve modification.
- BIOS or firmware modification.
- Registry cleaning.
- Automatic driver installation.
- Automatic destructive maintenance.
- Arbitrary command execution.
- Automatic process termination.

System-modifying operations must require explicit user confirmation.

The interface must clearly distinguish monitoring, diagnostics, maintenance and repair operations.

### Accessibility and usability

- Maintain strong text contrast.
- Do not communicate warnings through color alone.
- Use consistent terminology.
- Keep essential information immediately visible.
- Avoid excessive scrolling on the main Dashboard.
- Support future English and Italian localization.
- Clearly distinguish active, unavailable, warning and critical states.

### Expected output

Generate a high-fidelity desktop application UI concept including:

1. The global application shell and navigation sidebar.
2. The complete main Dashboard.
3. A coherent, reusable visual design system.
4. Realistic sample hardware monitoring data.
5. A consistent visual language that can be extended to the remaining application sections.

Use illustrative sample data only.

Do not implement operating system integrations, backend services or actual maintenance functionality at this stage.

Prioritize readability, technical precision, compactness and professional visual consistency.