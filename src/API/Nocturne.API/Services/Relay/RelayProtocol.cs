using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nocturne.API.Services.Relay;

/// <summary>Settings for Nocturne Relay (section <c>Relay</c>).</summary>
public sealed class RelayOptions
{
    public const string SectionName = "Relay";

    /// <summary>Nocturne Relay. nocturne.run runs it, and there is no other relay.</summary>
    public const string NocturneRelayUrl = "https://relay.nocturne.run";

    /// <summary>Set only in Development; see <see cref="PinOutsideDevelopment"/>.</summary>
    public string BaseUrl { get; set; } = NocturneRelayUrl;

    /// <summary>
    /// The <c>iss</c> entitlement tokens must carry. Defaults to <see cref="BaseUrl"/>. Set only in
    /// Development; see <see cref="PinOutsideDevelopment"/>.
    /// </summary>
    public string? Issuer { get; set; }

    /// <summary>The name the relay shows for this instance. Defaults to the base domain.</summary>
    public string? DisplayName { get; set; }

    public Uri BaseUri => new(BaseUrl.TrimEnd('/') + "/");

    public string ExpectedIssuer => (Issuer ?? BaseUrl).TrimEnd('/');

    /// <summary>
    /// The issuer of the relay's sign-in broker, which this instance is an OpenID Connect client of
    /// (<see cref="RelaySignIn"/>): the relay's issuer and <see cref="RelayProtocol.SignInPath"/>.
    /// </summary>
    public string SignInIssuer => ExpectedIssuer + "/" + RelayProtocol.SignInPath;

    /// <summary>
    /// Outside Development, puts back Nocturne Relay's address and issuer over a configured override,
    /// and logs a warning. The relay receives this instance's alerts and its keys sign the plan
    /// tokens, so another address is a mistake or a server that is not Nocturne Relay. Tests that
    /// point at a fake relay build the options directly or run as Development.
    /// </summary>
    internal static void PinOutsideDevelopment(RelayOptions options, IHostEnvironment environment, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(options.BaseUrl))
            options.BaseUrl = NocturneRelayUrl;
        if (string.IsNullOrWhiteSpace(options.Issuer))
            options.Issuer = null;
        if (environment.IsDevelopment())
            return;

        var overridden = !IsNocturneRelay(options.BaseUrl) || (options.Issuer is { } issuer && !IsNocturneRelay(issuer));
        if (overridden)
        {
            logger.LogWarning(
                "Relay:BaseUrl {BaseUrl} and Relay:Issuer {Issuer} are ignored outside Development. This server uses Nocturne Relay at {RelayUrl}",
                options.BaseUrl, options.Issuer, NocturneRelayUrl);
        }

        options.BaseUrl = NocturneRelayUrl;
        options.Issuer = null;
    }

    private static bool IsNocturneRelay(string url) =>
        string.Equals(url.TrimEnd('/'), NocturneRelayUrl, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The wire between this instance and Nocturne Relay, version 1.1, agreed with the relay in
/// ryceg/nocturne-cloud. Every name and number here is on the wire; change one only with the relay.
/// </summary>
public static class RelayProtocol
{
    public const string DeviceAuthorizationPath = "api/v1/instances/device-authorization";
    public const string TokenPath = "api/v1/instances/token";
    public const string EntitlementPath = "api/v1/instance/entitlement";
    public const string InstancePath = "api/v1/instance";
    public const string SocketPath = "api/v1/instance/socket";
    public const string JwksPath = ".well-known/jwks.json";
    public const string SignInPath = "api/v1/signin";

    public const string DeviceCodeGrantType = "urn:ietf:params:oauth:grant-type:device_code";

    public const string ProofHeader = "DPoP";
    public const string ProofType = "dpop+jwt";
    public const string EntitlementType = "relay-entitlement+jwt";

    /// <summary>The scheme of the <c>Authorization</c> header that carries the entitlement token.</summary>
    public const string AuthorizationScheme = "DPoP";

    /// <summary>How far a token's <c>iat</c> or <c>exp</c> may be off this instance's clock.</summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan EntitlementRefresh = TimeSpan.FromHours(1);

    /// <summary>How long before <c>grace_until</c> owners and admins are warned.</summary>
    public static readonly TimeSpan EndingWarning = TimeSpan.FromDays(14);

    public static readonly TimeSpan DefaultHeartbeat = TimeSpan.FromSeconds(20);

    public static class Errors
    {
        public const string AuthorizationPending = "authorization_pending";
        public const string SlowDown = "slow_down";
        public const string AccessDenied = "access_denied";
        public const string ExpiredToken = "expired_token";
        public const string InvalidProof = "invalid_proof";
        public const string UnknownKey = "unknown_key";

        /// <summary>The entitlement token is missing, expired, malformed or bound to another key. Fetch a fresh one and retry once.</summary>
        public const string InvalidToken = "invalid_token";
        public const string EntitlementEnded = "entitlement_ended";
        public const string RateLimited = "rate_limited";
    }

    public static class CloseCodes
    {
        /// <summary>
        /// This instance sent frames faster than <see cref="FrameBudget"/> allows. Reconnect with
        /// backoff.
        /// </summary>
        public const int PolicyViolation = 1008;

        /// <summary>The relay restarts. Reconnect after a short jitter.</summary>
        public const int Restarting = 1012;

        /// <summary>The key was refused or revoked. Reconnect only after an admin connects again.</summary>
        public const int KeyRefused = 4401;

        /// <summary>The entitlement ended. Reconnect only once a token says it has not.</summary>
        public const int EntitlementEnded = 4403;

        /// <summary>No frame for 60 seconds.</summary>
        public const int Idle = 4408;

        /// <summary>Another socket of this instance took over, or an approved reconnect swapped the key.</summary>
        public const int Replaced = 4409;
    }

    /// <summary>
    /// The frames this instance sends: the relay closes a socket sending more than 5 a second over a
    /// burst of 10 (<see cref="CloseCodes.PolicyViolation"/>), so a margin under both.
    /// </summary>
    public static class FrameBudget
    {
        public const int PerSecond = 4;

        public const int Burst = 8;
    }

    public static class Frames
    {
        public const string Hello = "hello";
        public const string Ping = "ping";
        public const string Pong = "pong";
        public const string Entitlement = "entitlement";
    }

    /// <summary>How the relay's JSON is read: a member named twice is refused.</summary>
    public static readonly JsonSerializerOptions Reading = new() { AllowDuplicateProperties = false };
}

public sealed record RelayDeviceAuthorizationRequest
{
    [JsonPropertyName("public_jwk")]
    public required RelayPublicJwk PublicJwk { get; init; }

    [JsonPropertyName("display_name")]
    public required string DisplayName { get; init; }

    [JsonPropertyName("origins")]
    public required IReadOnlyList<string> Origins { get; init; }

    [JsonPropertyName("software_version")]
    public required string SoftwareVersion { get; init; }

    [JsonPropertyName("instance_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InstanceId { get; init; }
}

public sealed record RelayDeviceAuthorization
{
    [JsonPropertyName("device_code")]
    public string DeviceCode { get; init; } = string.Empty;

    [JsonPropertyName("user_code")]
    public string UserCode { get; init; } = string.Empty;

    [JsonPropertyName("verification_uri")]
    public string VerificationUri { get; init; } = string.Empty;

    [JsonPropertyName("verification_uri_complete")]
    public string? VerificationUriComplete { get; init; }

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; init; }

    /// <summary>RFC 8628 makes 5 seconds the default when the server sends none.</summary>
    [JsonPropertyName("interval")]
    public int Interval { get; init; } = 5;
}

public sealed record RelayTokenRequest
{
    [JsonPropertyName("grant_type")]
    public string GrantType { get; init; } = RelayProtocol.DeviceCodeGrantType;

    [JsonPropertyName("device_code")]
    public required string DeviceCode { get; init; }
}

public sealed record RelayTokenResponse
{
    [JsonPropertyName("instance_id")]
    public string InstanceId { get; init; } = string.Empty;

    [JsonPropertyName("entitlement")]
    public string Entitlement { get; init; } = string.Empty;
}

public sealed record RelayEntitlementResponse
{
    [JsonPropertyName("entitlement")]
    public string Entitlement { get; init; } = string.Empty;
}

public sealed record RelayErrorResponse
{
    [JsonPropertyName("error")]
    public string? Error { get; init; }
}
