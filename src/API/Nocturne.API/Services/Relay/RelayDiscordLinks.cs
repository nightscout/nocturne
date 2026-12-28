using System.Net;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Nocturne.API.Services.Relay;

/// <summary>The two relayed Discord authorizations (wire protocol v1.4 section 7).</summary>
public static class RelayDiscordPurposes
{
    /// <summary>Signs a person in with Discord to name their account for a link.</summary>
    public const string Link = "link";

    /// <summary>Adds the relay's Discord bot to a server the person manages.</summary>
    public const string Install = "install";

    public static bool IsKnown(string? purpose) => purpose is Link or Install;
}

/// <summary>What a relay-signed link claim names, once checked for this instance and this flow.</summary>
/// <param name="Purpose">The flow the claim is for (<see cref="RelayDiscordPurposes"/>).</param>
/// <param name="UserId">The Discord user, for <see cref="RelayDiscordPurposes.Link"/>.</param>
/// <param name="Username">That user's name, for <see cref="RelayDiscordPurposes.Link"/>; null when the claim gives none.</param>
/// <param name="GuildId">The server the bot joined, for <see cref="RelayDiscordPurposes.Install"/>.</param>
/// <param name="ExpiresAt">When the claim stops being accepted.</param>
public sealed record RelayDiscordClaim(string Purpose, string? UserId, string? Username, string? GuildId, DateTimeOffset ExpiresAt);

/// <summary>The relay's Discord authorization address, or why there is none.</summary>
public sealed record RelayDiscordAuthorizeOutcome(string? Url, string? Error)
{
    /// <summary>This instance holds no relay registration that offers Discord.</summary>
    public const string NotOffered = "not_offered";

    /// <summary>The relay plan of this instance has ended, or its token is not current.</summary>
    public const string PlanEnded = "plan_ended";

    /// <summary>The relay did not answer.</summary>
    public const string Unreachable = "relay_unreachable";

    /// <summary>The relay answered with an address that is not Discord's.</summary>
    public const string UnexpectedAddress = "unexpected_address";

    internal static RelayDiscordAuthorizeOutcome Refused(string error) => new(null, error);
}

/// <summary>
/// The relayed Discord sign-ins of wire protocol v1.4 section 7: asks the relay for the Discord
/// authorization address, and checks the claim the relay returns with the person.
/// </summary>
/// <remarks>
/// A claim is the relay's word that a Discord user (or a server) belongs to the flow this instance
/// started: it is signed with the relay's keys, names this instance, and echoes the flow's state.
/// For a link it is also the proof the relay asks for before it routes that user here, so it is
/// kept (<see cref="IRelayDiscordStore.SaveProofAsync"/>) until the person's link reaches the relay.
/// </remarks>
public sealed class RelayDiscordLinks(
    IRelayRegistrationStore registrations,
    IRelayDiscordStore store,
    RelayClient client,
    RelayEntitlements entitlements,
    RelayChat chat,
    IOptions<RelayOptions> options,
    TimeProvider time,
    ILogger<RelayDiscordLinks> logger)
{
    /// <summary>The relay's cap on the state it carries through Discord.</summary>
    public const int MaxStateLength = 128;

    /// <summary>How far ahead of this clock a claim's issue time may be.</summary>
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(1);

    /// <summary>The relay's claims last 15 minutes; one that says it lasts longer was not made by it.</summary>
    private static readonly TimeSpan MaxClaimLifetime = TimeSpan.FromMinutes(16);

    public async Task<RelayDiscordAuthorizeOutcome> AuthorizeAsync(string purpose, string returnTo, string state, CancellationToken ct)
    {
        var registration = await registrations.ReadAsync(ct);
        if (registration is not { InstanceId: not null, Key: { } key }
            || !(await store.ReadAsync(ct)).Offered)
            return RelayDiscordAuthorizeOutcome.Refused(RelayDiscordAuthorizeOutcome.NotOffered);

        var request = new RelayDiscordAuthorizeRequest { Purpose = purpose, ReturnTo = returnTo, State = state };
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                if (entitlements.Stored(registration) is not { } entitlement || !entitlement.RelayDelivers(time.GetUtcNow()))
                    return RelayDiscordAuthorizeOutcome.Refused(RelayDiscordAuthorizeOutcome.PlanEnded);

                var response = await client.AuthorizeDiscordAsync(key, registration.EntitlementToken!, request, ct);
                if (response.Value is { Url.Length: > 0 } value)
                    return IsDiscordAddress(value.Url)
                        ? new RelayDiscordAuthorizeOutcome(value.Url, null)
                        : RelayDiscordAuthorizeOutcome.Refused(RelayDiscordAuthorizeOutcome.UnexpectedAddress);

                if (attempt == 0 && response is { Status: HttpStatusCode.Unauthorized, Error: RelayProtocol.Errors.InvalidToken })
                {
                    await entitlements.RefreshAsync(registration, ct);
                    registration = await registrations.ReadAsync(ct);
                    continue;
                }

                logger.LogWarning("The relay refused a Discord authorization: {Status} {Error}", (int)response.Status, response.Error);
                return RelayDiscordAuthorizeOutcome.Refused(response.Error switch
                {
                    RelayProtocol.Errors.EntitlementEnded => RelayDiscordAuthorizeOutcome.PlanEnded,
                    RelayProtocol.Errors.Unsupported => RelayDiscordAuthorizeOutcome.NotOffered,
                    { } error => error,
                    null => RelayDiscordAuthorizeOutcome.Unreachable,
                });
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not reach the relay for a Discord authorization");
            return RelayDiscordAuthorizeOutcome.Refused(RelayDiscordAuthorizeOutcome.Unreachable);
        }
    }

    private static bool IsDiscordAddress(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri is { Scheme: "https", Host: "discord.com", IsDefaultPort: true, UserInfo: "" };

    /// <summary>
    /// The claim, when the relay signed it for this instance and for the flow that sent
    /// <paramref name="state"/>, and it has not expired; null otherwise.
    /// </summary>
    public async Task<RelayDiscordClaim?> ReadClaimAsync(string claim, string state, CancellationToken ct)
    {
        var registration = await registrations.ReadAsync(ct);
        if (registration.InstanceId is not { } instanceId)
            return null;

        var body = await entitlements.ReadSignedAsync<ClaimBody>(claim, RelayProtocol.LinkClaimType, ct);
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        if (body is null
            || body.Iss != options.Value.ExpectedIssuer
            || !string.Equals(body.Aud, instanceId, StringComparison.OrdinalIgnoreCase)
            || body.State is null
            || !string.Equals(body.State, state, StringComparison.Ordinal)
            || body.Exp <= now
            || body.Exp > now + (long)MaxClaimLifetime.TotalSeconds
            || body.Iat > now + (long)ClockSkew.TotalSeconds)
            return null;

        var expires = DateTimeOffset.FromUnixTimeSeconds(body.Exp);

        return body.Purpose switch
        {
            RelayDiscordPurposes.Link when RelayDiscordIds.IsSnowflake(body.Sub) =>
                new RelayDiscordClaim(RelayDiscordPurposes.Link, body.Sub, body.Username, null, expires),
            RelayDiscordPurposes.Install when RelayDiscordIds.IsSnowflake(body.GuildId) =>
                new RelayDiscordClaim(RelayDiscordPurposes.Install, null, null, body.GuildId, expires),
            _ => null,
        };
    }

    /// <summary>Keeps a link claim as the proof the relay asks for before it routes its user here.</summary>
    public async Task KeepProofAsync(string claim, RelayDiscordClaim read, CancellationToken ct)
    {
        if (read is not { Purpose: RelayDiscordPurposes.Link, UserId: { } userId })
            return;

        var keptUntil = time.GetUtcNow() + RelayInboundForwarder.ProofKeptFor;
        await store.SaveProofAsync(new RelayLinkProof(userId, claim, read.ExpiresAt < keptUntil ? read.ExpiresAt : keptUntil), ct);
        chat.WakeDirectory();
    }

    private sealed record ClaimBody
    {
        [JsonPropertyName("iss")]
        public string? Iss { get; init; }

        [JsonPropertyName("aud")]
        public string? Aud { get; init; }

        [JsonPropertyName("sub")]
        public string? Sub { get; init; }

        [JsonPropertyName("purpose")]
        public string? Purpose { get; init; }

        [JsonPropertyName("username")]
        public string? Username { get; init; }

        [JsonPropertyName("guild_id")]
        public string? GuildId { get; init; }

        [JsonPropertyName("state")]
        public string? State { get; init; }

        [JsonPropertyName("iat")]
        public long Iat { get; init; }

        [JsonPropertyName("exp")]
        public long Exp { get; init; }
    }
}
