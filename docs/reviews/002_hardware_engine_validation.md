# 002 — Hardware Monitoring Engine Audit & Validation

- **Date**: November 29, 2026
- **Task Reference**: Task 004 / Task 004B
- **Scope**: Security/guardrail audit of `LibreHardwareMonitorLib 0.9.6`, end-to-end measurement validation, subsystem telemetry corrections, targeted UI refinements, regression testing, and standard-user runtime observation.
- **Validation Environment**: Single Windows 11 (x64) hybrid multi-GPU laptop (AMD Ryzen APU with integrated Radeon graphics + discrete NVIDIA Laptop GPU, 32 GiB DDR4 SO-DIMM, NVMe SSD, battery with AC adapter connected) running strictly under standard Windows user privileges (`Elevated: False`, `asInvoker`).

> **Scope Boundary:** Results below confirm behavior on a single standard-user hybrid laptop test system. Universal hardware compatibility, CPU thermal accuracy across arbitrary chipsets, and active GPU vendor polling on desktop/non-hybrid systems are **not** claimed without direct hardware validation.

---

## 1. Manually Observed Defects (Post-Task 004)

Manual inspection of the Task 004 build revealed the following concrete defects despite passing compilation and 18 unit tests:

1. **Invalid CPU temperature & package power (`0.0 °C`, `0.0 W`)**: CPU temperature reported `0.0 °C`, CPU package power reported `0.0 W`, CPU temperature history drew a flat `0.0 °C` line, and session statistics reported `Min = 0.0 °C`, `Avg = 0.0 °C`, `Max = 0.0 °C`.
2. **Unverified low-level hardware access via `LibreHardwareMonitorLib 0.9.6`**: The library was initialized with `IsCpuEnabled = true` and conditional `IsGpuEnabled` without auditing its PawnIO kernel-driver communication path.
3. **Contradictory Storage health card**: The Drive Health card displayed `"Healthy"` (from Windows `MSFT_PhysicalDisk`) and `"Unsupported"` (from SMART wear availability) simultaneously, while labeling 1024-based `GiB` capacities as `"GB"`.
4. **Duplicate memory module labels & incorrect DDR speed units**: Both installed memory modules displayed as `DIMM 0` (omitting SMBIOS `BankLabel` channel info), physically installed vs. OS-visible memory were not distinguished, and DDR effective transfer rates were labeled `MHz` instead of `MT/s`.
5. **Incorrect primary network interface selection**: A virtual Hyper-V/WSL adapter (`vEthernet`, reporting `10000 Mbps` virtual link speed) was selected as primary instead of the active Wi-Fi interface carrying the Windows default route, and localized Windows filter/switch miniports leaked into the interface list.
6. **GPU monitoring assumptions**: Hybrid multi-GPU notices described battery-equipped laptops as `"battery-powered"` even while plugged into AC power, and did not clearly distinguish integrated GPU monitoring from dedicated GPU monitoring.
7. **Process & Power UI inaccuracies**: Every process with denied CPU counters was labeled `"protected or elevated"`, and the Power page repeated AC adapter connection labels multiple times (including `"AC Connected · AC Connected"`).
8. **UI layout & provenance clipping**: The temperature history SVG scaled excessively tall, core utilization tiles required unnecessary scrolling, sensor provenance strings clipped inside card footers, and verbose banners/redundant status badges cluttered headers.

---

## 2. Hardware Access Safety Audit (`LibreHardwareMonitorLib 0.9.6`)

Static PE/metadata and IL inspection of `LibreHardwareMonitorLib.dll` (`0.9.6`, `net10.0`, `win-x64`) was performed **without** executing unverified hardware paths or installing drivers.

### Confirmed Findings

1. **Driver installation & privileged service registration**:
   - **Confirmed absent**: The assembly contains **no** embedded `.sys` driver files and **no** Service Control Manager (`advapi32.dll`) P/Invokes (`OpenSCManager`, `CreateService`, `StartService`). It does not install kernel drivers or register privileged services.
2. **Access to an existing PawnIO kernel driver & loading of embedded kernel modules**:
   - **Confirmed present (Guardrail Violation)**: The assembly embeds **12 signed PawnIO binary modules** (`AMDFamily17.bin`, `RyzenSMU.bin`, `IntelMSR.bin`, `AMDFamily10.bin`, `AMDFamily0F.bin`, `IsaBridgeEC.bin`, `LpcACPIEC.bin`, `LpcCrOSEC.bin`, `LpcIO.bin`, `SmbusI801.bin`, `SmbusNCT6793.bin`, `SmbusPIIX4.bin`).
   - Whenever `Computer.Open()` runs with `IsCpuEnabled = true` (or with `IsGpuEnabled = true` on Intel CPUs, because `Computer.AddGroups()` calls `Computer.GetIntelCpus()` which constructs `CpuGroup`), LHM instantiates `Amd17Cpu`/`Amd10Cpu`/`Amd0FCpu`/`IntelCpu`, which invoke `PawnIo.LoadModuleFromResource(...)`:
     - Calls `CreateFileW("\\?\GLOBALROOT\Device\PawnIO", ...)` to open any existing PawnIO kernel driver on the host.
     - If accessible, calls `DeviceIoControl(IOCTL_PIO_LOAD_BINARY)` to load LHM's embedded `.bin` kernel module into the PawnIO driver and executes privileged MSR/SMN/SMU/PCI reads via `IOCTL_PIO_EXECUTE_FN`.
3. **Additional initialization side effects in `Computer.Open()`**:
   - `OpCode.Open()` allocates RWX executable memory (`VirtualAlloc` with `PAGE_EXECUTE_READWRITE`) for raw user-mode `CPUID`/`RDTSC` machine-code stubs.
   - `Mutexes.Open()` creates or opens five global hardware-bus mutexes (`Global\Access_ISABUS.HTP.Method`, `Global\Access_PCI`, `Global\Access_EC`, `Global\RazerReadWriteGuardMutex`, `Global\Access_USB_Sensors`).
4. **Silent zero-fill failure mode producing misleading `0.0 °C` and `0.0 W` readings**:
   - **Confirmed root cause**: On a standard-user machine without PawnIO installed (verified read-only: no PawnIO uninstall registry key and no PawnIO system driver present), `PawnIo.LoadModuleFromResource` returns a `PawnIo` instance with `IsLoaded == false`.
   - `LibreHardwareMonitor.PawnIo.PawnIo.Execute(...)` checks `if (!IsLoaded)` and **silently returns `new long[outSize]` (all zeros)** without throwing or signaling an error.
   - `AmdFamily17.ReadSmn()` converts that zero to `0u`, and `AmdFamily17.ReadMsr()` writes `eax = 0, edx = 0` and returns `true`.
   - `Amd17Cpu+Processor.UpdateSensors()` then computes `Tctl = (0 >> 21) * 0.125f = 0.0f °C` and `Package = (0 - 0) * powerUnit = 0.0f W` and activates both sensors.
   - Task 004's `LibreHardwareMonitorAdapter` accepted `val > -20 && val < 150` and `val >= 0 && val <= 1000`, marking both fabricated zeros as `Available` and recording them into `TelemetryHistoryTracker`.

### Safety Remediation

- Removed `LibreHardwareMonitorLib` (`0.9.6`) and `LibreHardwareMonitorAdapter.cs` completely from `Vergil.Infrastructure`, eliminating PawnIO device opens, embedded `.bin` payloads, RWX `VirtualAlloc` `OpCode` stubs, global hardware bus mutexes, and all transitive dependencies (`DiskInfoToolkit`, `HidSharp`, `RAMSPDToolkit-NDD`, `Mono.Posix.NETStandard`).
- Replaced LHM's only standard-user-safe capability (battery capacity/status) with a direct, documented standard-user Windows Battery Class Driver IOCTL reader (`SetupDiGetClassDevs(GUID_DEVINTERFACE_BATTERY)` + `IOCTL_BATTERY_QUERY_TAG` / `IOCTL_BATTERY_QUERY_INFORMATION` / `IOCTL_BATTERY_QUERY_STATUS`) in `BatteryMonitor.cs`.
- Confirmed zero forbidden or removed binaries in `src/Vergil.Desktop/bin/Release/net10.0-windows` after clean Release rebuild, with `app.manifest` enforcing `level="asInvoker"`.

---

## 3. Confirmed Root Causes & Corrective Changes

| Subsystem | Confirmed Root Cause | Corrective Change |
| :--- | :--- | :--- |
| **CPU Telemetry** | Unloaded PawnIO silently returned all-zero SMN/MSR buffers, producing `0.0 °C` and `0.0 W`; fallback also risked substituting ACPI thermal zone `\_TZ.TZ01` for CPU package temperature. | Removed LHM CPU path and removed ACPI thermal zone fallback from `CpuMonitor`. Added `TelemetryValidator` with metric-specific and source-specific validation rejecting `<= 1.0 °C` CPU temps, `<= 0.05 W` package power, and ACPI thermal zones while preserving valid zeros for utilization, network, and disk rates. CPU temperature, package power, and throttling now honestly report `AccessDenied`. |
| **Session History** | Accepted `0.0 °C` CPU temps into the 1,800-sample buffer; `RunningMetricAccumulator` did not evict old samples beyond 1,800; stale timestamps were not filtered; SVG chart dropped isolated single valid points between `null` gaps. | `TelemetryHistoryTracker` now enforces `Availability == Available`, metric freshness (`DefaultMaxMetricAge = 15s`), monotonic timestamps, temperature plausibility, and ACPI-source rejection; session stats are computed directly from the bounded retained buffer. `TemperatureHistoryChart` renders both segmented paths and isolated single-sample markers across `null` gaps and shows a compact honest empty state. |
| **GPU Telemetry** | Active vendor polling (NVAPI/NVML/ADL/IGCL) and WDDM `D3DKMTQueryAdapterInfo(KMTQAITYPE_ADAPTERPERFDATA)` can wake an inactive dGPU from Runtime D3 (`D3cold`) on hybrid laptops. Previous notices erroneously called plugged-in laptops `"battery-powered"` and used the same wording for iGPU and dGPU. | Preserved passive Windows DXGI/PDH monitoring (`GPU Engine`, `GPU Adapter Memory`) in `GiB`. Removed LHM GPU path. Distinguished integrated vs. dedicated GPU monitoring notes and stopped conflating battery presence with running on battery power. |
| **Storage** | Drive Health card combined `customValue="Healthy"` (`MSFT_PhysicalDisk`) with `metric={activeDrive.health}` (`Unsupported`), showing both at once. Logical volumes divided by `1024^3` but displayed `"GB"`. | Separated **Windows Health** (`OS reported`, noting it is not a full SMART check), **Remaining Life (SMART)**, **Drive Temperature**, and **SMART Availability** (`SmartAvailability` field). Standardized binary **`GiB`** / **`MiB/s`** for OS volumes & I/O and displayed both decimal (`GB`/`TB`) and binary (`GiB`) for physical drive raw capacity. |
| **Memory** | `Win32_PhysicalMemory` reports `DeviceLocator = "DIMM 0"` for both modules while differentiating channels in `BankLabel` (`P0 CHANNEL A` / `P0 CHANNEL B`); UI omitted `BankLabel`. Speed was labeled `MHz` instead of `MT/s`, and installed vs. OS-visible RAM were merged. | Exposed `InstalledPhysicalBytes` alongside `TotalPhysicalBytes` (OS-visible) in `MemoryInventory`, displayed both `Bank / Channel` and `Device Locator` without inventing slot IDs, standardized binary **`GiB`**, and labeled DDR/LPDDR transfer rates strictly as **`MT/s`**. |
| **Network** | Primary selection scored `(up + down + speedMbps * 0.001)`, letting an idle 10 Gbps virtual WSL Hyper-V adapter beat active 1201 Mbps Wi-Fi. Localized non-English Windows filter/switch miniports bypassed English-only name filters. | Integrated `MSFT_NetAdapter` (`root\StandardCimv2`, language-independent `Virtual` / `HardwareInterface` metadata) and `iphlpapi.dll` `GetIpForwardTable` IPv4 default-route lookup. Added deterministic `SelectPrimaryAdapterId` prioritizing active physical default-route interfaces, explicit `Physical`/`Virtual` & `Default route` badges, manual interface selection (dropdown + clickable rows), and explicit non-summing semantics to avoid double-counting. |
| **Processes & Power** | `ProcessMonitor` & UI labeled every `AccessDenied` process as `"protected or elevated"`. `BatteryMonitor` used `ChargeState = "AC Connected"` when online and not charging, creating `"AC Connected · AC Connected"` plus 4x repeated AC labels. | Replaced process access wording with neutral `"inaccessible CPU counters"` / `"access denied"`. Changed idle-on-AC battery state to `"Not Charging"`, removed duplicated AC labels on the Power page, kept Design Capacity / Full Charge Capacity / Wear clearly separated, and required `CycleCount > 0` per Win32 spec before reporting cycle count. |
| **UI Refinements** | Tall 210px-viewBox chart scaled >320px tall; wide core tiles forced scrolling; long data-source names clipped; redundant `Read-only` / `Power-Safe` badges stacked. | Compacted chart (`viewBox="0 0 880 142"`, `maxHeight: 155px`), tightened core grid (`minmax(118px, 1fr)`), shortened card labels/descriptions, surfaced concise non-clipped provenance on cards with full provenance in tooltips and collapsible Advanced Details panels, and simplified badges while preserving the approved dark design system. |

---

## 4. Automated Regression Tests & Build Results

Verified under standard Windows user privileges (`Elevated: False`):

- **TypeScript typecheck (`npm run typecheck`)**: Passed (0 errors).
- **Vite production build (`npm run build`)**: Passed (1,650 modules transformed, 87 local assets written to `src/Vergil.Desktop/wwwroot/`).
- **Clean .NET Release build (`dotnet clean -c Release && dotnet build Vergil.slnx -c Release`)**: Passed (0 warnings, 0 errors across `Vergil.Core`, `Vergil.Infrastructure`, `Vergil.Desktop`, `Vergil.Tests`).
- **Automated xUnit suite (`dotnet test Vergil.slnx -c Release --no-build`)**: **33 / 33 passed** (18 existing tests + 15 new regression test cases covering zero CPU temperature rejection, zero CPU power rejection, ACPI thermal zone rejection, valid zero utilization/network/disk preservation, stale/duplicate/evicted session history integrity, DDR `MT/s` units, physical-over-virtual default-route network selection, iGPU/dGPU hybrid wording, and non-duplicated battery charge state).

---

## 5. Standard-User Runtime Observation (2+ Minutes)

A continuous **124.0-second** standard-user (`Elevated: False`) observation of `HardwareMonitoringService` + `WindowsHardwareTelemetryProvider` (2-second sampling interval, no artificial workloads or stress tests) plus a `Vergil.Desktop.exe` launch/close check recorded:

### Sampling & Stability
- **Samples collected**: `59` cycles over `124.0 s`
- **Sampling errors**: `0` (`SensorErrorCount == 0` across all 59 cycles)
- **Cycle duration**: Initial cold cycle `451.88 ms`; steady-state Min `27.03 ms`, Avg `33.40 ms`, Max `82.60 ms`
- **Desktop host smoke check**: Launched cleanly under standard user (`WorkingSet: 157.6 MiB`, `Private: 91.6 MiB`), closed gracefully via `CloseMainWindow` with exit code `0`.

### Validated Metrics (Observed Ranges & Availability)
- **CPU Utilization**: `Available` (58 delta samples; 1st sample `TemporarilyUnavailable` baseline), `1.51% – 11.38%` (Avg `3.47%`), 8 physical cores / 16 logical processors.
- **CPU Frequency**: `Available` (59 samples), `3487.8 – 4194.6 MHz` (Avg `3672.8 MHz`).
- **Memory**: `32.00 GiB` physically installed (`2 × 16.0 GiB DDR4 SO-DIMM`, `3200 MT/s`, `P0 CHANNEL A / DIMM 0` and `P0 CHANNEL B / DIMM 0`), `31.42 GiB` OS-visible (`0.58 GiB` hardware-reserved), `13.21 – 13.31 GiB` used (`42.0% – 42.3%`).
- **GPU (Passive DXGI/PDH)**:
  - Integrated GPU: `Available` utilization `3.2% – 7.8%` (58 samples), Dedicated VRAM `0.37 / 0.48 GiB`, Shared `0.16 GiB`.
  - Dedicated GPU: `Available` utilization `0.0% – 0.0%` (58 samples — remained idle without spurious wake-ups), Dedicated VRAM `0.01 / 5.86 GiB`, Shared `0.00 GiB`.
- **Storage**:
  - Physical Drive 0 (`NVMe SSD`): Windows Health `Healthy` (`MSFT_PhysicalDisk`); live Read `0.00 – 0.20 MiB/s`, Write `0.00 – 1.74 MiB/s` (58 samples, valid `0.00` idle preserved).
  - Logical Volume `C:` (`NTFS`): `769.0 GiB` used / `163.8 GiB` available / `932.8 GiB` total.
- **Network**:
  - `4` real adapters enumerated (excluding OS filter/switch clones).
  - Primary interface selected as active physical `Wi-Fi` (`Virtual = False`, `DefaultRoute = True`, `1201 Mbps`) on **59 / 59 samples** (`0` selections of the `10000 Mbps` virtual Hyper-V/WSL adapter). Observed peak rates: Down `93.2 KiB/s`, Up `12.8 KiB/s`.
- **Cooling**: `1` Windows ACPI thermal zone (`40.9 – 57.9 °C`) reported strictly under Cooling (never substituted as CPU package temperature).
- **Battery / Power**: `AC = Connected`, `ChargeState = Not Charging`, Charge `60%`, Design Capacity `90005 mWh`, Full Charge Capacity `63788 mWh`, Battery Wear `29.13%`, Power Rate `0 W` (valid idle on AC).
- **Processes**: `328` enumerated (`177` with inaccessible CPU counters under standard user privileges).

### Invalid Samples & Remaining Unavailable Metrics
- **Invalid fabricated samples recorded**: **`0`** (zero `0.0 °C` CPU temperature samples, zero `0.0 W` CPU power samples, zero ACPI-as-CPU samples; `5m` session history `cpu:temperature` confirmed `ValidSampleCount = 0`, `Min/Avg/Max = null`).
- **Unavailable by design under standard-user read-only guardrails**:
  - CPU package temperature (`AccessDenied`), CPU package power (`AccessDenied`), CPU thermal throttling (`AccessDenied`).
  - GPU temperature, hotspot temperature, core/memory clocks, GPU power, and GPU fan speed (`TemporarilyUnavailable` / `Unsupported` under passive DXGI/PDH mode).
  - Storage SMART reliability counters (`Unsupported` under standard-user WMI on this drive: temperature, remaining life/wear, operating hours, lifetime reads/writes).
  - Motherboard/chassis fan RPM sensors (`0` fans; Super I/O & EC probing disabled).
  - Battery charge cycles (`Unsupported`; firmware reports `0` indicating no cycle counter).
  - Historical ranges `24h` and `7d` (`IsAvailable = false` pending SQLite persistence).

---

## 6. Remaining Unvalidated Capabilities & Potential Future Approaches

### Unvalidated Capabilities
- Desktop single-GPU (NVIDIA, AMD, Intel Arc) and non-hybrid laptop configurations have not yet been tested.
- Intel CPU topology/frequency edge cases (e.g., hybrid P-core / E-core layouts) and multi-disk / RAID storage topologies remain unvalidated on physical hardware.
- Persistent `24h`/`7d` history (SQLite) and on-demand privilege elevation remain unimplemented by design.

### Potential Future Approaches for Advanced Sensor Access (Not Enabled Here)
1. **CPU Thermal, RAPL Power, and SMART Telemetry**:
   - An explicitly opt-in, user-consented, separated privileged helper process or audited read-only telemetry provider (outside the standard-user WPF UI process) using documented Windows storage IOCTLs (`IOCTL_STORAGE_QUERY_PROPERTY` / `StorageDeviceTemperatureProperty` / NVMe Health Log) for SMART and audited signed sensor providers — only after formal security review and explicit user approval.
2. **Power-Safe GPU Telemetry on Hybrid & Desktop Systems**:
   - **Pre-query power state check**: Before issuing any vendor API (`NVML`/`NVAPI`, AMD `ADLX`, Intel `IGCL`) or `D3DKMTQueryAdapterInfo(KMTQAITYPE_ADAPTERPERFDATA)` query to a dedicated GPU, check device power state via `CM_Get_DevNode_Property(DEVPKEY_Device_PowerData)` (`CM_POWER_DATA.PD_MostRecentPowerState == PowerDeviceD0`) or DXCore/PDH active-engine presence so sleeping (`D3cold`) dedicated GPUs are never woken.
   - **Direct user-mode vendor SDKs without kernel-driver wrappers**: Evaluate calling official user-mode GPU driver DLLs (`nvml.dll`, `amdadlx64.dll`, `ControlLib.dll`) directly on validated desktop or active-D0 GPUs without pulling in `LibreHardwareMonitorLib` or PawnIO.
   - **User-configurable policy**: Keep passive DXGI/PDH as the safe default on hybrid laptops, with an optional future user setting to enable active polling only when AC power is connected and the dGPU is already active.
