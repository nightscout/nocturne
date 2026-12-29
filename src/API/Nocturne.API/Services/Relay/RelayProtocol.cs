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
/// The wire between this instance and Nocturne Relay, version 1.4, agreed with the relay in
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
    public const string DiscordAuthorizePath = "api/v1/instance/discord/authorize";

    public const string DeviceCodeGrantType = "urn:ietf:params:oauth:grant-type:device_code";

    public const string ProofHeader = "DPoP";
    public const string ProofType = "dpop+jwt";
    public const string EntitlementType = "relay-entitlement+jwt";

    /// <summary>The <c>typ</c> of a relay-signed claim naming a Discord user or server for this instance.</summary>
    public const string LinkClaimType = "nocturne-relay-link+jwt";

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
        public const string InvalidReturnTo = "invalid_return_to";
        public const string LimitReached = "limit_reached";
        public const string Unsupported = "unsupported";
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
    /// Every frame this instance sends: the relay closes a socket sending more than 50 a second over
    /// a burst of 100 (<see cref="CloseCodes.PolicyViolation"/>), so a margin under both.
    /// </summary>
    public static class FrameBudget
    {
        public const int PerSecond = 40;

        public const int Burst = 80;
    }

    /// <summary>
    /// The frames other than sends that carry an id (ping, link frames): the relay answers more than
    /// 5 a second over a burst of 10 with <see cref="Errors.RateLimited"/>, so a margin under both.
    /// </summary>
    public static class ControlBudget
    {
        public const int PerSecond = 4;

        public const int Burst = 8;
    }

    /// <summary>The relay answers every send within this, unless the socket drops first.</summary>
    public static readonly TimeSpan SendResultWithin = TimeSpan.FromSeconds(30);

    /// <summary>How long a send waits for a socket that is reconnecting before it fails (design 6.2).</summary>
    public static readonly TimeSpan ReconnectWait = TimeSpan.FromSeconds(10);

    /// <summary>How many heartbeats in a row may go without a pong before this side closes the socket.</summary>
    public const int MissedPongs = 3;

    /// <summary>The <c>type</c> of a frame, either way.</summary>
    /// <remarks>
    /// What the relay does with a repeated id depends on the type:
    /// <list type="bullet">
    /// <item><see cref="Send"/>: it delivers one message per id for 10 minutes, and answers a repeat with the
    /// first result. A send refused for its budget is not remembered.</item>
    /// <item><see cref="LinkAdd"/>: not safe to repeat. The proof works once, so a repeat is refused with
    /// <see cref="ChatErrors.InvalidProof"/>.</item>
    /// <item><see cref="LinkRemove"/>: not known.</item>
    /// </list>
    /// </remarks>
    public static class Frames
    {
        public const string Hello = "hello";
        public const string Ping = "ping";
        public const string Pong = "pong";
        public const string Entitlement = "entitlement";
        public const string Send = "send";
        public const string SendResult = "send_result";
        public const string Inbound = "inbound";
        public const string LinkAdd = "link.add";
        public const string LinkRemove = "link.remove";
        public const string LinkResult = "link_result";
    }

    /// <summary>The <c>op</c> of a <c>send</c> frame.</summary>
    public static class SendOps
    {
        public const string MessageCreate = "message.create";
        public const string InteractionReply = "interaction.reply";
        public const string MessageEdit = "message.edit";
        public const string MessageDelete = "message.delete";

        public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
        {
            MessageCreate, InteractionReply, MessageEdit, MessageDelete,
        };
    }

    /// <summary>The <c>priority</c> of a <c>send</c> frame: alerts never wait behind commands at the relay.</summary>
    public static class Priorities
    {
        public const string Alert = "alert";
        public const string Command = "command";
    }

    public const string DiscordPlatform = "discord";

    /// <summary>The error codes of a <c>send_result</c> and a <c>link_result</c>.</summary>
    public static class ChatErrors
    {
        public const string NotLinked = "not_linked";
        public const string GuildNotRegistered = "guild_not_registered";
        public const string UnknownInteraction = "unknown_interaction";
        public const string UnknownMessage = "unknown_message";
        public const string InvalidMessage = "invalid_message";
        public const string RateLimited = "rate_limited";
        public const string Busy = "busy";
        public const string EntitlementEnded = "entitlement_ended";
        public const string DiscordRefused = "discord_refused";
        public const string DiscordUnavailable = "discord_unavailable";
        public const string Timeout = "timeout";
        public const string Unsupported = "unsupported";
        public const string InvalidProof = "invalid_proof";
        public const string LimitReached = "limit_reached";

        /// <summary>
        /// Not on the wire: this process holds no open socket, or lost it and found none again
        /// within <see cref="ReconnectWait"/>, so the frame was never answered. A <c>send</c> that a
        /// socket took before it was lost is a <see cref="Timeout"/> instead.
        /// </summary>
        public const string NotConnected = "not_connected";

        /// <summary>
        /// Not on the wire: another API process holds the relay socket, so this one cannot send.
        /// Relayed Discord expects a single API process; a send that reaches another is refused at
        /// once and is not the relay's fault.
        /// </summary>
        public const string NotHeldHere = "not_held_here";

        /// <summary>Not on the wire: a frame with the same id still waits for its answer.</summary>
        public const string IdInUse = "id_in_use";

        /// <summary>
        /// Whether a send failed through the relay's fault rather than its destination's, and so
        /// counts towards relay channels stopping (design 6.1: sends refused or timed out).
        /// </summary>
        public static bool IsRelayFault(string? error) => error is
            DiscordUnavailable or Timeout or NotConnected or Busy or RateLimited or Unsupported;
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

public sealed record RelayDiscordAuthorizeRequest
{
    [JsonPropertyName("purpose")]
    public required string Purpose { get; init; }

    [JsonPropertyName("return_to")]
    public required string ReturnTo { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }
}

public sealed record RelayDiscordAuthorizeResponse
{
    [JsonPropertyName("url")]
    public string Url { get; init; } = string.Empty;
}
