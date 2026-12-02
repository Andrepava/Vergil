using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Vergil.Core.Privilege;

public enum IpcFrameReadStatus
{
    Ok,
    Disconnected,
    Oversized,
    MalformedLength,
    IncompleteFrame,
    TimedOut,
    Cancelled,
    IoError
}

public sealed record IpcFrameReadResult(
    IpcFrameReadStatus Status,
    string? Payload,
    int DeclaredLength = 0,
    string? Error = null);

public enum IpcFrameWriteStatus
{
    Ok,
    Oversized,
    TimedOut,
    Cancelled,
    IoError
}

public sealed record IpcFrameWriteResult(
    IpcFrameWriteStatus Status,
    string? Error = null,
    bool TransmissionAttempted = false);

/// <summary>
/// Bounded length-prefixed UTF-8 framing protocol shared by Vergil.Desktop and Vergil.Elevated (V-14).
///
/// Wire format: [4-byte little-endian unsigned payload byte length][exact UTF-8 JSON payload bytes]
///
/// Documented message size limits &amp; rationale:
/// - MaxRequestBytes (16 KiB = 16,384 bytes):
///   Typed PrivilegedRequest messages carry an operation name, requestId, HMAC-SHA256 proof,
///   optional drive letter, and optional 32-char hex jobId (~300–600 bytes typical). 16 KiB
///   provides ample headroom while bounding server memory allocation strictly before payload read.
/// - MaxResponseBytes (256 KiB = 262,144 bytes):
///   ElevatedDiagnosticJobStatusPayload carries bounded captured output up to 32,768 chars
///   (~96 KiB UTF-8 + JSON escaping), and AdvancedSensorSnapshotPayload carries multi-GPU/SMART/fan
///   telemetry. 256 KiB matches the named pipe outBufferSize and prevents unbounded client growth.
/// </summary>
public static class PrivilegedIpcFraming
{
    public const int FrameHeaderBytes = 4;
    public const int MaxRequestBytes = 16 * 1024;
    public const int MaxResponseBytes = 256 * 1024;

    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan DefaultServerReadTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultServerWriteTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultClientWriteTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DefaultClientReadTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Writes a length-prefixed UTF-8 frame with explicit byte-limit enforcement and cancellable deadline.
    /// Rejects oversized messages before sending any bytes.
    /// </summary>
    public static async Task<IpcFrameWriteResult> WriteFrameAsync(
        Stream stream,
        string payload,
        int maxPayloadBytes,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (payload is null)
        {
            return new IpcFrameWriteResult(IpcFrameWriteStatus.IoError, "IPC payload is null.", TransmissionAttempted: false);
        }

        int byteCount = Encoding.UTF8.GetByteCount(payload);
        if (byteCount <= 0 || byteCount > maxPayloadBytes)
        {
            return new IpcFrameWriteResult(
                IpcFrameWriteStatus.Oversized,
                $"IPC frame rejected before send: {byteCount} bytes exceeds limit ({maxPayloadBytes} bytes).",
                TransmissionAttempted: false);
        }

        byte[] frame = new byte[FrameHeaderBytes + byteCount];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, FrameHeaderBytes), (uint)byteCount);
        Encoding.UTF8.GetBytes(payload, frame.AsSpan(FrameHeaderBytes));

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            linkedCts.CancelAfter(timeout);
        }

        if (linkedCts.IsCancellationRequested)
        {
            return new IpcFrameWriteResult(
                cancellationToken.IsCancellationRequested ? IpcFrameWriteStatus.Cancelled : IpcFrameWriteStatus.TimedOut,
                "IPC write cancelled before transmission.",
                TransmissionAttempted: false);
        }

        try
        {
            await stream.WriteAsync(frame, linkedCts.Token).ConfigureAwait(false);
            await stream.FlushAsync(linkedCts.Token).ConfigureAwait(false);
            return new IpcFrameWriteResult(IpcFrameWriteStatus.Ok, TransmissionAttempted: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new IpcFrameWriteResult(IpcFrameWriteStatus.Cancelled, "IPC write cancelled during transmission.", TransmissionAttempted: true);
        }
        catch (OperationCanceledException)
        {
            return new IpcFrameWriteResult(IpcFrameWriteStatus.TimedOut, $"IPC write timed out after {timeout.TotalMilliseconds:F0} ms.", TransmissionAttempted: true);
        }
        catch (Exception ex)
        {
            return new IpcFrameWriteResult(IpcFrameWriteStatus.IoError, $"IPC write error: {ex.GetType().Name}", TransmissionAttempted: true);
        }
    }

    /// <summary>
    /// Reads a length-prefixed UTF-8 frame with early size validation (BEFORE allocating the payload buffer)
    /// and a cancellable deadline covering the entire frame reception.
    /// </summary>
    public static async Task<IpcFrameReadResult> ReadFrameAsync(
        Stream stream,
        int maxPayloadBytes,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            linkedCts.CancelAfter(timeout);
        }

        byte[] header = new byte[FrameHeaderBytes];
        try
        {
            int headerRead = await ReadExactOrEofAsync(stream, header, linkedCts.Token).ConfigureAwait(false);
            if (headerRead == 0)
            {
                return new IpcFrameReadResult(IpcFrameReadStatus.Disconnected, null, 0, "Peer disconnected cleanly before next frame.");
            }
            if (headerRead < FrameHeaderBytes)
            {
                return new IpcFrameReadResult(IpcFrameReadStatus.IncompleteFrame, null, 0, $"Incomplete IPC frame header ({headerRead}/{FrameHeaderBytes} bytes).");
            }

            uint declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (declaredLength == 0)
            {
                return new IpcFrameReadResult(IpcFrameReadStatus.MalformedLength, null, 0, "IPC frame rejected: zero-length frame.");
            }
            if (declaredLength > (uint)maxPayloadBytes)
            {
                return new IpcFrameReadResult(
                    IpcFrameReadStatus.Oversized,
                    null,
                    declaredLength > int.MaxValue ? int.MaxValue : (int)declaredLength,
                    $"IPC frame rejected during header inspection: declared length {declaredLength} bytes exceeds limit ({maxPayloadBytes} bytes).");
            }

            // Allocate ONLY after header size validation succeeds.
            byte[] payloadBytes = new byte[(int)declaredLength];
            int payloadRead = await ReadExactOrEofAsync(stream, payloadBytes, linkedCts.Token).ConfigureAwait(false);
            if (payloadRead < payloadBytes.Length)
            {
                return new IpcFrameReadResult(
                    IpcFrameReadStatus.IncompleteFrame,
                    null,
                    (int)declaredLength,
                    $"Incomplete IPC frame payload ({payloadRead}/{declaredLength} bytes).");
            }

            string text;
            try
            {
                text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(payloadBytes);
            }
            catch (DecoderFallbackException)
            {
                return new IpcFrameReadResult(IpcFrameReadStatus.MalformedLength, null, (int)declaredLength, "IPC frame rejected: invalid UTF-8 payload.");
            }

            return new IpcFrameReadResult(IpcFrameReadStatus.Ok, text, (int)declaredLength);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new IpcFrameReadResult(IpcFrameReadStatus.Cancelled, null, 0, "IPC read cancelled.");
        }
        catch (OperationCanceledException)
        {
            return new IpcFrameReadResult(IpcFrameReadStatus.TimedOut, null, 0, $"IPC read timed out after {timeout.TotalMilliseconds:F0} ms.");
        }
        catch (Exception ex)
        {
            return new IpcFrameReadResult(IpcFrameReadStatus.IoError, null, 0, $"IPC read error: {ex.GetType().Name}");
        }
    }

    private static async Task<int> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                break;
            }
            offset += n;
        }
        return offset;
    }
}
