using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Xt;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Connectors.Glooko.Utilities;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Connectors.Core.Utilities;

namespace Nocturne.Connectors.Glooko.Services;

/// <summary>
///     Token provider for Glooko authentication.
///     Handles session cookie extraction for API requests.
///     Note: Glooko returns a session cookie rather than a bearer token,
///     but we represent it as a token for consistency.
/// </summary>
public class GlookoAuthTokenProvider(
    HttpClient httpClient,
    IConnectorTokenCache tokenCache,
    IConnectorServerResolver<GlookoConnectorConfiguration> serverResolver,
    ITenantAccessor tenantAccessor,
    ILogger<GlookoAuthTokenProvider> logger,
    IRetryDelayStrategy retryDelayStrategy,
    TimeProvider? timeProvider = null,
    IHttpClientFactory? httpClientFactory = null)
    : AuthTokenProviderBase<GlookoConnectorConfiguration>(
        httpClient, tokenCache, serverResolver, tenantAccessor, logger, retryDelayStrategy)
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    ///     The client the region lookup is sent on (see <see cref="GlookoConstants.RegionLookupTimeout"/>).
    ///     A provider built without a factory, as a test builds it, sends the lookup on the sign-in client.
    /// </summary>
    private readonly HttpClient _regionLookupClient =
        httpClientFactory?.CreateClient(RegionLookupClientName) ?? httpClient;

    /// <summary>The named client the region lookup is sent on.</summary>
    internal const string RegionLookupClientName = "GlookoRegionLookup";

    /// <summary>
    ///     The session metadata entry naming the region the session signed in on. The session cookie
    ///     belongs to that region's server, so every request made with it goes there.
    /// </summary>
    internal const string RegionMetadataKey = "Region";

    protected override string SignInSettings => "the email, password, and server region";

    protected override async Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
        GlookoConnectorConfiguration config, CancellationToken cancellationToken)
    {
        if (config.IsXt)
            return AcquireXtToken(config);

        var maxRetries = LoginAttempts(config);
        IReadOnlyDictionary<string, string>? metadata = null;
        var (region, regionGuessed) = await ResolveRegionAsync(config, cancellationToken);

        var sessionCookie = await ExecuteWithRetryAsync<string>(
            async attempt =>
            {
                // Log the resolved URL, not config.Server: the raw value is caller-supplied and
                // unclamped.
                _logger.LogInformation(
                    "Authenticating with Glooko server: {BaseUrl} (v3={UseV3}, attempt {Attempt}/{MaxRetries})",
                    GlookoConstants.ResolveBaseUrl(region), config.UseV3Api, attempt + 1, maxRetries);

                var (cookie, sessionMetadata, shouldRetry) =
                    await SignInAsync(config, region, regionGuessed, cancellationToken);
                if (cookie == null)
                    return (null, shouldRetry);

                metadata = sessionMetadata;
                return (cookie, false);
            },
            maxRetries,
            "Glooko authentication",
            cancellationToken);

        if (string.IsNullOrEmpty(sessionCookie))
            return (null, DateTime.MinValue, null);

        _logger.LogInformation("Glooko authentication successful");
        return (sessionCookie, _timeProvider.GetUtcNow().UtcDateTime.Add(GlookoConstants.SessionLifetime), metadata);
    }

    /// <summary>
    ///     Glooko XT: nothing is acquired. The service signs a patient in with a code it emails
    ///     them, which no background job can read, so the connect flow stores the resulting JWT
    ///     as <see cref="GlookoConnectorConfiguration.AccessToken"/> and this hands it out until
    ///     it lapses; an absent or lapsed token is answered with null and the sync tells the
    ///     tenant to reconnect.
    /// </summary>
    private (string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata) AcquireXtToken(GlookoConnectorConfiguration config)
    {
        var token = config.AccessToken?.Trim();
        if (string.IsNullOrEmpty(token))
        {
            RecordSignInFailure("Glooko XT is not connected yet. Open the connector settings and sign in with the code Glooko XT emails you.");
            _logger.LogInformation("Glooko XT has no stored access token for this tenant");
            return (null, DateTime.MinValue, null);
        }

        var expiry = GlookoXtJwt.TryGetExpiry(token);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if (expiry is not null && expiry <= now.AddMinutes(GlookoXtConstants.TokenLifetimeBufferMinutes))
        {
            RecordSignInFailure("The Glooko XT sign-in has expired. Open the connector settings and sign in again with a new emailed code.");
            _logger.LogInformation("Glooko XT access token expired at {ExpiresAt:O}", expiry);
            return (null, DateTime.MinValue, null);
        }

        return (token, expiry ?? now + GlookoXtConstants.UnknownExpiryLifetime, null);
    }

    /// <summary>
    ///     The region the sign-in uses: the configured one, or for <see cref="GlookoConstants.RegionAuto"/>
    ///     the one Glooko's lookup names, else <see cref="GlookoConstants.DefaultRegion"/>, which is a
    ///     guess.
    /// </summary>
    private async Task<(string Region, bool Guessed)> ResolveRegionAsync(
        GlookoConnectorConfiguration config, CancellationToken cancellationToken)
    {
        if (!GlookoConstants.IsAutoRegion(config.Server))
            return (config.Server, false);

        var region = await LookUpRegionAsync(config, cancellationToken);
        if (region is not null)
            return (region, false);

        _logger.LogWarning(
            "Glooko's region lookup named no known region; signing in on {Region}", GlookoConstants.DefaultRegion);
        return (GlookoConstants.DefaultRegion, true);
    }

    /// <summary>
    ///     Asks Glooko which region holds the account (<see cref="GlookoConstants.RegionLookupUrl"/>).
    ///     Null when the lookup fails or names a host this connector has no region for: the lookup
    ///     only chooses a server, so the sign-in goes ahead on the fallback.
    /// </summary>
    private async Task<string?> LookUpRegionAsync(GlookoConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var emailHash = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(config.Email.Trim().ToLowerInvariant())));

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"{GlookoConstants.RegionLookupUrl}?emailHash={emailHash}");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("User-Agent", GlookoConstants.UserAgent);

            using var response = await _regionLookupClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Glooko's region lookup failed: {StatusCode}", response.StatusCode);
                return null;
            }

            var apiBase = JsonSerializer.Deserialize<GlookoRegionResponse>(
                await GlookoHttpHelper.ReadResponseAsync(response, cancellationToken))?.Urls?.ApiBase;
            var region = GlookoConstants.RegionForApiBase(apiBase);
            if (region is null)
                _logger.LogWarning("Glooko's region lookup named a server with no known region: {ApiBase}", apiBase);

            return region;
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken)
                                   && !ConnectorFaults.IsFinalRefusal(ex))
        {
            _logger.LogWarning(ex, "Glooko's region lookup failed");
            return null;
        }
    }

    /// <summary>
    ///     Performs one sign-in attempt on <paramref name="region"/>, returning the session cookie and
    ///     the metadata cached with it, or null plus whether the failure is worth another attempt.
    /// </summary>
    /// <param name="regionGuessed">
    ///     Whether <paramref name="region"/> is the fallback for a lookup that named no region. A 401
    ///     there may be the wrong server rather than wrong credentials, so it is not reported as a
    ///     refusal: that wording sends the tenant to change a password that may work.
    /// </param>
    private async Task<(string? SessionCookie, IReadOnlyDictionary<string, string>? Metadata, bool ShouldRetry)> SignInAsync(
        GlookoConnectorConfiguration config, string region, bool regionGuessed, CancellationToken cancellationToken)
    {
        var baseUrl = GlookoConstants.ResolveBaseUrl(region);
        var webOrigin = GlookoConstants.ResolveWebOrigin(region);

        string signInPath;
        string loginJson;

        if (config.UseV3Api)
        {
            signInPath = GlookoConstants.V3SignInPath;
            var loginData = new
            {
                user = new
                {
                    email = config.Email,
                    password = config.Password
                }
            };
            loginJson = JsonSerializer.Serialize(loginData);
        }
        else
        {
            signInPath = GlookoConstants.SignInPath;
            var loginData = new
            {
                userLogin = new
                {
                    email = config.Email,
                    password = config.Password
                },
                deviceInformation = GlookoConstants.DeviceInformation
            };
            loginJson = JsonSerializer.Serialize(loginData);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}{signInPath}")
        {
            Content = new StringContent(loginJson, Encoding.UTF8, "application/json")
        };

        GlookoHttpHelper.ApplyStandardHeaders(request, webOrigin);

        var response = await SendSignInRequestAsync(request, config, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            // Status code only, no body: a Glooko sign-in failure echoes the submitted email back,
            // and a rejection is an expected outcome on the credential-verification path.
            RecordLoginAnswer(response.StatusCode);
            var shouldRetry = response.IsRetryableError();
            if (shouldRetry)
                _logger.LogWarning("Glooko authentication failed with retryable error: {StatusCode}",
                    response.StatusCode);
            else
                _logger.LogError("Glooko authentication failed with non-retryable error: {StatusCode}",
                    response.StatusCode);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                if (regionGuessed)
                    RecordLoginAnswer(credentialsRefused: false);
                else if (!GlookoConstants.IsAutoRegion(config.Server))
                    await HintAtRegionMismatchAsync(config, region, cancellationToken);
            }

            return (null, null, shouldRetry);
        }

        // Extract session cookie from response headers
        string? sessionCookie = null;
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
            foreach (var cookie in cookies)
                if (cookie.StartsWith($"{GlookoConstants.SessionCookieName}="))
                {
                    sessionCookie = cookie.Split(';')[0];
                    _logger.LogInformation("Session cookie extracted successfully");
                    break;
                }

        // Parse user data from sign-in response (V2 only — V3 sign-in returns { success, two_fa_required })
        var responseJson = await GlookoHttpHelper.ReadResponseAsync(response, cancellationToken);
        GlookoUserData? userData = null;
        if (!config.UseV3Api)
        {
            try
            {
                userData = JsonSerializer.Deserialize<GlookoUserData>(responseJson);
                if (userData?.GlookoCode != null)
                    _logger.LogInformation(
                        "User data parsed successfully. Glooko code: {GlookoCode}",
                        userData.GlookoCode);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Could not parse user data");
            }
        }

        if (string.IsNullOrEmpty(sessionCookie))
        {
            // A success status with no session cookie is Glooko declining the sign-in in the body
            // rather than in the status line (V3 answers { success, two_fa_required }); the same
            // request cannot produce a cookie on a second attempt.
            _logger.LogError("Failed to extract session cookie from Glooko response");
            return (null, null, false);
        }

        // V3 sign-in doesn't return user data — fetch it from /api/v3/session/users.
        if (config.UseV3Api)
        {
            var profileShouldRetry = false;
            try
            {
                var (v3User, shouldRetry) =
                    await FetchV3UserDataAsync(config, baseUrl, webOrigin, sessionCookie, cancellationToken);
                profileShouldRetry = shouldRetry;
                if (v3User != null && !string.IsNullOrEmpty(v3User.GlookoCode))
                {
                    userData = new GlookoUserData { User = new GlookoUserLogin { GlookoCode = v3User.GlookoCode } };
                    _logger.LogInformation(
                        "V3 user profile loaded. Glooko code: {GlookoCode}, MeterUnits: {Units}",
                        v3User.GlookoCode, v3User.MeterUnits);
                }
                else if (v3User != null)
                {
                    _logger.LogWarning("V3 sign-in succeeded but the user profile carried no Glooko code");
                }
            }
            catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken)
                                       && !ConnectorFaults.IsFinalRefusal(ex))
            {
                _logger.LogError(ex, "Failed to fetch V3 user profile after sign-in");
                profileShouldRetry = ex is HttpRequestException http
                                     && (http.StatusCode is null
                                         || HttpResponseExtensions.IsRetryableStatusCode(http.StatusCode));
            }

            // Every patient-scoped data URL is built from the Glooko code, so a session without it is
            // never cached. A profile that answered 200 without one is final: it is not a refusal a
            // second sign-in could act on. A transport failure or retryable status is retried as for
            // the sign-in request, and no profile failure is a refusal of the credentials.
            if (string.IsNullOrEmpty(userData?.GlookoCode))
                return (null, null, profileShouldRetry);
        }

        var metadata = new Dictionary<string, string>
        {
            ["SessionCookie"] = sessionCookie,
            [RegionMetadataKey] = region,
        };
        if (userData != null)
            metadata["UserData"] = JsonSerializer.Serialize(userData);

        return (sessionCookie, metadata, false);
    }

    /// <summary>
    ///     Adds the region Glooko's lookup names to the refusal of a configured region, when it
    ///     differs: a sign-in on the wrong server is answered 401, like a wrong password. The lookup
    ///     also answers for an email Glooko does not know, so the hint says what the lookup gave
    ///     rather than where the account is.
    /// </summary>
    private async Task HintAtRegionMismatchAsync(
        GlookoConnectorConfiguration config, string region, CancellationToken cancellationToken)
    {
        var lookedUp = await LookUpRegionAsync(config, cancellationToken);
        if (lookedUp is null || string.Equals(lookedUp, region.Trim(), StringComparison.OrdinalIgnoreCase))
            return;

        _logger.LogWarning(
            "Glooko refused the sign-in on {BaseUrl}, and its region lookup names {LookedUpRegion} for this email",
            GlookoConstants.ResolveBaseUrl(region), lookedUp);
        RecordRefusalHint(
            $"Glooko's region lookup gives {lookedUp} as the server for this email. If the account is on "
            + $"{lookedUp}, set the server to {lookedUp} or Automatic.");
    }

    /// <summary>
    ///     Fetches the user profile from /api/v3/session/users after V3 sign-in.
    ///     The V3 sign-in response only contains { success, two_fa_required } —
    ///     the glookoCode and meter units come from this follow-up call.
    /// </summary>
    private async Task<(GlookoV3User? User, bool ShouldRetry)> FetchV3UserDataAsync(
        GlookoConnectorConfiguration config, string baseUrl, string webOrigin, string sessionCookie,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{GlookoConstants.V3UsersPath}");
        GlookoHttpHelper.ApplyStandardHeaders(request, webOrigin, sessionCookie);

        var response = await SendSignInRequestAsync(request, config, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Failed to fetch V3 user profile: {StatusCode}", response.StatusCode);
            return (null, response.IsRetryableError());
        }

        var json = await GlookoHttpHelper.ReadResponseAsync(response, cancellationToken);
        var profile = JsonSerializer.Deserialize<GlookoV3UsersResponse>(json);

        return (profile?.CurrentUser ?? profile?.CurrentPatient, false);
    }
}

/// <summary>
///     Glooko user data returned from authentication.
///     V2 returns { userLogin: { glookoCode } }, V3 returns { user: { glookoCode } }.
///     Both shapes are deserialized into this single model.
/// </summary>
public class GlookoUserData
{
    [JsonPropertyName("userLogin")] public GlookoUserLogin? UserLogin { get; set; }

    [JsonPropertyName("user")] public GlookoUserLogin? User { get; set; }

    /// <summary>
    ///     Gets the Glooko code from whichever response shape was returned.
    /// </summary>
    public string? GlookoCode => UserLogin?.GlookoCode ?? User?.GlookoCode;
}

/// <summary>
///     Glooko user login details.
/// </summary>
public class GlookoUserLogin
{
    [JsonPropertyName("glookoCode")] public string? GlookoCode { get; set; }
}

/// <summary>
///     The part of Glooko's region lookup answer the connector reads.
/// </summary>
internal sealed class GlookoRegionResponse
{
    [JsonPropertyName("urls")] public GlookoRegionUrls? Urls { get; set; }
}

internal sealed class GlookoRegionUrls
{
    [JsonPropertyName("apiBase")] public string? ApiBase { get; set; }
}
