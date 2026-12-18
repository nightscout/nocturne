using System.Net.Http.Headers;
using SocketIOClient.Protocol.Http;
using HttpRequest = SocketIOClient.Protocol.Http.HttpRequest;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// SocketIOClient's polling transport, sending through <paramref name="http"/>, with an answer that is
/// not a success failing the request.
/// </summary>
/// <remarks>
/// The library's own client hands every answer to the Engine.IO parser whatever its status, and its
/// polling loop polls again as soon as an answer arrives. A site that has forgotten the session, as
/// after a restart, answers each poll of it 400, so the loop polls as fast as the site answers and
/// the client still reads as connected. A failed poll ends the loop and disconnects the client, and a
/// failed handshake fails the connect at once.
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

        return new SystemHttpResponse(response);
    }
}
