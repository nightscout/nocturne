using System.Text;
using System.Text.Json;
using Microsoft.Net.Http.Headers;
using Nocturne.API.Attributes;

namespace Nocturne.API.Extensions;

public static class BufferedRequestBodyExtensions
{
    /// <summary>
    /// The JSON body of a request <see cref="BufferRequestBodyAttribute"/> buffered, read again from its start
    /// in the request's charset, as the typed binder read it.
    /// </summary>
    /// <remarks>
    /// <c>HttpRequest.ReadFromJsonAsync</c> refuses a body the binder took, such as one sent as
    /// <c>text/json</c>, so the body is parsed whatever JSON media type it names.
    /// </remarks>
    /// <exception cref="JsonException">The body is not JSON.</exception>
    public static async Task<JsonElement> ReadBufferedJsonAsync(
        this HttpRequest request, CancellationToken cancellationToken)
    {
        request.Body.Position = 0;
        var encoding = MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ? type.Encoding : null;
        if (encoding is null || encoding.CodePage == Encoding.UTF8.CodePage)
            return await ParseAsync(request.Body, cancellationToken);

        await using var transcoded = Encoding.CreateTranscodingStream(request.Body, encoding, Encoding.UTF8, leaveOpen: true);
        return await ParseAsync(transcoded, cancellationToken);
    }

    private static async Task<JsonElement> ParseAsync(Stream body, CancellationToken cancellationToken)
    {
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
        return document.RootElement.Clone();
    }
}
