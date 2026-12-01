using System.Text;

namespace Nocturne.Connectors.Core.Services.ResponseCapture;

/// <summary>
/// Keeps a redacted copy of each response a connector receives while the operator has armed its
/// tenant and connector in <see cref="ConnectorResponseCaptureStore"/>.
/// </summary>
/// <remarks>
/// On every connector client, beneath <see cref="LinkLocalGuardHandler"/>, so each response the
/// upstream sent is one capture, a redirect included. When the flow is not a sync
/// (<see cref="ConnectorCall.Current"/>) or its connector is not armed, the response passes through
/// untouched. When it is, the body is buffered so the connector still reads it in full. What is kept
/// is redacted by <see cref="CaptureRedaction"/>.
/// </remarks>
public sealed class ResponseCaptureHandler(ConnectorResponseCaptureStore store) : DelegatingHandler
{
    private static readonly string[] BinaryMediaTypePrefixes =
        ["image/", "audio/", "video/", "font/", "application/octet-stream", "application/pdf", "application/zip"];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);

        if (ConnectorCall.Current is not { } call || !store.TryClaim(call.TenantId, call.ConnectorId))
            return response;

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var body = await ReadBodyAsync(response.Content, mediaType, cancellationToken);

        store.Add(
            call.TenantId,
            call.ConnectorId,
            request.Method.Method,
            request.RequestUri is { } uri ? CaptureRedaction.RedactUrl(uri, call.AccountValues) : string.Empty,
            (int)response.StatusCode,
            mediaType,
            CaptureRedaction.RedactBody(body, mediaType, call.AccountValues));

        return response;
    }

    private static async Task<string> ReadBodyAsync(HttpContent content, string? mediaType, CancellationToken ct)
    {
        await content.LoadIntoBufferAsync(ct);
        var bytes = await content.ReadAsByteArrayAsync(ct);

        return mediaType is not null
            && BinaryMediaTypePrefixes.Any(prefix => mediaType.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            ? $"[{bytes.Length} bytes of {mediaType}, not kept]"
            : Encoding.UTF8.GetString(bytes);
    }
}
