using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.Widget.Contracts;

/// <summary>
/// Holds the credentials of the person signed in: reads and saves them, refreshes the access token, and ends the
/// session. A token goes only to the server that issued it, redirects included. No token is written to the log.
/// </summary>
/// <remarks>
/// A refresh token can be used once, so there is one refresh at a time and every caller that needs it waits for
/// that one, each with its own cancellation. A sign-out or a new sign-in cancels it.
/// </remarks>
public sealed class OAuthTokens(ICredentialStore store, OAuthHttpClient http, TimeProvider time, ILogger logger)
{
    /// <summary>When a refresh that has not been answered counts as failed.</summary>
    public static readonly TimeSpan RefreshLimit = TimeSpan.FromSeconds(30);

    /// <summary>How long a sign-out waits for the server to revoke the grant.</summary>
    public static readonly TimeSpan RevokeLimit = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();

    // Held for the store and _unsaved, never during a request, so that a sign-out waits for no server.
    private readonly SemaphoreSlim _storeLock = new(1, 1);

    private Refresh? _refresh;

    // The server has already retired the stored refresh token when these cannot be saved, so losing them would
    // end the session.
    private NocturneCredentials? _unsaved;

    private volatile bool _failing;

    /// <summary>
    /// Raised when the credentials are gone, by a sign-out or because the server refused them, on any thread. A
    /// handler must return quickly and must not call back into this instance.
    /// </summary>
    public event Action? Ended;

    /// <summary>The credentials as they are, expired or not. Null when no one is signed in.</summary>
    public async Task<NocturneCredentials?> GetAsync()
    {
        await _storeLock.WaitAsync();
        try
        {
            if (_unsaved is { } unsaved && await TrySaveAsync(unsaved))
            {
                _unsaved = null;
                logger.LogWarning("The refreshed tokens are saved now");
            }

            return _unsaved ?? await store.GetCredentialsAsync();
        }
        finally
        {
            _storeLock.Release();
        }
    }

    /// <summary>
    /// Credentials with an access token that has not expired, refreshed if needed. Null when no one is signed in.
    /// Throws when the token cannot be refreshed now but may be later.
    /// </summary>
    public async Task<NocturneCredentials?> GetValidAsync(CancellationToken cancellationToken)
    {
        var current = await GetAsync();
        if (current is null || !current.IsExpired(time.GetUtcNow()))
            return current;

        var outcome = await RefreshAsync(current, cancellationToken);
        if (!outcome.Failed)
            return outcome.Credentials;

        return current.IsExpired(time.GetUtcNow(), bufferSeconds: 0) ? throw CannotRefresh() : current;
    }

    /// <summary>
    /// Sends a GET for <paramref name="path"/> to the server that issued the credentials. After a 401 the token is
    /// refreshed and the request sent once more. Throws when no one is signed in.
    /// </summary>
    public async Task<HttpResponseMessage> GetAsync(string path, CancellationToken cancellationToken)
    {
        var credentials = await GetValidAsync(cancellationToken) ?? throw NotSignedIn();
        var response = await SendAsync(credentials, path, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
            return response;

        response.Dispose();
        var outcome = await RefreshAsync(credentials, cancellationToken);
        if (outcome.Failed)
            throw CannotRefresh();
        return await SendAsync(outcome.Credentials ?? throw NotSignedIn(), path, cancellationToken);
    }

    /// <summary>Replaces the credentials after a sign-in. Throws when they cannot be saved.</summary>
    public async Task SaveAsync(NocturneCredentials credentials)
    {
        await _storeLock.WaitAsync();
        try
        {
            CancelRefresh();
            await store.SaveCredentialsAsync(credentials);
            _unsaved = null;
            _failing = false;
        }
        finally
        {
            _storeLock.Release();
        }
    }

    /// <summary>
    /// Deletes the credentials, raises <see cref="Ended"/>, and then asks the server to revoke the grant (RFC 7009).
    /// A server that does not answer does not stop the sign-out. Throws when the credentials cannot be deleted.
    /// </summary>
    public async Task SignOutAsync()
    {
        NocturneCredentials? ended = null;
        try
        {
            await _storeLock.WaitAsync();
            try
            {
                CancelRefresh();
                ended = _unsaved ?? await store.GetCredentialsAsync();
                _unsaved = null;
                _failing = false;
                await store.DeleteCredentialsAsync();
            }
            finally
            {
                Ended?.Invoke();
                _storeLock.Release();
            }
        }
        finally
        {
            if (ended is { RefreshToken.Length: > 0 })
                await RevokeAsync(ended);
        }
    }

    private async Task<Outcome> RefreshAsync(NocturneCredentials spent, CancellationToken cancellationToken)
    {
        Task<Outcome> result;
        lock (_gate)
        {
            if (_refresh is null)
            {
                var refresh = new Refresh();
                refresh.Result = Task.Run(() => RunAsync(refresh, spent));
                _refresh = refresh;
            }

            result = _refresh.Result;
        }

        return await result.WaitAsync(cancellationToken);
    }

    /// <summary>Runs apart from its callers, so that one that gives up does not lose the new tokens for the rest.</summary>
    private async Task<Outcome> RunAsync(Refresh refresh, NocturneCredentials spent)
    {
        try
        {
            using var limit = new CancellationTokenSource(RefreshLimit, time);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(refresh.Cancelled.Token, limit.Token);

            var current = await GetAsync();
            if (current is null || current.AccessToken != spent.AccessToken)
                return new Outcome(current);

            if (current.RefreshToken.Length == 0 || current.ClientId.Length == 0)
            {
                return current.IsExpired(time.GetUtcNow(), bufferSeconds: 0)
                    ? await EndAsync(refresh, "the access token has expired and there is no way to refresh it")
                    : Outcome.Failure;
            }

            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = EnumWireNames<OAuthTokenGrantType>.Of(OAuthTokenGrantType.RefreshToken),
                ["refresh_token"] = current.RefreshToken,
                ["client_id"] = current.ClientId,
            });
            using var response = await http.PostAsync(Url(current, "/api/oauth/token"), form, attempt.Token)
                .WaitAsync(attempt.Token);
            var body = await response.Content.ReadAsStringAsync(attempt.Token);
            if (RefusalIn(response.StatusCode, body) is { } refusal)
                return await EndAsync(refresh, refusal);

            response.EnsureSuccessStatusCode();
            var tokens = JsonSerializer.Deserialize<TokenResponse>(body);
            if (tokens is not { AccessToken.Length: > 0 })
                throw new JsonException("The token endpoint sent no access token");

            return await KeepAsync(refresh, current with
            {
                AccessToken = tokens.AccessToken,
                RefreshToken = string.IsNullOrEmpty(tokens.RefreshToken) ? current.RefreshToken : tokens.RefreshToken,
                ExpiresAt = time.GetUtcNow().AddSeconds(tokens.ExpiresIn),
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!refresh.Cancelled.IsCancellationRequested)
            {
                logger.Log(
                    _failing ? LogLevel.Debug : LogLevel.Warning,
                    ex,
                    "The access token could not be refreshed and will be tried again");
                _failing = true;
            }

            return Outcome.Failure;
        }
        finally
        {
            lock (_gate)
            {
                if (_refresh == refresh)
                    _refresh = null;
            }
        }
    }

    private async Task<Outcome> KeepAsync(Refresh refresh, NocturneCredentials refreshed)
    {
        await _storeLock.WaitAsync();
        try
        {
            if (refresh.Cancelled.IsCancellationRequested)
                return Outcome.Failure;

            var wasUnsaved = _unsaved is not null;
            _unsaved = refreshed;
            if (await TrySaveAsync(refreshed, quietly: wasUnsaved))
                _unsaved = null;
        }
        finally
        {
            _storeLock.Release();
        }

        if (_failing)
            logger.LogWarning("The access token is refreshed again");
        _failing = false;
        return new Outcome(refreshed);
    }

    private async Task<Outcome> EndAsync(Refresh refresh, string reason)
    {
        await _storeLock.WaitAsync();
        try
        {
            if (refresh.Cancelled.IsCancellationRequested)
                return Outcome.Failure;

            logger.LogWarning("The session has ended and a new sign-in is needed: {Reason}", reason);
            _unsaved = null;
            _failing = false;
            try
            {
                await store.DeleteCredentialsAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex, "The credentials of the ended session could not be deleted");
            }

            Ended?.Invoke();
            return new Outcome(null);
        }
        finally
        {
            _storeLock.Release();
        }
    }

    /// <summary>
    /// The token endpoint's own refusal of the grant or the client, or null. A proxy or a sign-in page of the
    /// network can answer with the same status codes, and says nothing about the session.
    /// </summary>
    private static string? RefusalIn(HttpStatusCode status, string body)
    {
        if (status is not (HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized))
            return null;

        try
        {
            return EnumWireNames<OAuthErrorCode>.Parse(JsonSerializer.Deserialize<ErrorResponse>(body)?.Error) switch
            {
                OAuthErrorCode.InvalidGrant => "the server answered invalid_grant",
                OAuthErrorCode.InvalidClient => "the server answered invalid_client",
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<bool> TrySaveAsync(NocturneCredentials credentials, bool quietly = true)
    {
        try
        {
            await store.SaveCredentialsAsync(credentials);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.Log(
                quietly ? LogLevel.Debug : LogLevel.Warning,
                ex,
                "The refreshed tokens could not be saved. They are kept in memory and the save will be tried again");
            return false;
        }
    }

    private async Task RevokeAsync(NocturneCredentials credentials)
    {
        try
        {
            using var limit = new CancellationTokenSource(RevokeLimit, time);
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["token"] = credentials.RefreshToken,
                ["token_type_hint"] = EnumWireNames<OAuthTokenTypeHint>.Of(OAuthTokenTypeHint.RefreshToken),
                ["client_id"] = credentials.ClientId,
            });
            using var response = await http.PostAsync(Url(credentials, "/api/oauth/revoke"), form, limit.Token)
                .WaitAsync(limit.Token);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogWarning(ex, "The server did not revoke the grant at sign-out");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        NocturneCredentials credentials, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Url(credentials, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.AccessToken);
        return await http.SendAsync(request, cancellationToken);
    }

    private void CancelRefresh()
    {
        Refresh? running;
        lock (_gate)
        {
            running = _refresh;
            _refresh = null;
        }

        running?.Cancelled.Cancel();
    }

    private static string Url(NocturneCredentials credentials, string path) => credentials.ApiUrl.TrimEnd('/') + path;

    private static InvalidOperationException CannotRefresh() => new("The access token could not be refreshed");

    private static InvalidOperationException NotSignedIn() => new("No one is signed in");

    /// <summary>What a refresh left: the current credentials, or null when no one is signed in any more.</summary>
    private readonly record struct Outcome(NocturneCredentials? Credentials, bool Failed = false)
    {
        public static readonly Outcome Failure = new(null, Failed: true);
    }

    private sealed class Refresh
    {
        public CancellationTokenSource Cancelled { get; } = new();

        public Task<Outcome> Result { get; set; } = null!;
    }

    private sealed record TokenResponse
    {
        [JsonPropertyName("access_token")]
        public string AccessToken { get; init; } = "";

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; init; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; init; }
    }

    private sealed record ErrorResponse
    {
        [JsonPropertyName("error")]
        public string? Error { get; init; }
    }
}
