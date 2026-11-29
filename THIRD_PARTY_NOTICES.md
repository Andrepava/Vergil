# Third-Party License Notices

VERGIL incorporates the following third-party libraries and assets. All copyright and license terms remain with their respective owners.

## .NET / Native Dependencies

### Microsoft.Web.WebView2 (`1.0.4370.26`)
- **Project**: https://learn.microsoft.com/en-us/microsoft-edge/webview2/
- **License**: Microsoft WebView2 SDK License Terms

### System.Diagnostics.PerformanceCounter (`10.0.15`)
- **Project**: https://github.com/dotnet/runtime
- **License**: MIT License

### System.Management (`10.0.2`)
- **Project**: https://github.com/dotnet/runtime
- **License**: MIT License

### LibreHardwareMonitorLib (`0.9.6`) — Isolated in `Vergil.Elevated` Only
- **Project**: https://github.com/LibreHardwareMonitor/LibreHardwareMonitor
- **License**: Mozilla Public License 2.0 (MPL-2.0) — https://www.mozilla.org/en-US/MPL/2.0/
- **Usage in VERGIL**: Referenced exclusively by the isolated `Vergil.Elevated` helper executable (never loaded by the standard-user `Vergil.Desktop` / WebView2 host) for explicitly authorized read-only Advanced Monitoring when prerequisites are satisfied. Requires user-installed official signed `PawnIO` for CPU MSR/SMU and motherboard Super I/O sensors; never bundles or installs kernel drivers.
- **Transitive dependencies (isolated to `Vergil.Elevated` output only)**: `DiskInfoToolkit` (`1.1.2`), `HidSharp` (`2.6.4`, Apache-2.0), `RAMSPDToolkit-NDD` (`1.4.2`, MPL-2.0), `System.IO.Ports` (`10.0.3`, MIT), `Mono.Posix.NETStandard` (`1.0.0`, MIT).

## Frontend Dependencies (`src/vergil-ui`)

- `react` (`^19.1.0`) & `react-dom` (`^19.1.0`) — MIT License
- `lucide-react` (`^0.511.0`) — ISC License
- `@fontsource/inter` (`^5.2.6`) — SIL Open Font License 1.1 (OFL-1.1)
- `@fontsource/jetbrains-mono` (`^5.2.6`) — SIL Open Font License 1.1 (OFL-1.1)
- `vite` (`^6.3.5`), `typescript` (`^5.8.3`), `@vitejs/plugin-react` (`^4.5.0`) — Build-time dependencies (MIT / Apache-2.0)
