namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     The sign-in one sync run holds: the token the run's gate obtained, and the one way to replace
///     it when the source refuses it. A sync reaches no other token.
/// </summary>
/// <remarks>
///     A session signed in for during the run, and refused before it served anything, is not replaced: the
///     sign-in worked, so another gives the same answer, and many in a short time can lock the account. The
///     limit is the run's, whichever request meets it, and holds although the session serves other requests: a
///     session that then ends is replaced by the next run. One that only served requests is replaced when it ends.
///     <see cref="BaseConnectorService{TConfig}.ExecuteWithRetryAsync{T}"/> keeps to this.
/// </remarks>
public sealed class TokenSession
{
    private readonly Func<Task<string?>>? _signInAgain;
    private readonly SemaphoreSlim _renewing = new(1, 1);
    private string? _token;
    private bool _served;
    private bool _renewalRefused;

    internal TokenSession(string? token, Func<Task<string?>>? signInAgain)
    {
        _token = token;
        _signInAgain = signInAgain;
    }

    /// <summary>
    ///     The run's current token.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     <see cref="TokenConnectorService{TConfig,TTokenProvider}.NeedsSignIn"/> said the run needs none,
    ///     so none was obtained.
    /// </exception>
    public string Token => _token
        ?? throw new InvalidOperationException("No sign-in ran for this sync, so it holds no token.");

    /// <summary>
    ///     How many times the run replaced its token. It tells the session a request was sent with from the
    ///     current one, which a source can give the same token.
    /// </summary>
    internal int Renewals { get; private set; }

    /// <summary>
    ///     The <c>reAuthenticateOnUnauthorized</c> answer to
    ///     <see cref="BaseConnectorService{TConfig}.ExecuteWithRetryAsync{T}"/>: drops the token the
    ///     source refused and signs in again. Of several calls at once the first does so, and the
    ///     others take its session. A failed sign-in leaves <see cref="Token"/> as it was and
    ///     records its reason for <see cref="BaseConnectorService{TConfig}.AuthenticationFailedResult"/>.
    /// </summary>
    public async Task<bool> ReauthenticateAsync()
    {
        if (_signInAgain is null)
            throw new InvalidOperationException("No sign-in ran for this sync, so it cannot sign in again.");

        var refused = Renewals;
        await _renewing.WaitAsync();
        try
        {
            if (Overtaken(refused)) return true;

            var token = await _signInAgain();
            if (string.IsNullOrEmpty(token)) return false;
            _token = token;
            _served = false;
            Renewals++;
            return true;
        }
        finally
        {
            _renewing.Release();
        }
    }

    /// <summary>Whether the run has a newer session than that of a request sent after <paramref name="renewals"/>.</summary>
    internal bool Overtaken(int renewals) => renewals != Renewals;

    /// <summary>Records that the source answered a request sent after <paramref name="renewals"/>.</summary>
    internal void Served(int renewals)
    {
        if (!Overtaken(renewals)) _served = true;
    }

    /// <summary>Records that the source refused the session of a request.</summary>
    /// <param name="renewals">The <see cref="Renewals"/> the request was sent after.</param>
    /// <param name="onNewSession">Whether the request had been refused on the session before as well.</param>
    /// <returns>Whether the run signs in no more, because the session it had signed in again for was refused.</returns>
    internal bool RefusedForGood(int renewals, bool onNewSession)
    {
        if (!Overtaken(renewals) && Renewals > 0 && (onNewSession || !_served)) _renewalRefused = true;
        return _renewalRefused;
    }
}
