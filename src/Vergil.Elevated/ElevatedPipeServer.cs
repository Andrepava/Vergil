using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Vergil.Core.Privilege;

namespace Vergil.Elevated;

/// <summary>
/// Access-controlled local Named Pipe server for Vergil.Elevated.
/// Enforces:
/// 1. Pipe DACL limited strictly to the launching standard user SID, Administrators, and SYSTEM.
/// 2. Win32 GetNamedPipeClientProcessId verification matching the exact launching desktop PID.
/// 3. Constant-time session token validation and strict operation allowlisting via PrivilegedRequestDispatcher.
/// </summary>
internal sealed class ElevatedPipeServer
{
    private readonly string _pipeName;
    private readonly SecurityIdentifier _callerSid;
    private readonly PrivilegedRequestDispatcher _dispatcher;

    public ElevatedPipeServer(
        string pipeName,
        SecurityIdentifier callerSid,
        PrivilegedRequestDispatcher dispatcher)
    {
        _pipeName = pipeName;
        _callerSid = callerSid;
        _dispatcher = dispatcher;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var pipeSecurity = new PipeSecurity();
        pipeSecurity.AddAccessRule(new PipeAccessRule(_callerSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        pipeSecurity.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        pipeSecurity.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));

        while (!cancellationToken.IsCancellationRequested)
        {
            await using var server = NamedPipeServerStreamAcl.Create(
                pipeName: _pipeName,
                direction: PipeDirection.InOut,
                maxNumberOfServerInstances: 1,
                transmissionMode: PipeTransmissionMode.Byte,
                options: PipeOptions.Asynchronous,
                inBufferSize: PrivilegedRequestValidator.MaxMessageBytes,
                outBufferSize: 256 * 1024,
                pipeSecurity: pipeSecurity);

            try
            {
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            uint clientPid = 0;
            bool pidOk = GetNamedPipeClientProcessId(server.SafePipeHandle.DangerousGetHandle(), out clientPid);
            if (!pidOk)
            {
                server.Disconnect();
                continue;
            }

            try
            {
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true) { AutoFlush = true };

                while (server.IsConnected && !cancellationToken.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line is null)
                    {
                        break;
                    }

                    string responseJson = _dispatcher.HandleRawMessage(line, (int)clientPid);
                    // Always flush the response back to the client even if this request triggered shutdown
                    // (e.g., helper:shutdown or fail-closed initial handshake auth failure).
                    await writer.WriteLineAsync(responseJson).ConfigureAwait(false);
                    await writer.FlushAsync().ConfigureAwait(false);

                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Client disconnected or transient pipe error; loop cleanly until shutdown.
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);
}
