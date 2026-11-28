# Requirements

> **Planning Baseline:** November 28, 2026  
> **Implementation Status:** **Planned only.** Application development has not started yet; no requirements below are implemented or validated. Hardware compatibility, sensor availability, and operational feasibility must be validated during implementation.

## 1. Platform

- **Operating Systems**: Windows 10 and Windows 11
- **Form Factors**: Desktop and laptop computers
- **Hardware Configurations**: Intel, AMD, and NVIDIA hardware configurations
- **Execution Model**:
  - Local-first operation
  - No mandatory user accounts
  - No mandatory cloud services
  - Internet connectivity required only for operations that depend on external services

## 2. Application Sections

The planned application interface consists of seven sections:

1. **Dashboard**
2. **Hardware**
3. **Diagnostics**
4. **Maintenance**
5. **Security & Updates**
6. **Activity Log**
7. **Settings**

## 3. Hardware Monitoring (Planned)

### General Hardware Capability Rule

All hardware metrics, sensor readings, device-specific information, and monitoring capabilities are conditional upon hardware presence, operating system support, driver support, permissions, and reliable data availability.

Unavailable metrics must never be fabricated or represented as zero.

### CPU

- Hardware identification
- Current temperature
- Minimum, average, and maximum temperatures
- Overall and per-core utilization
- Operating frequencies
- Power consumption (when supported)
- Thermal throttling detection (when supported)

### GPU

- Hardware identification
- Support for integrated and dedicated GPUs
- Multiple GPU support
- Current, minimum, average, and maximum temperatures
- GPU utilization
- Core and memory frequencies
- VRAM utilization and capacity
- Power consumption
- Hotspot temperature (when supported)
- Fan speed (when supported)
- Driver information

### Memory

- Total, used, and available memory
- Memory utilization
- Installed modules
- Memory type and configured frequency
- Process-level memory consumption

### Storage

- Multiple physical drive support
- Used and available capacity
- Drive temperatures
- Drive health information
- Available SMART metrics
- Operating hours
- Read and write statistics
- Real-time read and write rates

### Battery and Power (When Supported)

- Battery charge
- Charging and discharging status
- Design capacity and current full charge capacity
- Battery wear
- Charge cycles (when supported)
- Estimated remaining battery life
- Charging and discharging power (when supported)
- AC adapter connection events

### Cooling

- Fan speeds in RPM (when supported)
- Available additional thermal sensors
- Detection of measurable cooling-related anomalies (detection criteria remain pending technical validation)
- Thermal thresholds must be hardware-specific and supported by reliable technical information
- Read-only operation

### Network

- Current upload and download rates
- Active network interface
- Session traffic statistics
- Connection status

### Processes

- Complete running process list
- Search and sorting
- Resource consumption information
- Strictly read-only process monitoring; manual and automatic process termination are outside the current product scope

## 4. Hardware Adaptability (Planned)

- Discover installed hardware automatically.
- Detect available monitoring capabilities.
- Hide sections for components that are not installed.
- Support multiple GPUs, drives, and sensors.
- Display unsupported or inaccessible metrics explicitly.
- Never substitute missing sensor readings with zero.
- Distinguish unavailable hardware from unavailable sensor data.
- Continue operating when individual sensors cannot be read.
- Adapt the layout to desktop and laptop configurations.

## 5. Monitoring Behavior (Planned)

- Real-time monitoring
- Session statistics
- Persistent local historical data
- Background monitoring through the Windows system tray
- Optional startup with Windows
- Configurable notifications
- Internal notification history
- Local data export

### Proposed Initial Monitoring Configuration

> Subject to technical validation during implementation.

- **Interface refresh interval**: 2 seconds
- **Historical sampling interval**: 30 seconds
- **Detailed data retention**: 7 days
- **Aggregated data retention**: 90 days
- **Historical ranges**: 5 minutes, 15 minutes, 1 hour, 24 hours, and 7 days
- **Statistics**: Minimum, average, and maximum statistics
- **Export format**: CSV export for monitoring data

Monitoring must not unnecessarily wake sleeping hardware or prevent normal power-saving behavior.

## 6. System Diagnostics (Planned)

- System information
- Pending restart detection
- Disk capacity analysis
- Physical disk health
- Windows battery report (when supported)
- Running process diagnostics
- Startup program inspection
- Windows system error inspection
- DISM component store analysis
- Online CHKDSK scanning:
  - Restricted to supported NTFS volumes
  - The exact diagnostic command and its side effects must be validated before implementation
  - Do not assume that `CHKDSK /scan` guarantees strictly read-only behavior
  - No automatic disk repair, forced dismount, or scheduled repair
- General diagnostic workflow without destructive operations

## 7. System Maintenance (Planned)

- Temporary file cleanup with preview and path validation
- Recycle Bin cleanup with explicit confirmation
- Windows component store cleanup:
  - Restricted to `DISM /Online /Cleanup-Image /StartComponentCleanup`, subject to implementation validation
  - `DISM /ResetBase` is prohibited
- DISM `RestoreHealth`
- `SFC /scannow`
- Individual operations
- Guided maintenance workflow with explicit confirmation
- Operation-specific privilege requirements

## 8. Security and Updates (Planned)

- Microsoft Defender status
- Microsoft Defender signature updates
- Microsoft Defender quick scans
- WinGet software update discovery
- User-selected software updates
- Explicit confirmation before installation

## 9. Activity and Reporting (Planned)

- Operation timestamps
- Operation results and errors
- Hardware warning history
- Diagnostic reports
- Maintenance history
- Local report storage
- CSV, TXT, and HTML report export

## 10. Localization (Planned)

- English (proposed default and fallback interface language)
- Italian (selectable through application settings)
- User-selectable interface language
