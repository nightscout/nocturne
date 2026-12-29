using System.Net;

namespace Nocturne.Connectors.Nightscout.Tests.TestSupport;

/// <summary>
/// Captures every outbound request (method, URI, headers, serialized body) and replies
/// with a caller-chosen status. Bodies are read inside the handler because the sink
/// disposes the <see cref="HttpRequestMessage"/> as soon as the send completes.
/// </summary>
internal sealed class RecordingHttpMessageHandler(HttpStatusCode statusCode = HttpStatusCode.OK)
    : HttpMessageHandler
{
    public List<HttpMethod> Methods { get; } = [];

    public List<Uri> Uris { get; } = [];

    public List<string> ApiSecretHeaders { get; } = [];

    /// <summary>Whether each request carried an <c>api-secret</c> header at all, empty or not.</summary>
    public List<bool> CarriedApiSecret { get; } = [];

    public List<string?> AuthorizationHeaders { get; } = [];

    public List<string> Bodies { get; } = [];

    public int RequestCount => Uris.Count;

    /// <summary>
    /// Returns an exception to throw instead of responding, keyed by 1-based ordinal.
    /// The request is recorded before the throw, so a thrown request still counts
    /// toward <see cref="RequestCount"/> — matching a transport failure that reached
    /// the wire.
    /// </summary>
    public Func<int, Exception?>? ThrowFor { get; set; }

    /// <summary>Which requests are recorded and never answered.</summary>
    public Func<Uri, bool>? Hangs { get; set; }

    /// <summary>
    /// Builds the reply from the request's URI, in place of an empty one with the handler's status.
    /// </summary>
    public Func<Uri, HttpResponseMessage>? Respond { get; set; }

    /// <summary>
    /// Builds the reply from the request's method and body, ahead of <see cref="Respond"/>; a null
    /// reply falls through to it.
    /// </summary>
    public Func<HttpMethod, string, HttpResponseMessage?>? RespondTo { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        // A real handler observes the token before it touches the network.
        cancellationToken.ThrowIfCancellationRequested();

        Methods.Add(request.Method);
        Uris.Add(request.RequestUri!);
        var carried = request.Headers.TryGetValues("api-secret", out var values);
        CarriedApiSecret.Add(carried);
        ApiSecretHeaders.Add(carried ? string.Join(",", values!) : string.Empty);
        AuthorizationHeaders.Add(request.Headers.Authorization?.ToString());
        Bodies.Add(
            request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));

        if (Hangs?.Invoke(request.RequestUri!) == true)
            await Task.Delay(Timeout.Infinite, cancellationToken);

        var toThrow = ThrowFor?.Invoke(Uris.Count);
        if (toThrow is not null)
            throw toThrow;

        return RespondTo?.Invoke(request.Method, Bodies[^1])
            ?? Respond?.Invoke(request.RequestUri!)
            ?? new HttpResponseMessage(statusCode);
    }
}
