using System.Text.Json.Serialization;

namespace Vergil.Core.Messaging;

/// <summary>
/// Defines the strictly allowlisted IPC action names accepted by the WPF host.
/// </summary>
public static class HostBridgeActions
{
    public const string GetMetadata = "app:getMetadata";
    public const string NavigationChanged = "app:navigationChanged";

    public static readonly IReadOnlySet<string> AllowedRequests = new HashSet<string>(StringComparer.Ordinal)
    {
        GetMetadata,
        NavigationChanged
    };
}

/// <summary>
/// Incoming message from the WebView2 frontend to the WPF host.
/// </summary>
public sealed record HostBridgeRequest(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("section")] string? Section = null);

/// <summary>
/// Outgoing typed response sent from the WPF host back to the WebView2 frontend.
/// </summary>
public sealed record HostBridgeResponse(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("payload")] object? Payload = null,
    [property: JsonPropertyName("error")] string? Error = null);
