using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.Widget.Contracts;

namespace Nocturne.Desktop.Tray.Services;

/// <summary>
/// Manages OAuth 2.0 Authorization Code + PKCE authentication for the tray app.
/// Uses a loopback HTTP listener (RFC 8252) to receive the authorization code,
/// then exchanges it for tokens at the OAuth token endpoint.
/// </summary>
public sealed class OidcAuthService : IDisposable
{
    // Reverse-DNS software_id matching the bundled known-client directory entry. The
    // server issues a new opaque client_id for every Dynamic Client Registration, so
    // it can't be hardcoded.
    private const string SoftwareId = "com.nocturne.tray";
    private const string ClientName = "Nocturne Tray";
    // Loopback redirect (RFC 8252) registered without a port. The actual login uses a
    // random port; loopback redirect matching is port-agnostic at authorize time.
    private const string RegistrationRedirectUri = "http://127.0.0.1/callback";
    private const string Scopes = "glucose.read treatments.read devices.read therapy.read";

    private readonly SettingsService _settingsService;
    private readonly ICredentialStore _credentialStore;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private Timer? _refreshTimer;

    // PKCE + loopback state (live between StartLogin and callback)
    private string? _codeVerifier;
    private string? _redirectUri;
    private string? _clientId;
    private HttpListener? _loopbackListener;

    /// <summary>
    /// Raised when the authentication state changes (signed in/out/refreshed), on any thread.
    /// </summary>
    public event Action? AuthStateChanged;

    public bool IsAuthenticated { get; private set; }

    public OidcAuthService(SettingsService settingsService, ICredentialStore credentialStore)
    {
        _settingsService = settingsService;
        _credentialStore = credentialStore;
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    /// <summary>
    /// Returns an access token that has not expired, refreshing it if needed. Null when signed out, or
    /// when the refresh failed: <see cref="IsAuthenticated"/> then says whether to try again.
    /// </summary>
    public async Task<string?> GetAccessTokenAsync()
    {
        var creds = await _credentialStore.GetCredentialsAsync();
        if (creds is not null && creds.IsExpired())
        {
            await RefreshTokensAsync();
            creds = await _credentialStore.GetCredentialsAsync();
        }

        return creds is null || creds.IsExpired(bufferSeconds: 0) ? null : creds.AccessToken;
    }

    /// <summary>
    /// Starts the OAuth 2.0 Authorization Code + PKCE flow.
    /// Registers the client (Dynamic Client Registration) to obtain a client_id, opens
    /// the system browser to the OAuth authorize endpoint, and starts a loopback HTTP
    /// listener to receive the authorization code callback.
    /// </summary>
    /// <returns><see langword="true"/> if the browser flow was launched.</returns>
    public async Task<bool> StartLoginAsync()
    {
        var serverUrl = _settingsService.Settings.ServerUrl?.TrimEnd('/');
        if (string.IsNullOrEmpty(serverUrl))
            return false;

        // Each login registers a new client; the stored credentials keep its client_id
        // for refresh.
        _clientId = await RegisterClientAsync(serverUrl);
        if (_clientId is null)
            return false;

        // Generate PKCE pair
        _codeVerifier = GenerateCodeVerifier();
        var codeChallenge = ComputeCodeChallenge(_codeVerifier);

        // Start loopback listener on a random port
        _redirectUri = StartLoopbackListener();
        if (_redirectUri is null)
            return false;

        // Build OAuth authorize URL
        var authorizeUrl =
            $"{serverUrl}/api/oauth/authorize"
            + $"?response_type=code"
            + $"&client_id={Uri.EscapeDataString(_clientId)}"
            + $"&redirect_uri={Uri.EscapeDataString(_redirectUri)}"
            + $"&scope={Uri.EscapeDataString(Scopes)}"
            + $"&code_challenge={Uri.EscapeDataString(codeChallenge)}"
            + $"&code_challenge_method=S256";

        System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo
            {
                FileName = authorizeUrl,
                UseShellExecute = true,
            }
        );
        return true;
    }

    /// <summary>
    /// Obtains a new opaque <c>client_id</c> via RFC 7591 Dynamic Client Registration.
    /// Returns <see langword="null"/> on failure.
    /// </summary>
    private async Task<string?> RegisterClientAsync(string serverUrl)
    {
        try
        {
            var request = new ClientRegistrationRequest
            {
                SoftwareId = SoftwareId,
                ClientName = ClientName,
                RedirectUris = [RegistrationRedirectUri],
                Scope = Scopes,
            };

            var response = await _httpClient.PostAsJsonAsync(
                $"{serverUrl}/api/oauth/register",
                request
            );
            if (!response.IsSuccessStatusCode)
                return null;

            var registration =
                await response.Content.ReadFromJsonAsync<ClientRegistrationResponse>();
            return string.IsNullOrEmpty(registration?.ClientId) ? null : registration.ClientId;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Validates stored credentials on startup by attempting a token refresh.
    /// </summary>
    public async Task InitializeAsync()
    {
        var creds = await _credentialStore.GetCredentialsAsync();
        if (creds is null)
        {
            IsAuthenticated = false;
            return;
        }

        // If the access token hasn't expired, we're good
        if (creds.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
        {
            IsAuthenticated = true;
            var remainingSeconds = (int)(creds.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds;
            ScheduleRefresh(remainingSeconds);
            return;
        }

        // A server that cannot be reached now does not end the session.
        IsAuthenticated = true;
        await RefreshTokensAsync();
    }

    /// <summary>
    /// Refreshes the access token using the stored refresh token via the OAuth token endpoint, one
    /// refresh at a time, since each refresh token can be used once. Only an answer that refuses the
    /// grant or the client ends the session; after any other failure it is tried again.
    /// </summary>
    private async Task RefreshTokensAsync()
    {
        var seen = (await _credentialStore.GetCredentialsAsync())?.RefreshToken;
        await _tokenLock.WaitAsync();
        try
        {
            var creds = await _credentialStore.GetCredentialsAsync();
            if (creds is null || creds.RefreshToken != seen)
                return;

            await RefreshAsync(creds);
        }
        finally
        {
            _tokenLock.Release();
        }

        AuthStateChanged?.Invoke();
    }

    private async Task RefreshAsync(NocturneCredentials creds)
    {
        if (string.IsNullOrEmpty(creds.RefreshToken) || string.IsNullOrEmpty(creds.ClientId))
        {
            if (creds.IsExpired(bufferSeconds: 0))
                await EndSessionAsync();
            return;
        }

        try
        {
            var serverUrl = creds.ApiUrl.TrimEnd('/');
            var content = new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = creds.RefreshToken,
                    ["client_id"] = creds.ClientId,
                }
            );

            using var response = await _httpClient.PostAsync($"{serverUrl}/api/oauth/token", content);
            if (await IsRefusedAsync(response))
            {
                await EndSessionAsync();
                return;
            }

            response.EnsureSuccessStatusCode();
            var tokenResponse = await response.Content.ReadFromJsonAsync<OAuthTokenResponse>();
            if (tokenResponse is not { AccessToken.Length: > 0 })
                throw new JsonException("The token endpoint sent no access token");

            await _credentialStore.UpdateTokensAsync(
                tokenResponse.AccessToken,
                tokenResponse.RefreshToken,
                tokenResponse.ExpiresIn
            );
            ScheduleRefresh(tokenResponse.ExpiresIn);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            TrayLog.Write($"The access token could not be refreshed and will be tried again ({ex.GetType().Name})");
            ScheduleRefresh(0);
        }
    }

    private static async Task<bool> IsRefusedAsync(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return true;
        if (response.StatusCode != HttpStatusCode.BadRequest)
            return false;

        var body = await response.Content.ReadFromJsonAsync<OAuthErrorResponse>();
        return body?.Error is "invalid_grant" or "invalid_client";
    }

    private async Task EndSessionAsync()
    {
        await _credentialStore.DeleteCredentialsAsync();
        _refreshTimer?.Dispose();
        _refreshTimer = null;
        IsAuthenticated = false;
    }

    /// <summary>
    /// Signs out by revoking the refresh token at the OAuth revocation endpoint (RFC 7009)
    /// and clearing local credentials.
    /// </summary>
    public async Task SignOutAsync()
    {
        await _tokenLock.WaitAsync();
        try
        {
            var creds = await _credentialStore.GetCredentialsAsync();
            if (creds is not null)
            {
                try
                {
                    var serverUrl = creds.ApiUrl.TrimEnd('/');
                    var content = new FormUrlEncodedContent(
                        new Dictionary<string, string>
                        {
                            ["token"] = creds.RefreshToken,
                            ["token_type_hint"] = "refresh_token",
                        }
                    );
                    await _httpClient.PostAsync($"{serverUrl}/api/oauth/revoke", content);
                }
                catch
                {
                    // Best-effort server-side revocation
                }
            }

            StopLoopbackListener();
            await EndSessionAsync();
        }
        finally
        {
            _tokenLock.Release();
        }

        AuthStateChanged?.Invoke();
    }

    // ── Loopback HTTP listener ──────────────────────────────────────────

    private string? StartLoopbackListener()
    {
        StopLoopbackListener();

        var random = new Random();
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var port = random.Next(49152, 65535);
            var prefix = $"http://127.0.0.1:{port}/callback/";
            var listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            try
            {
                listener.Start();
                _loopbackListener = listener;
                _ = WaitForCallbackAsync(listener);
                return $"http://127.0.0.1:{port}/callback";
            }
            catch (HttpListenerException)
            {
                listener.Close();
            }
        }
        return null;
    }

    private void StopLoopbackListener()
    {
        if (_loopbackListener is not null)
        {
            try
            {
                _loopbackListener.Stop();
                _loopbackListener.Close();
            }
            catch
            { /* best effort */
            }
            _loopbackListener = null;
        }
    }

    private async Task WaitForCallbackAsync(HttpListener listener)
    {
        try
        {
            var context = await listener.GetContextAsync();
            var query = context.Request.QueryString;

            // Respond to the browser immediately
            var html = """
                <html><body style="font-family:system-ui;text-align:center;padding:60px">
                <h2>Authentication complete</h2>
                <p>You can close this tab and return to Nocturne Tray.</p>
                <script>window.close();</script>
                </body></html>
                """;
            var buffer = Encoding.UTF8.GetBytes(html);
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength64 = buffer.Length;
            await context.Response.OutputStream.WriteAsync(buffer);
            context.Response.Close();

            StopLoopbackListener();

            // Check for error (e.g., user denied consent)
            var error = query["error"];
            if (!string.IsNullOrEmpty(error))
            {
                IsAuthenticated = false;
                AuthStateChanged?.Invoke();
                return;
            }

            // Extract authorization code
            var code = query["code"];
            if (string.IsNullOrEmpty(code))
            {
                IsAuthenticated = false;
                AuthStateChanged?.Invoke();
                return;
            }

            await ExchangeCodeForTokensAsync(code);
        }
        catch (ObjectDisposedException)
        {
            // Listener was stopped (e.g., user cancelled or signed out)
        }
        catch
        {
            IsAuthenticated = false;
            AuthStateChanged?.Invoke();
        }
    }

    // ── Token exchange ──────────────────────────────────────────────────

    private async Task ExchangeCodeForTokensAsync(string code)
    {
        var serverUrl = _settingsService.Settings.ServerUrl?.TrimEnd('/');
        if (string.IsNullOrEmpty(serverUrl) || _codeVerifier is null || _redirectUri is null || _clientId is null)
        {
            IsAuthenticated = false;
            AuthStateChanged?.Invoke();
            return;
        }

        try
        {
            var content = new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = _redirectUri,
                    ["client_id"] = _clientId,
                    ["code_verifier"] = _codeVerifier,
                }
            );

            var response = await _httpClient.PostAsync($"{serverUrl}/api/oauth/token", content);
            if (!response.IsSuccessStatusCode)
            {
                IsAuthenticated = false;
                AuthStateChanged?.Invoke();
                return;
            }

            var tokenResponse = await response.Content.ReadFromJsonAsync<OAuthTokenResponse>();
            if (tokenResponse is null)
            {
                IsAuthenticated = false;
                AuthStateChanged?.Invoke();
                return;
            }

            var scopes =
                tokenResponse.Scope?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];

            var credentials = new NocturneCredentials
            {
                ApiUrl = serverUrl,
                ClientId = _clientId,
                AccessToken = tokenResponse.AccessToken,
                RefreshToken = tokenResponse.RefreshToken ?? "",
                ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(tokenResponse.ExpiresIn),
                Scopes = scopes.ToList().AsReadOnly(),
            };

            await _credentialStore.SaveCredentialsAsync(credentials);
            IsAuthenticated = true;
            ScheduleRefresh(tokenResponse.ExpiresIn);
            AuthStateChanged?.Invoke();
        }
        catch
        {
            IsAuthenticated = false;
            AuthStateChanged?.Invoke();
        }
        finally
        {
            _codeVerifier = null;
            _redirectUri = null;
            _clientId = null;
        }
    }

    // ── PKCE (RFC 7636) ─────────────────────────────────────────────────

    private static string GenerateCodeVerifier()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Base64UrlEncode(bytes);
    }

    private static string ComputeCodeChallenge(string codeVerifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        return Base64UrlEncode(hash);
    }

    private static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    // ── Refresh scheduling ──────────────────────────────────────────────

    /// <summary>
    /// Schedules a refresh 2 minutes before expiry, and at least 30 seconds from now.
    /// </summary>
    private void ScheduleRefresh(int expiresInSeconds)
    {
        _refreshTimer?.Dispose();

        var refreshInMs = Math.Max(30_000, (expiresInSeconds - 120) * 1000);
        _refreshTimer = new Timer(
            _ =>
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await RefreshTokensAsync();
                    }
                    catch
                    {
                        // Refresh failure is handled within RefreshTokensAsync;
                        // this catch prevents unobserved task exceptions.
                    }
                });
            },
            null,
            refreshInMs,
            Timeout.Infinite
        );
    }

    public void Dispose()
    {
        _refreshTimer?.Dispose();
        StopLoopbackListener();
        _httpClient.Dispose();
    }

    // ── Request/response models ─────────────────────────────────────────

    private sealed record OAuthErrorResponse
    {
        [JsonPropertyName("error")]
        public string? Error { get; init; }
    }

    private sealed record ClientRegistrationRequest
    {
        [JsonPropertyName("software_id")]
        public string SoftwareId { get; init; } = "";

        [JsonPropertyName("client_name")]
        public string? ClientName { get; init; }

        [JsonPropertyName("redirect_uris")]
        public List<string> RedirectUris { get; init; } = [];

        [JsonPropertyName("scope")]
        public string? Scope { get; init; }
    }

    private sealed record ClientRegistrationResponse
    {
        [JsonPropertyName("client_id")]
        public string ClientId { get; init; } = "";
    }

    private sealed record OAuthTokenResponse
    {
        [JsonPropertyName("access_token")]
        public string AccessToken { get; init; } = "";

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; init; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; init; }

        [JsonPropertyName("token_type")]
        public string TokenType { get; init; } = "Bearer";

        [JsonPropertyName("scope")]
        public string? Scope { get; init; }
    }
}
