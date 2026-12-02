using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vergil.Core.Contracts;
using Vergil.Core.Privilege;

namespace Vergil.Infrastructure.Privilege;

public sealed record PipeServerIdentityCheckResult(
    bool IsVerified,
    int ServerPid,
    string? FailureReason = null);

public interface IPipeServerIdentityVerifier
{
    PipeServerIdentityCheckResult VerifyConnectedServer(
        NamedPipeClientStream clientStream,
        int? expectedPinnedServerPid);
}

/// <summary>
/// Verifies the server endpoint of a connected named pipe BEFORE the client transmits any bytes (V-13):
/// 1. Reads the kernel pipe object's OWNER_SECURITY_INFORMATION and requires the owner SID to be
///    trusted (Administrators or SYSTEM in production; configurable for unprivileged loopback tests).
/// 2. Queries GetNamedPipeServerProcessId and enforces session PID pinning (rejects mid-session changes).
/// 3. When OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION) is permitted (e.g., split-token UAC),
///    verifies the server process image path matches the expected trusted Vergil.Elevated.exe binary.
///    Under alternate-administrator UAC where cross-account OpenProcess returns ACCESS_DENIED,
///    the pipe owner SID check (Administrators/SYSTEM) + mutual HMAC-SHA256 ServerAuthProof
///    establish server authenticity without breaking alternate-admin elevation.
/// </summary>
public sealed class WindowsPipeServerIdentityVerifier : IPipeServerIdentityVerifier
{
    private const uint SeKernelObject = 6;
    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorAccessDenied = 5;

    private readonly IReadOnlySet<string> _allowedOwnerSids;
    private readonly string? _expectedServerImagePath;
    private readonly bool _rejectSameProcessAsServer;

    public WindowsPipeServerIdentityVerifier(
        string? expectedServerImagePath = null,
        IReadOnlySet<string>? allowedOwnerSids = null,
        bool rejectSameProcessAsServer = true)
    {
        _expectedServerImagePath = expectedServerImagePath;
        _allowedOwnerSids = allowedOwnerSids ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            TrustedPrincipalPolicy.BuiltinAdministratorsSid,
            TrustedPrincipalPolicy.LocalSystemSid
        };
        _rejectSameProcessAsServer = rejectSameProcessAsServer;
    }

    public PipeServerIdentityCheckResult VerifyConnectedServer(
        NamedPipeClientStream clientStream,
        int? expectedPinnedServerPid)
    {
        IntPtr pipeHandle = clientStream.SafePipeHandle.DangerousGetHandle();

        if (!TryGetKernelObjectOwnerSid(pipeHandle, out string? ownerSid) || string.IsNullOrWhiteSpace(ownerSid))
        {
            return new PipeServerIdentityCheckResult(false, 0, "Unable to query named pipe server owner SID.");
        }

        if (!_allowedOwnerSids.Contains(ownerSid))
        {
            return new PipeServerIdentityCheckResult(
                false,
                0,
                $"Named pipe owner SID '{ownerSid}' is not an authorized elevated server principal.");
        }

        if (!GetNamedPipeServerProcessId(pipeHandle, out uint rawServerPid) || rawServerPid == 0)
        {
            int err = Marshal.GetLastWin32Error();
            return new PipeServerIdentityCheckResult(false, 0, $"GetNamedPipeServerProcessId failed (Win32 error {err}).");
        }

        int serverPid = unchecked((int)rawServerPid);
        if (_rejectSameProcessAsServer && serverPid == Environment.ProcessId)
        {
            return new PipeServerIdentityCheckResult(false, serverPid, "Named pipe server PID unexpectedly matches the standard-user desktop PID.");
        }

        if (expectedPinnedServerPid.HasValue && serverPid != expectedPinnedServerPid.Value)
        {
            return new PipeServerIdentityCheckResult(
                false,
                serverPid,
                $"Named pipe server PID changed unexpectedly ({serverPid} != expected {expectedPinnedServerPid.Value}).");
        }

        if (!string.IsNullOrWhiteSpace(_expectedServerImagePath))
        {
            IntPtr hProc = OpenProcess(ProcessQueryLimitedInformation, false, rawServerPid);
            if (hProc == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != ErrorAccessDenied)
                {
                    return new PipeServerIdentityCheckResult(
                        false,
                        serverPid,
                        $"Unable to inspect server process {serverPid} (Win32 error {err}).");
                }
                // ERROR_ACCESS_DENIED is expected when elevated under an alternate administrator account;
                // owner SID check above + mutual HMAC ServerAuthProof still verify server provenance.
            }
            else
            {
                try
                {
                    char[] buf = new char[1024];
                    uint len = (uint)buf.Length;
                    if (!QueryFullProcessImageNameW(hProc, 0, buf, ref len) || len == 0)
                    {
                        return new PipeServerIdentityCheckResult(false, serverPid, "Unable to query server process executable image path.");
                    }

                    string actualPath = Path.GetFullPath(new string(buf, 0, (int)len));
                    string expectedPath = Path.GetFullPath(_expectedServerImagePath);
                    if (!actualPath.Equals(expectedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return new PipeServerIdentityCheckResult(
                            false,
                            serverPid,
                            $"Named pipe server executable mismatch (unexpected peer '{Path.GetFileName(actualPath)}').");
                    }
                }
                finally
                {
                    CloseHandle(hProc);
                }
            }
        }

        return new PipeServerIdentityCheckResult(true, serverPid);
    }

    private static bool TryGetKernelObjectOwnerSid(IntPtr handle, out string? ownerSid)
    {
        ownerSid = null;
        IntPtr sd = IntPtr.Zero;
        try
        {
            uint status = GetSecurityInfo(
                handle,
                SeKernelObject,
                OwnerSecurityInformation,
                out IntPtr ownerSidPtr,
                out _,
                out _,
                out _,
                out sd);

            if (status != 0 || ownerSidPtr == IntPtr.Zero)
            {
                return false;
            }

            ownerSid = new SecurityIdentifier(ownerSidPtr).Value;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (sd != IntPtr.Zero)
            {
                LocalFree(sd);
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint serverProcessId);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetSecurityInfo(
        IntPtr handle,
        uint objectType,
        uint securityInfo,
        out IntPtr ppsidOwner,
        out IntPtr ppsidGroup,
        out IntPtr ppDacl,
        out IntPtr ppSacl,
        out IntPtr ppSecurityDescriptor);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}

public sealed record PipeExchangeResult(
    bool Succeeded,
    PrivilegedResponse? Response,
    int VerifiedServerPid,
    string? FailureStage,
    string? RequestId = null,
    bool RequestTransmissionAttempted = false);

/// <summary>
/// Bounded, mutually authenticated, cancellable Named Pipe exchange client (V-13, V-14, R-011A-03).
/// Enforces early server identity verification, HMAC-SHA256 request signing, bounded framed I/O,
/// explicit connect/write/read deadlines, transmission-phase tracking, and strict response correlation
/// (RequestId, Operation, pinned ServerPid, and constant-time ServerAuthProof).
/// </summary>
public static class ElevatedPipeTransport
{
    private static readonly JsonSerializerOptions PayloadDeserializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<PipeExchangeResult> SendRequestAsync(
        string pipeName,
        string sessionSecret,
        string operation,
        IPipeServerIdentityVerifier serverIdentityVerifier,
        int? pinnedServerPid = null,
        bool allowActiveGpuPolling = false,
        bool includeMotherboardFans = false,
        string? volumeLetter = null,
        string? jobId = null,
        string? explicitRequestId = null,
        TimeSpan? connectTimeout = null,
        TimeSpan? writeTimeout = null,
        TimeSpan? readTimeout = null,
        CancellationToken cancellationToken = default,
        string? targetOperation = null,
        string? targetRequestId = null)
    {
        string requestId = string.IsNullOrWhiteSpace(explicitRequestId)
            ? Guid.NewGuid().ToString("N")
            : explicitRequestId;

        if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(sessionSecret))
        {
            return new PipeExchangeResult(false, null, 0, "ipc-setup: pipe or session state not initialized", requestId, RequestTransmissionAttempted: false);
        }

        TimeSpan effectiveConnect = connectTimeout ?? PrivilegedIpcFraming.DefaultConnectTimeout;
        TimeSpan effectiveWrite = writeTimeout ?? PrivilegedIpcFraming.DefaultClientWriteTimeout;
        TimeSpan effectiveRead = readTimeout ?? PrivilegedIpcFraming.DefaultClientReadTimeout;
        bool transmissionAttempted = false;

        try
        {
            await using var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connectCts.CancelAfter(effectiveConnect);
                try
                {
                    await client.ConnectAsync(connectCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return new PipeExchangeResult(false, null, 0, "pipe-connect: cancelled", requestId, RequestTransmissionAttempted: false);
                }
                catch (OperationCanceledException)
                {
                    return new PipeExchangeResult(false, null, 0, "pipe-connect: timed out waiting for Vergil.Elevated pipe server", requestId, RequestTransmissionAttempted: false);
                }
                catch (TimeoutException)
                {
                    return new PipeExchangeResult(false, null, 0, "pipe-connect: timed out waiting for Vergil.Elevated pipe server", requestId, RequestTransmissionAttempted: false);
                }
                catch (UnauthorizedAccessException)
                {
                    return new PipeExchangeResult(false, null, 0, "pipe-connect: access denied opening Vergil.Elevated named pipe", requestId, RequestTransmissionAttempted: false);
                }
            }

            // V-13: Verify server endpoint identity BEFORE sending any bytes!
            PipeServerIdentityCheckResult serverCheck = serverIdentityVerifier.VerifyConnectedServer(client, pinnedServerPid);
            if (!serverCheck.IsVerified)
            {
                return new PipeExchangeResult(
                    false,
                    null,
                    serverCheck.ServerPid,
                    $"ipc-server-identity: {serverCheck.FailureReason ?? "unexpected named pipe server"}",
                    requestId,
                    RequestTransmissionAttempted: false);
            }

            PrivilegedRequest req = PrivilegedIpcAuthenticator.CreateSignedRequest(
                sessionSecret: sessionSecret,
                operation: operation,
                requestId: requestId,
                allowActiveGpuPolling: allowActiveGpuPolling,
                includeMotherboardFans: includeMotherboardFans,
                volumeLetter: volumeLetter,
                jobId: jobId,
                targetOperation: targetOperation,
                targetRequestId: targetRequestId);

            string reqJson = JsonSerializer.Serialize(req, PrivilegedJson.SerializerOptions);

            // V-14 & R-011A-03: Bounded write with explicit deadline & transmission-phase tracking.
            IpcFrameWriteResult writeRes = await PrivilegedIpcFraming.WriteFrameAsync(
                client,
                reqJson,
                PrivilegedIpcFraming.MaxRequestBytes,
                effectiveWrite,
                cancellationToken).ConfigureAwait(false);

            transmissionAttempted = writeRes.TransmissionAttempted;

            if (writeRes.Status != IpcFrameWriteStatus.Ok)
            {
                return new PipeExchangeResult(
                    false,
                    null,
                    serverCheck.ServerPid,
                    $"ipc-write({writeRes.Status}): {writeRes.Error}",
                    requestId,
                    RequestTransmissionAttempted: transmissionAttempted);
            }

            // V-14: Bounded read with header-level size rejection BEFORE payload allocation & explicit deadline.
            IpcFrameReadResult readRes = await PrivilegedIpcFraming.ReadFrameAsync(
                client,
                PrivilegedIpcFraming.MaxResponseBytes,
                effectiveRead,
                cancellationToken).ConfigureAwait(false);

            if (readRes.Status != IpcFrameReadStatus.Ok || string.IsNullOrWhiteSpace(readRes.Payload))
            {
                return new PipeExchangeResult(
                    false,
                    null,
                    serverCheck.ServerPid,
                    $"ipc-read({readRes.Status}): {readRes.Error ?? "no response from server"}",
                    requestId,
                    RequestTransmissionAttempted: true);
            }

            PrivilegedResponse? response;
            try
            {
                response = JsonSerializer.Deserialize<PrivilegedResponse>(readRes.Payload, PrivilegedJson.DeserializerOptions);
            }
            catch (JsonException)
            {
                return new PipeExchangeResult(false, null, serverCheck.ServerPid, "ipc-protocol: malformed JSON response", requestId, RequestTransmissionAttempted: true);
            }

            if (response is null)
            {
                return new PipeExchangeResult(false, null, serverCheck.ServerPid, "ipc-protocol: null IPC response", requestId, RequestTransmissionAttempted: true);
            }

            // V-13: Verify mutual response correlation & server HMAC proof!
            if (response.Ok)
            {
                if (!PrivilegedIpcAuthenticator.VerifyResponseProof(
                        sessionSecret,
                        response,
                        expectedOperation: operation,
                        expectedRequestId: requestId,
                        expectedServerPid: serverCheck.ServerPid))
                {
                    return new PipeExchangeResult(
                        false,
                        null,
                        serverCheck.ServerPid,
                        "ipc-auth: response failed correlation (requestId, operation, serverPid) or server HMAC verification",
                        requestId,
                        RequestTransmissionAttempted: true);
                }
            }
            else
            {
                bool errorProofValid = PrivilegedIpcAuthenticator.VerifyResponseProof(
                    sessionSecret,
                    response,
                    expectedOperation: response.Operation,
                    expectedRequestId: response.RequestId ?? string.Empty,
                    expectedServerPid: serverCheck.ServerPid);

                if (!errorProofValid)
                {
                    return new PipeExchangeResult(
                        false,
                        null,
                        serverCheck.ServerPid,
                        "ipc-auth: error response failed server HMAC authentication",
                        requestId,
                        RequestTransmissionAttempted: true);
                }

                if (response.RequestId is not null && !string.Equals(response.RequestId, requestId, StringComparison.Ordinal))
                {
                    return new PipeExchangeResult(
                        false,
                        null,
                        serverCheck.ServerPid,
                        "ipc-correlation: mismatched requestId in server error response",
                        requestId,
                        RequestTransmissionAttempted: true);
                }

                if (!string.Equals(response.Operation, "unknown", StringComparison.Ordinal)
                    && !string.Equals(response.Operation, operation, StringComparison.Ordinal))
                {
                    return new PipeExchangeResult(
                        false,
                        null,
                        serverCheck.ServerPid,
                        "ipc-correlation: mismatched operation in server error response",
                        requestId,
                        RequestTransmissionAttempted: true);
                }
            }

            return new PipeExchangeResult(true, response, serverCheck.ServerPid, null, requestId, RequestTransmissionAttempted: true);
        }
        catch (OperationCanceledException)
        {
            return new PipeExchangeResult(false, null, 0, "ipc-protocol: cancelled", requestId, RequestTransmissionAttempted: transmissionAttempted);
        }
        catch (Exception ex)
        {
            return new PipeExchangeResult(false, null, 0, $"ipc-protocol: {ex.GetType().Name}", requestId, RequestTransmissionAttempted: transmissionAttempted);
        }
    }

    /// <summary>
    /// Classifies a mutating-operation startup exchange strictly into NotStarted, Started, or Indeterminate (R-011A-03 / R-011A-03-R2).
    /// Conservative rule:
    /// - Any failure strictly BEFORE request transmission began -> NotStarted.
    /// - An authenticated, strictly correlated negative response (Ok=false) proves NotStarted ONLY when the signed
    ///   ExecutionDisposition is explicitly PrivilegedExecutionDisposition.NotDispatched AND RequestId, Operation,
    ///   and ServerPid all match exactly (free-text error messages are NEVER trusted as proof of non-execution).
    /// - Any negative response with Unknown/Indeterminate/Accepted disposition, missing or mismatched correlation,
    ///   duplicate-request rejection, post-dispatch handler exception, or post-acceptance serialization error -> Indeterminate.
    /// - An authenticated, strictly correlated response with Ok=true and valid payload -> Started.
    /// - Any uncertain partial write, lost/timed-out/malformed/unauthenticated/mismatched response AFTER
    ///   transmission may have begun -> Indeterminate (execution cannot be excluded; never retry automatically).
    /// </summary>
    public static PrivilegedOperationStartResult ClassifyScopedMutationStartExchange(
        string operation,
        string requestId,
        DateTimeOffset attemptedAtUtc,
        PipeExchangeResult exchange,
        IElevatedScopedOperationSession? session,
        out bool shouldDisposeSession)
    {
        shouldDisposeSession = true;

        // 1. Failure established strictly BEFORE any request bytes were written -> NotStarted.
        if (!exchange.RequestTransmissionAttempted)
        {
            return new PrivilegedOperationStartResult(
                Outcome: PrivilegedOperationStartOutcome.NotStarted,
                Operation: operation,
                RequestId: requestId,
                AttemptedAtUtc: attemptedAtUtc,
                Session: null,
                Payload: null,
                Error: exchange.FailureStage ?? "Failed to dispatch privileged operation before request transmission.",
                RequestTransmissionAttempted: false);
        }

        // 2. Transmission was attempted (or completed), but no authenticated correlated response arrived -> Indeterminate!
        if (!exchange.Succeeded || exchange.Response is null)
        {
            return new PrivilegedOperationStartResult(
                Outcome: PrivilegedOperationStartOutcome.Indeterminate,
                Operation: operation,
                RequestId: requestId,
                AttemptedAtUtc: attemptedAtUtc,
                Session: null,
                Payload: null,
                Error: $"Privileged operation startup is indeterminate after request transmission ({exchange.FailureStage ?? "unconfirmed response"}). The operation may already be running in the background and was NOT retried.",
                RequestTransmissionAttempted: true);
        }

        bool strictlyCorrelated =
            !string.IsNullOrWhiteSpace(requestId)
            && !string.IsNullOrWhiteSpace(operation)
            && string.Equals(exchange.Response.RequestId, requestId, StringComparison.Ordinal)
            && string.Equals(exchange.Response.Operation, operation, StringComparison.Ordinal)
            && exchange.Response.ServerPid.HasValue
            && exchange.Response.ServerPid.Value > 0
            && (exchange.VerifiedServerPid <= 0 || exchange.Response.ServerPid.Value == exchange.VerifiedServerPid);

        // 3. Authenticated negative response (Ok=false):
        //    Response authenticity and non-execution certainty are separate properties (R-011A-03-R2).
        //    Classify as NotStarted ONLY when strictly correlated AND cryptographically signed as NotDispatched.
        if (!exchange.Response.Ok)
        {
            if (strictlyCorrelated
                && exchange.Response.ExecutionDisposition == PrivilegedExecutionDisposition.NotDispatched)
            {
                return new PrivilegedOperationStartResult(
                    Outcome: PrivilegedOperationStartOutcome.NotStarted,
                    Operation: operation,
                    RequestId: requestId,
                    AttemptedAtUtc: attemptedAtUtc,
                    Session: null,
                    Payload: null,
                    Error: exchange.Response.Error ?? "Vergil.Elevated rejected the privileged operation before execution.",
                    RequestTransmissionAttempted: true);
            }

            string ambiguityDetail = !strictlyCorrelated
                ? "missing or mismatched response correlation (requestId/operation/serverPid)"
                : $"execution disposition is '{exchange.Response.ExecutionDisposition}'";

            return new PrivilegedOperationStartResult(
                Outcome: PrivilegedOperationStartOutcome.Indeterminate,
                Operation: operation,
                RequestId: requestId,
                AttemptedAtUtc: attemptedAtUtc,
                Session: null,
                Payload: null,
                Error: $"Privileged operation returned an error whose execution state cannot be excluded ({ambiguityDetail}): {exchange.Response.Error ?? "unspecified error"}. The operation may still be running in the background and was NOT retried.",
                RequestTransmissionAttempted: true);
        }

        // 4. Authenticated server confirmed Ok=true; enforce strict correlation and parse payload carefully.
        if (!strictlyCorrelated)
        {
            return new PrivilegedOperationStartResult(
                Outcome: PrivilegedOperationStartOutcome.Indeterminate,
                Operation: operation,
                RequestId: requestId,
                AttemptedAtUtc: attemptedAtUtc,
                Session: null,
                Payload: null,
                Error: "Vergil.Elevated returned Ok=true with missing or mismatched correlation; operation may still be running in the background.",
                RequestTransmissionAttempted: true);
        }

        if (string.IsNullOrWhiteSpace(exchange.Response.PayloadJson))
        {
            return new PrivilegedOperationStartResult(
                Outcome: PrivilegedOperationStartOutcome.Indeterminate,
                Operation: operation,
                RequestId: requestId,
                AttemptedAtUtc: attemptedAtUtc,
                Session: null,
                Payload: null,
                Error: "Vergil.Elevated acknowledged startup without a job payload; operation may still be running in the background.",
                RequestTransmissionAttempted: true);
        }

        try
        {
            ElevatedDiagnosticJobStartPayload? payload = JsonSerializer.Deserialize<ElevatedDiagnosticJobStartPayload>(
                exchange.Response.PayloadJson,
                PayloadDeserializerOptions);

            if (payload is null || string.IsNullOrWhiteSpace(payload.JobId))
            {
                return new PrivilegedOperationStartResult(
                    Outcome: PrivilegedOperationStartOutcome.Indeterminate,
                    Operation: operation,
                    RequestId: requestId,
                    AttemptedAtUtc: attemptedAtUtc,
                    Session: null,
                    Payload: null,
                    Error: "Vergil.Elevated acknowledged startup but job identifier could not be parsed; operation may still be running in the background.",
                    RequestTransmissionAttempted: true);
            }

            shouldDisposeSession = false;
            return new PrivilegedOperationStartResult(
                Outcome: PrivilegedOperationStartOutcome.Started,
                Operation: operation,
                RequestId: requestId,
                AttemptedAtUtc: attemptedAtUtc,
                Session: session,
                Payload: payload,
                Error: null,
                RequestTransmissionAttempted: true);
        }
        catch (Exception ex)
        {
            return new PrivilegedOperationStartResult(
                Outcome: PrivilegedOperationStartOutcome.Indeterminate,
                Operation: operation,
                RequestId: requestId,
                AttemptedAtUtc: attemptedAtUtc,
                Session: null,
                Payload: null,
                Error: $"Vergil.Elevated acknowledged startup but response payload could not be parsed ({ex.Message}); operation may still be running in the background.",
                RequestTransmissionAttempted: true);
        }
    }
}
