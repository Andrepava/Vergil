using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Vergil.Core.Privilege;

namespace Vergil.Elevated;

internal interface IPipeClientIdentityVerifier
{
    bool VerifyConnectedClient(int clientPid, out string? failureReason);
}

/// <summary>
/// Verifies the connected named-pipe client process identity against the expected desktop PID,
/// process creation time (preventing PID reuse), expected executable image path, and user SID (V-13).
/// </summary>
internal sealed class WindowsPipeClientIdentityVerifier : IPipeClientIdentityVerifier
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenUserClass = 1;

    private readonly int _expectedCallerPid;
    private readonly ulong? _expectedCallerCreationTime100ns;
    private readonly string? _expectedCallerImagePath;
    private readonly SecurityIdentifier _expectedCallerSid;

    public WindowsPipeClientIdentityVerifier(
        int expectedCallerPid,
        SecurityIdentifier expectedCallerSid,
        ulong? expectedCallerCreationTime100ns = null,
        string? expectedCallerImagePath = null)
    {
        _expectedCallerPid = expectedCallerPid;
        _expectedCallerSid = expectedCallerSid;
        _expectedCallerCreationTime100ns = expectedCallerCreationTime100ns;
        _expectedCallerImagePath = expectedCallerImagePath;
    }

    public bool VerifyConnectedClient(int clientPid, out string? failureReason)
    {
        failureReason = null;
        if (clientPid <= 0 || clientPid != _expectedCallerPid)
        {
            failureReason = "Connected pipe client PID does not match launching desktop PID.";
            return false;
        }

        // If no extended process-provenance constraints were configured (e.g., loopback unit tests),
        // exact PID match suffices.
        if (!_expectedCallerCreationTime100ns.HasValue && string.IsNullOrWhiteSpace(_expectedCallerImagePath))
        {
            return true;
        }

        IntPtr hProc = OpenProcess(ProcessQueryLimitedInformation, false, (uint)clientPid);
        if (hProc == IntPtr.Zero)
        {
            failureReason = "Unable to open connected client process for identity verification.";
            return false;
        }

        try
        {
            if (_expectedCallerCreationTime100ns.HasValue)
            {
                if (!GetProcessTimes(hProc, out System.Runtime.InteropServices.ComTypes.FILETIME creation, out _, out _, out _))
                {
                    failureReason = "Unable to query connected client process creation time.";
                    return false;
                }

                ulong actualCtime = (((ulong)unchecked((uint)creation.dwHighDateTime)) << 32) | unchecked((uint)creation.dwLowDateTime);
                if (actualCtime != _expectedCallerCreationTime100ns.Value)
                {
                    failureReason = "Connected client process creation time mismatch (possible PID reuse).";
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(_expectedCallerImagePath))
            {
                char[] buf = new char[1024];
                uint len = (uint)buf.Length;
                if (!QueryFullProcessImageNameW(hProc, 0, buf, ref len) || len == 0)
                {
                    failureReason = "Unable to query connected client executable image path.";
                    return false;
                }

                string actualPath = Path.GetFullPath(new string(buf, 0, (int)len));
                string expectedPath = Path.GetFullPath(_expectedCallerImagePath);
                if (!actualPath.Equals(expectedPath, StringComparison.OrdinalIgnoreCase))
                {
                    failureReason = "Connected client executable image does not match installed Vergil.Desktop.exe.";
                    return false;
                }
            }

            if (!VerifyProcessUserSid(hProc, _expectedCallerSid))
            {
                failureReason = "Connected client process user SID does not match authorized caller SID.";
                return false;
            }

            return true;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static bool VerifyProcessUserSid(IntPtr hProcess, SecurityIdentifier expectedSid)
    {
        if (!OpenProcessToken(hProcess, TokenQuery, out IntPtr tokenHandle) || tokenHandle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            _ = GetTokenInformation(tokenHandle, TokenUserClass, IntPtr.Zero, 0, out uint needed);
            if (needed == 0 || needed > 4096)
            {
                return false;
            }

            IntPtr buf = Marshal.AllocHGlobal(checked((int)needed));
            try
            {
                if (!GetTokenInformation(tokenHandle, TokenUserClass, buf, needed, out _))
                {
                    return false;
                }

                IntPtr sidPtr = Marshal.ReadIntPtr(buf);
                if (sidPtr == IntPtr.Zero)
                {
                    return false;
                }

                var actualSid = new SecurityIdentifier(sidPtr);
                return actualSid.Equals(expectedSid);
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            CloseHandle(tokenHandle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        IntPtr hProcess,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpCreationTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpExitTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpKernelTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpUserTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInfoClass, IntPtr tokenInfo, uint tokenInfoLen, out uint returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}

/// <summary>
/// Access-controlled, bounded, deadline-enforcing local Named Pipe server for Vergil.Elevated (V-13, V-14).
/// Enforces:
/// 1. Pipe DACL limited strictly to the launching standard user SID, Administrators, and SYSTEM.
/// 2. Early peer verification (GetNamedPipeClientProcessId + process identity verifier) BEFORE reading any request bytes.
/// 3. Bounded length-prefixed framing (MaxRequestBytes = 16 KiB, MaxResponseBytes = 256 KiB) rejecting oversized
///    frames during header inspection before payload allocation.
/// 4. Explicit cancellable read and write deadlines so stalled or incomplete peers never occupy the server indefinitely.
/// </summary>
internal sealed class ElevatedPipeServer
{
    private readonly string _pipeName;
    private readonly SecurityIdentifier _callerSid;
    private readonly PrivilegedRequestDispatcher _dispatcher;
    private readonly IPipeClientIdentityVerifier _clientIdentityVerifier;
    private readonly TimeSpan _readTimeout;
    private readonly TimeSpan _writeTimeout;

    public ElevatedPipeServer(
        string pipeName,
        SecurityIdentifier callerSid,
        PrivilegedRequestDispatcher dispatcher,
        IPipeClientIdentityVerifier? clientIdentityVerifier = null,
        TimeSpan? readTimeout = null,
        TimeSpan? writeTimeout = null)
    {
        _pipeName = pipeName;
        _callerSid = callerSid;
        _dispatcher = dispatcher;
        _clientIdentityVerifier = clientIdentityVerifier
            ?? new WindowsPipeClientIdentityVerifier(dispatcher.ExpectedCallerPid, callerSid);
        _readTimeout = readTimeout ?? PrivilegedIpcFraming.DefaultServerReadTimeout;
        _writeTimeout = writeTimeout ?? PrivilegedIpcFraming.DefaultServerWriteTimeout;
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
                inBufferSize: PrivilegedIpcFraming.MaxRequestBytes + PrivilegedIpcFraming.FrameHeaderBytes,
                outBufferSize: PrivilegedIpcFraming.MaxResponseBytes + PrivilegedIpcFraming.FrameHeaderBytes,
                pipeSecurity: pipeSecurity);

            try
            {
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            // V-13 & V-14: Verify peer PID and process identity IMMEDIATELY before reading a single byte.
            bool pidOk = GetNamedPipeClientProcessId(server.SafePipeHandle.DangerousGetHandle(), out uint clientPid);
            if (!pidOk || !_clientIdentityVerifier.VerifyConnectedClient(unchecked((int)clientPid), out _))
            {
                try { server.Disconnect(); } catch { }
                continue;
            }

            try
            {
                while (server.IsConnected && !cancellationToken.IsCancellationRequested)
                {
                    IpcFrameReadResult readResult = await PrivilegedIpcFraming.ReadFrameAsync(
                        server,
                        PrivilegedIpcFraming.MaxRequestBytes,
                        _readTimeout,
                        cancellationToken).ConfigureAwait(false);

                    if (readResult.Status == IpcFrameReadStatus.Disconnected)
                    {
                        break;
                    }

                    if (readResult.Status == IpcFrameReadStatus.Cancelled)
                    {
                        break;
                    }

                    if (readResult.Status != IpcFrameReadStatus.Ok || readResult.Payload is null)
                    {
                        // Oversized, malformed, incomplete, or timed-out frame: disconnect immediately
                        // without allocating excess memory or allowing a stalled peer to hold the server.
                        break;
                    }

                    string responseJson = _dispatcher.HandleRawMessage(readResult.Payload, unchecked((int)clientPid));

                    // Always attempt bounded response flush even if this request triggered shutdown
                    // (e.g., helper:shutdown or fail-closed initial handshake auth failure).
                    IpcFrameWriteResult writeResult = await PrivilegedIpcFraming.WriteFrameAsync(
                        server,
                        responseJson,
                        PrivilegedIpcFraming.MaxResponseBytes,
                        _writeTimeout,
                        CancellationToken.None).ConfigureAwait(false);

                    if (writeResult.Status != IpcFrameWriteStatus.Ok)
                    {
                        break;
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        // Give the legitimate peer a brief bounded window to read the final response
                        // (e.g., helper:shutdown or auth rejection) before DisconnectNamedPipe drops unread bytes.
                        await WaitBrieflyForClientDrainAsync(server, TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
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
            finally
            {
                try
                {
                    if (server.IsConnected)
                    {
                        server.Disconnect();
                    }
                }
                catch
                {
                }
            }
        }
    }

    private static async Task WaitBrieflyForClientDrainAsync(NamedPipeServerStream server, TimeSpan maxWait)
    {
        try
        {
            using var drainCts = new CancellationTokenSource(maxWait);
            byte[] eofProbe = new byte[1];
            // Normal clients close the pipe immediately after reading our response, yielding 0 bytes (EOF) right away.
            _ = await server.ReadAsync(eofProbe, drainCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Bounded deadline reached or pipe already closed.
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);
}
