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

> *Audit Note (Task 004B)*: `LibreHardwareMonitorLib` (`0.9.6`, MPL-2.0) and its transitive dependencies (`DiskInfoToolkit`, `HidSharp`, `RAMSPDToolkit-NDD`, `Mono.Posix.NETStandard`) were removed following the hardware access safety audit documented in [docs/reviews/002_hardware_engine_validation.md](docs/reviews/002_hardware_engine_validation.md).

## Frontend Dependencies (`src/vergil-ui`)

- `react` (`^19.1.0`) & `react-dom` (`^19.1.0`) — MIT License
- `lucide-react` (`^0.511.0`) — ISC License
- `@fontsource/inter` (`^5.2.6`) — SIL Open Font License 1.1 (OFL-1.1)
- `@fontsource/jetbrains-mono` (`^5.2.6`) — SIL Open Font License 1.1 (OFL-1.1)
- `vite` (`^6.3.5`), `typescript` (`^5.8.3`), `@vitejs/plugin-react` (`^4.5.0`) — Build-time dependencies (MIT / Apache-2.0)
