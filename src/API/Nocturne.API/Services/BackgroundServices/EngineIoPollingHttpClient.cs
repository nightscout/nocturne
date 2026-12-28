using System.Net.Http.Headers;
using SocketIOClient.Protocol.Http;
using HttpRequest = SocketIOClient.Protocol.Http.HttpRequest;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// SocketIOClient's polling transport, sending through <paramref name="http"/>, with an answer that is
/// not a success, or a poll answered with something other than Engine.IO packets, failing the request.
/// </summary>
/// <remarks>
/// The library's own client hands every answer to the Engine.IO parser whatever its status, and its
/// polling loop polls again as soon as an answer arrives. A site that has forgotten the session, as
/// after a restart, answers each poll of it 400, so the loop polls as fast as the site answers and
/// the client still reads as connected. A parking or maintenance page served with 200, or a proxy that
/// answers 204, does the same. A failed poll ends the loop and disconnects the client, and a failed
/// handshake fails the connect at once.
/// </remarks>
internal sealed class EngineIoPollingHttpClient(HttpClient http) : IHttpClient
{
    /// <summary>Unused, as by the library's own client: the <see cref="HttpClient"/> holds the timeout.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    public void SetDefaultHeader(string name, string value) =>
        http.DefaultRequestHeaders.TryAddWithoutValidation(name, value);

    public async Task<IHttpResponse> SendAsync(HttpRequest req, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(new HttpMethod(req.Method.ToString()), req.Uri)
        {
            Content = req.BodyType switch
            {
                RequestBodyType.Text => new StringContent(req.BodyText ?? string.Empty),
                RequestBodyType.Bytes => new ByteArrayContent(req.BodyBytes ?? []),
                _ => throw new NotSupportedException($"Body type {req.BodyType} is not supported."),
            },
        };

        foreach (var (name, value) in req.Headers)
        {
            if (string.Equals(name, "Content-Type", StringComparison.Ordinal))
                request.Content.Headers.ContentType = new MediaTypeHeaderValue(value);
            else
                request.Headers.Add(name, value);
        }

        var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var status = response.StatusCode;
            response.Dispose();
            throw new HttpRequestException(
                $"The Socket.IO endpoint answered {(int)status}.", inner: null, statusCode: status);
        }

        if (req.Method == RequestMethod.Get && !await CarriesPacketsAsync(response, cancellationToken).ConfigureAwait(false))
        {
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            response.Dispose();
            throw new HttpRequestException(
                $"The Socket.IO endpoint answered a poll with {mediaType ?? "no media type"} that is not Engine.IO.");
        }

        return new SystemHttpResponse(response);
    }

    /// <summary>
    /// Whether the answer to a GET (a handshake or a poll) reads as Engine.IO packets: a body that is
    /// not empty, of the media types Engine.IO answers a GET with, and as text starting with a packet
    /// type (a digit, or <c>b</c> for a binary packet in base64). An answer to a POST is not read:
    /// Engine.IO answers one <c>ok</c> as <c>text/html</c>, and the library does not poll on it.
    /// The body is buffered, so the library reads it again.
    /// </summary>
    private static async Task<bool> CarriesPacketsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var binary = string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase);
        if (!binary && mediaType is not null && !string.Equals(mediaType, "text/plain", StringComparison.OrdinalIgnoreCase))
            return false;

        await response.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return body.Length > 0 && (binary || char.IsAsciiDigit((char)body[0]) || body[0] == (byte)'b');
    }
}
