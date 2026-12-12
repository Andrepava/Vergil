# Architecture and privilege separation

The WPF desktop owns the window, WebView2, notifications and application lifetime. Start it with an ordinary user token. The desktop manifest uses `asInvoker`, and the startup guard checks the effective token before initializing the application. Administrative access belongs to a separately launched process. [Desktop entry point](../src/Vergil.Desktop/App.xaml.cs) · [Elevation guard](../src/Vergil.Desktop/Services/DesktopElevationGuard.cs)

| Component | Responsibility |
| --- | --- |
| [React and TypeScript UI](../src/vergil-ui/src/) | Renders seven sections from local assets. Receives telemetry and submits typed requests over the WebView2 bridge. |
| [Desktop host](../src/Vergil.Desktop/) | Hosts the local virtual origin `https://app.vergil.local/`, restricts navigation, validates message origin, action, size and rate, and owns native confirmation dialogs. |
| [Managed core](../src/Vergil.Core/) | Defines contracts, availability and identity models, history, the sampling scheduler, and operation and outcome classifications. |
| [Infrastructure](../src/Vergil.Infrastructure/) | Implements Windows collectors, SQLite persistence, diagnostics, maintenance, Defender, WinGet, startup registration and the client side of elevated IPC. |
| [Native launcher](../src/Vergil.Launcher/) | The x64 C++ `requireAdministrator` entry point. Checks deployment and launch arguments, builds a restricted environment, starts the fixed worker and establishes job containment. |
| [Elevated worker](../src/Vergil.Elevated/) | Self-contained .NET process with an `asInvoker` manifest. It inherits the launcher's elevated context, validates its parent and handles the allowlisted operations for the authorized scope. |

## Consent and elevated communication

Standard Monitoring starts each session. To request Advanced Monitoring, the user opts in and approves UAC for a trusted installed launcher. A read-only session can collect additional sensor evidence and perform allowlisted diagnostics. Servicing and elevated Defender actions require native confirmation and an operation-specific launch scope. The dispatcher checks the authorized operation and consumes a scoped mutation once. Denial or unavailable trusted deployment leaves standard-user functionality available. [Privilege contracts](../src/Vergil.Core/Privilege/PrivilegedContracts.cs) · [Native confirmation](../src/Vergil.Desktop/Services/NativeDesktopMutationAuthorizer.cs) · [Worker dispatcher](../src/Vergil.Elevated/PrivilegedRequestDispatcher.cs)

The desktop validator and launcher check the protected Program Files deployment, including ownership, write permissions, reparse points and linked dependencies. A bootstrap secret establishes an authenticated local named-pipe session. Endpoint checks, caller process identity, restricted ACLs, bounded framing, request authentication and correlated response proofs bind messages to that session. The renderer cannot supply an arbitrary privileged executable or command line. [Deployment validator](../src/Vergil.Infrastructure/Privilege/TrustedDeploymentValidator.cs) · [Launcher checks](../src/Vergil.Launcher/LauncherSecurity.cpp) · [Pipe transport](../src/Vergil.Infrastructure/Privilege/ElevatedPipeTransport.cs) · [Worker endpoint](../src/Vergil.Elevated/ElevatedPipeServer.cs)

The launcher uses job containment for the worker. Confirmed SFC and DISM servicing may use a controlled breakaway with file-backed output so Windows can continue after the desktop exits. Durable evidence supports reconciliation on restart. A lost connection alone cannot establish completion. [Servicing launcher](../src/Vergil.Elevated/ServicingProcessLauncher.cs) · [Reconciliation](../src/Vergil.Infrastructure/Maintenance/ServicingReconciliation.cs)

For user-visible behavior and exclusions, see [Functionality and local data](OPERATIONS.md). For live verification still required, see [Release evidence and acceptance](RELEASE_STATUS.md).
