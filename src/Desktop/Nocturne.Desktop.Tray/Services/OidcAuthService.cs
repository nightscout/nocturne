using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Nocturne.Widget.Contracts;

namespace Nocturne.Desktop.Tray.Services;

/// <summary>
/// Manages OAuth 2.0 Authorization Code + PKCE authentication for the tray app.
/// Uses a loopback HTTP listener (RFC 8252) to receive the authorization code,
/// then exchanges it for tokens at the OAuth token endpoint.
/// </summary>
/// <remarks>
/// The credentials belong to the server that issued them. While the settings name another server the person is not
/// signed in, but the credentials are kept, so that a return to the first URL needs no new sign-in.
/// </remarks>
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
    private readonly OAuthHttpClient _httpClient;
    private readonly OAuthTokens _tokens;

    // The server that issued the credentials, or null when there are none.
    private volatile string? _issuer;
    private volatile bool _signedOutByPerson;

    // PKCE + loopback state (live between StartLogin and callback)
    private string? _codeVerifier;
    private string? _redirectUri;
    private string? _clientId;
    private string? _loginServerUrl;
    private HttpListener? _loopbackListener;

    /// <summary>
    /// Raised after a sign-in, also one that failed, and when the session ends, on any thread.
    /// </summary>
    public event Action? AuthStateChanged;

    /// <summary>Whether there are credentials for the server in the settings.</summary>
    public bool IsAuthenticated => ServerOrigin.Same(_issuer, _settingsService.Settings.ServerUrl);

    /// <summary>Whether there are credentials, but for a server other than the one in the settings.</summary>
    public bool IsSignedInElsewhere => _issuer is not null && !IsAuthenticated;

    /// <summary>Whether the last session ended because the person signed out, and not by itself.</summary>
    public bool SignedOutByPerson => _signedOutByPerson;

    public OidcAuthService(
        SettingsService settingsService,
        ICredentialStore credentialStore,
        ILogger<OidcAuthService> logger)
    {
        _settingsService = settingsService;
        _httpClient = new OAuthHttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _tokens = new OAuthTokens(credentialStore, _httpClient, TimeProvider.System, logger);
        _tokens.Ended += () =>
        {
            _issuer = null;
            AuthStateChanged?.Invoke();
        };
    }

    /// <summary>
    /// The credentials for the server in the settings, with an access token that has not expired. Null when no one is
    /// signed in to it. Throws when the token cannot be refreshed now but may be later.
    /// </summary>
    public async Task<NocturneCredentials?> GetCredentialsAsync(CancellationToken cancellationToken) =>
        IsAuthenticated ? await _tokens.GetValidAsync(cancellationToken) : null;

    /// <summary>Sends an authorized GET to the server in the settings. Throws when no one is signed in to it.</summary>
    public Task<HttpResponseMessage> GetAsync(string path, CancellationToken cancellationToken) =>
        IsAuthenticated
            ? _tokens.GetAsync(path, cancellationToken)
            : throw new InvalidOperationException("No one is signed in");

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

        _loginServerUrl = serverUrl;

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
    /// Reads the stored credentials at startup. It makes no request: whoever needs a token refreshes it.
    /// </summary>
    public async Task InitializeAsync() => _issuer = (await _tokens.GetAsync())?.ApiUrl;

    /// <summary>
    /// Ends the session here, then revokes it at the server that issued it.
    /// </summary>
    public async Task SignOutAsync()
    {
        StopLoopbackListener();
        _signedOutByPerson = true;
        try
        {
            await _tokens.SignOutAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            TrayLog.Write($"The credentials could not be deleted at sign-out ({ex.GetType().Name}: {ex.Message})");
        }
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
                AuthStateChanged?.Invoke();
                return;
            }

            // Extract authorization code
            var code = query["code"];
            if (string.IsNullOrEmpty(code))
            {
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
            AuthStateChanged?.Invoke();
        }
    }

    // ── Token exchange ──────────────────────────────────────────────────

    private async Task ExchangeCodeForTokensAsync(string code)
    {
        var serverUrl = _loginServerUrl;
        if (serverUrl is null || _codeVerifier is null || _redirectUri is null || _clientId is null)
        {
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
                AuthStateChanged?.Invoke();
                return;
            }

            var tokenResponse = await response.Content.ReadFromJsonAsync<OAuthTokenResponse>();
            if (tokenResponse is null)
            {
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

            await _tokens.SaveAsync(credentials);
            _signedOutByPerson = false;
            _issuer = serverUrl;
            AuthStateChanged?.Invoke();
        }
        catch
        {
            AuthStateChanged?.Invoke();
        }
        finally
        {
            _codeVerifier = null;
            _redirectUri = null;
            _clientId = null;
            _loginServerUrl = null;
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

    public void Dispose()
    {
        StopLoopbackListener();
        _httpClient.Dispose();
    }

    // ── Request/response models ─────────────────────────────────────────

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
