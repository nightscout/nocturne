namespace Nocturne.Widget.Contracts.Live;

/// <summary>
/// The server and access token a hub connects with. A class, not a record, so that logging one does
/// not print the token.
/// </summary>
public sealed class LiveSession(string serverUrl, string accessToken)
{
    /// <summary>The base URL of the server, without a trailing slash.</summary>
    public string ServerUrl { get; } = serverUrl.TrimEnd('/');

    /// <summary>A token that is valid now.</summary>
    public string AccessToken { get; } = accessToken;
}

/// <summary>What a client supplies to <see cref="LiveSummary"/>: who is signed in, and one read of the summary.</summary>
public interface ILiveSummarySource
{
    /// <summary>
    /// The session to connect with, or null when no one is signed in. Asked for at every connect, so it
    /// must refresh an expired token. Throws when a token cannot be had now but may be later.
    /// </summary>
    Task<LiveSession?> GetSessionAsync(CancellationToken cancellationToken);

    /// <summary>The JSON body of <c>/api/v4/summary</c>. Throws when the read fails.</summary>
    Task<string> ReadSummaryAsync(CancellationToken cancellationToken);
}
