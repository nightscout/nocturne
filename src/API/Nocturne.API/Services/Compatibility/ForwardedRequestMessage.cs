using Nocturne.API.Models.Compatibility;

namespace Nocturne.API.Services.Compatibility;

/// <summary>
/// Builds the <see cref="HttpRequestMessage"/> a <see cref="ClonedRequest"/> is sent as, to Nightscout
/// by <see cref="RequestForwardingService"/> and to Nocturne by the manual compatibility test. The
/// caller's headers are copied as given, except its <c>Content-*</c> headers, which the body carries,
/// and an empty <c>api-secret</c>, which counts as none.
/// </summary>
internal static class ForwardedRequestMessage
{
    internal const string ApiSecretHeader = "api-secret";

    /// <summary>
    /// The message that sends <paramref name="request"/> to <paramref name="requestUri"/>. <paramref name="lead"/>
    /// runs before the caller's headers are copied, so a header the sender adds and the caller also carries
    /// lists the sender's value first.
    /// </summary>
    internal static HttpRequestMessage Build(
        ClonedRequest request,
        Uri requestUri,
        Action<HttpRequestMessage>? lead = null)
    {
        var message = new HttpRequestMessage(new HttpMethod(request.Method), requestUri);
        lead?.Invoke(message);

        foreach (var header in request.Headers)
        {
            if (header.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                continue;
            if (IsApiSecret(header.Key) && !HasValue(header.Value))
                continue;
            message.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (request.Body?.Length > 0)
        {
            message.Content = new ByteArrayContent(request.Body);
            if (!string.IsNullOrEmpty(request.ContentType))
            {
                message.Content.Headers.TryAddWithoutValidation("Content-Type", request.ContentType);
            }
        }

        return message;
    }

    internal static bool CarriesApiSecret(ClonedRequest request) =>
        request.Headers.Any(header => IsApiSecret(header.Key) && HasValue(header.Value));

    private static bool IsApiSecret(string headerName) =>
        string.Equals(headerName, ApiSecretHeader, StringComparison.OrdinalIgnoreCase);

    private static bool HasValue(string[] values) => values.Any(value => !string.IsNullOrEmpty(value));
}
