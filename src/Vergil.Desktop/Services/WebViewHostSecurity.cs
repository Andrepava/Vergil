using System.Text.Json;
using Vergil.Core.Contracts;
using Vergil.Core.Messaging;

namespace Vergil.Desktop.Services;

/// <summary>
/// Enforces origin validation, URI allowlisting, and strict typed message dispatch
/// between the local WebView2 frontend and the WPF desktop host.
/// </summary>
public sealed class WebViewHostSecurity
{
    public const string VirtualHostName = "app.vergil.local";
    public const string AllowedOriginPrefix = "https://app.vergil.local/";
    public const string EntryPointUrl = "https://app.vergil.local/index.html";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IApplicationMetadataProvider _metadataProvider;

    public WebViewHostSecurity(IApplicationMetadataProvider metadataProvider)
    {
        _metadataProvider = metadataProvider;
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

    public string HandleWebMessage(string? sourceUri, string rawJson)
    {
        if (!IsAllowedMessageOrigin(sourceUri))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: "unknown",
                Ok: false,
                Error: "Message rejected: untrusted origin."));
        }

        HostBridgeRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<HostBridgeRequest>(rawJson, SerializerOptions);
        }
        catch (JsonException)
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: "unknown",
                Ok: false,
                Error: "Message rejected: invalid JSON payload."));
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Action) || !HostBridgeActions.AllowedRequests.Contains(request.Action))
        {
            return SerializeResponse(new HostBridgeResponse(
                Action: request?.Action ?? "unknown",
                Ok: false,
                Error: "Action rejected: unsupported or unauthorized host action."));
        }

        return request.Action switch
        {
            HostBridgeActions.GetMetadata => SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.GetMetadata,
                Ok: true,
                Payload: _metadataProvider.GetApplicationMetadata())),

            HostBridgeActions.NavigationChanged => SerializeResponse(new HostBridgeResponse(
                Action: HostBridgeActions.NavigationChanged,
                Ok: true,
                Payload: new { section = request.Section ?? "dashboard" })),

            _ => SerializeResponse(new HostBridgeResponse(
                Action: request.Action,
                Ok: false,
                Error: "Action rejected."))
        };
    }

    private static string SerializeResponse(HostBridgeResponse response) =>
        JsonSerializer.Serialize(response, SerializerOptions);
}
