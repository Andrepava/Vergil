using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vergil.Core.Contracts;
using Vergil.Core.Messaging;
using Vergil.Core.Telemetry;

namespace Vergil.Desktop.Services;

/// <summary>
/// Enforces origin validation, URI allowlisting, payload size limits, request rate limiting,
/// and strict typed message dispatch between the local WebView2 frontend and the WPF desktop host.
/// </summary>
public sealed class WebViewHostSecurity
{
    public const string VirtualHostName = "app.vergil.local";
    public const string AllowedOriginPrefix = "https://app.vergil.local/";
    public const string EntryPointUrl = "https://app.vergil.local/index.html";

    public const int MaxIncomingMessageBytes = 4096;
    public const int MaxRequestsPerWindow = 40;
    public static readonly TimeSpan RateLimitWindow = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions DeserializerOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        MaxDepth = 8
    };

    private readonly IApplicationMetadataProvider _metadataProvider;
    private readonly IHardwareMonitoringService? _monitoringService;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _rateSync = new();
    private readonly Queue<DateTimeOffset> _requestTimestamps = new();

    public WebViewHostSecurity(
        IApplicationMetadataProvider metadataProvider,
        IHardwareMonitoringService? monitoringService = null,
        Func<DateTimeOffset>? clock = null)
    {
        _metadataProvider = metadataProvider;
        _monitoringService = monitoringService;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public static bool IsAllowedNavigationUri(string? uriString)
    {
        if (string.IsNullOrWhiteSpace(uriString))
        {
            return false;
        }

        if (!Uri.TryCreate(uriString, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && uri.Host.Equals(VirtualHostName, StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort;
    }

    public static bool IsAllowedMessageOrigin(string? sourceUri) =>
        !string.IsNullOrWhiteSpace(sourceUri)
        && sourceUri.StartsWith(AllowedOriginPrefix, StringComparison.OrdinalIgnoreCase);

    public string SerializeTelemetryPushEvent(TelemetrySnapshotEnvelope snapshot) =>
        SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.TelemetrySnapshotEvent,
            Ok: true,
            Payload: snapshot));

    public string HandleWebMessage(string? sourceUri, string rawJson)
    {
        if (!IsAllowedMessageOrigin(sourceUri))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: "unknown",
                Ok: false,
                Error: "Message rejected: untrusted origin."));
        }

        if (string.IsNullOrWhiteSpace(rawJson) || Encoding.UTF8.GetByteCount(rawJson) > MaxIncomingMessageBytes)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: "unknown",
                Ok: false,
                Error: "Message rejected: payload empty or exceeds maximum allowed size."));
        }

        if (!TryConsumeRateLimitToken())
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: "unknown",
                Ok: false,
                Error: "Message rejected: request frequency limit exceeded."));
        }

        HostBridgeRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<HostBridgeRequest>(rawJson, DeserializerOptions);
        }
        catch (JsonException)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: "unknown",
                Ok: false,
                Error: "Message rejected: invalid JSON payload."));
        }

        if (request is null
            || string.IsNullOrWhiteSpace(request.Action)
            || !HostBridgeActions.AllowedRequests.Contains(request.Action))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: request?.Action ?? "unknown",
                Ok: false,
                Error: "Action rejected: unsupported or unauthorized host action.",
                RequestId: SanitizeRequestId(request?.RequestId)));
        }

        string? requestId = SanitizeRequestId(request.RequestId);

        return request.Action switch
        {
            HostBridgeActions.GetMetadata => SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetMetadata,
                Ok: true,
                Payload: _metadataProvider.GetApplicationMetadata(),
                RequestId: requestId)),

            HostBridgeActions.NavigationChanged => HandleNavigationChanged(request.Section, requestId),

            HostBridgeActions.GetTelemetrySnapshot => HandleGetTelemetrySnapshot(requestId),

            HostBridgeActions.GetTelemetryHistory => HandleGetTelemetryHistory(request.Range, requestId),

            HostBridgeActions.GetProcesses => HandleGetProcesses(requestId),

            _ => SerializeResponse(new HostBridgeResponse(
                Action: request.Action,
                Ok: false,
                Error: "Action rejected.",
                RequestId: requestId))
        };
    }

    private string HandleNavigationChanged(string? section, string? requestId)
    {
        if (string.IsNullOrWhiteSpace(section) || !HostBridgeActions.AllowedSections.Contains(section))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.NavigationChanged,
                Ok: false,
                Error: "Navigation rejected: unrecognized section identifier.",
                RequestId: requestId));
        }

        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.NavigationChanged,
            Ok: true,
            Payload: new { section },
            RequestId: requestId));
    }

    private string HandleGetTelemetrySnapshot(string? requestId)
    {
        if (_monitoringService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetTelemetrySnapshot,
                Ok: false,
                Error: "Monitoring service is not initialized.",
                RequestId: requestId));
        }

        TelemetrySnapshotEnvelope? snapshot = _monitoringService.GetLatestSnapshot();
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.GetTelemetrySnapshot,
            Ok: true,
            Payload: snapshot,
            RequestId: requestId));
    }

    private string HandleGetTelemetryHistory(string? range, string? requestId)
    {
        if (_monitoringService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetTelemetryHistory,
                Ok: false,
                Error: "Monitoring service is not initialized.",
                RequestId: requestId));
        }

        string normalized = (range ?? string.Empty).Trim().ToLowerInvariant();
        if (!HostBridgeActions.AllowedHistoryRanges.Contains(normalized))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetTelemetryHistory,
                Ok: false,
                Error: "History request rejected: invalid range parameter.",
                RequestId: requestId));
        }

        TelemetryHistoryResponse history = _monitoringService.GetHistory(normalized);
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.GetTelemetryHistory,
            Ok: true,
            Payload: history,
            RequestId: requestId));
    }

    private string HandleGetProcesses(string? requestId)
    {
        if (_monitoringService is null)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetProcesses,
                Ok: false,
                Error: "Monitoring service is not initialized.",
                RequestId: requestId));
        }

        ProcessTelemetry? processes = _monitoringService.GetLatestProcesses();
        return SerializeResponse(new HostBridgeResponse(
            Action: HostBridgeActions.GetProcesses,
            Ok: true,
            Payload: processes,
            RequestId: requestId));
    }

    private bool TryConsumeRateLimitToken()
    {
        DateTimeOffset now = _clock();
        DateTimeOffset cutoff = now - RateLimitWindow;

        lock (_rateSync)
        {
            while (_requestTimestamps.Count > 0 && _requestTimestamps.Peek() < cutoff)
            {
                _requestTimestamps.Dequeue();
            }

            if (_requestTimestamps.Count >= MaxRequestsPerWindow)
            {
                return false;
            }

            _requestTimestamps.Enqueue(now);
            return true;
        }
    }

    private static string? SanitizeRequestId(string? requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 64)
        {
            return null;
        }

        return requestId;
    }

    private static string SerializeResponse(HostBridgeResponse response) =>
        JsonSerializer.Serialize(response, SerializerOptions);
}
