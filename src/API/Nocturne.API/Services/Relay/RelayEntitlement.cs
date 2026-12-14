using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.API.Models.Relay;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// An entitlement token that passed every check: signed by the relay, issued by it, naming this
/// instance and bound to its key (<c>cnf.jkt</c>, RFC 7800).
/// </summary>
/// <remarks>
/// The instance acts on the last valid token until it expires, whether or not the relay can be
/// reached. After that, relay channels count as not delivering (<see cref="RelayDelivers"/>), but
/// the plan is never taken to have ended for want of a token: only a token says that.
/// </remarks>
public sealed record RelayEntitlement(
    string Token,
    string InstanceId,
    string KeyThumbprint,
    RelayEntitlementState State,
    DateTimeOffset? PaidThrough,
    DateTimeOffset? GraceUntil,
    IReadOnlyList<string> Features,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt)
{
    /// <summary>Why <see cref="TryRead"/> refused a token.</summary>
    public enum Refusal
    {
        None,

        /// <summary>No key of the relay's has the token's <c>kid</c>; the key set may be stale.</summary>
        UnknownSigningKey,

        Invalid,
    }

    /// <summary>
    /// The token, if the relay signed it with one of <paramref name="relayKeys"/> and it is valid at
    /// <paramref name="now"/> for <paramref name="instanceId"/> and the key with thumbprint
    /// <paramref name="keyThumbprint"/>.
    /// </summary>
    public static bool TryAccept(
        string? token,
        IReadOnlyDictionary<string, RelayPublicJwk> relayKeys,
        string expectedIssuer,
        string instanceId,
        string keyThumbprint,
        DateTimeOffset now,
        [NotNullWhen(true)] out RelayEntitlement? entitlement,
        out Refusal refusal) =>
        TryRead(token, relayKeys, expectedIssuer, instanceId, keyThumbprint, now, out entitlement, out refusal);

    /// <summary>
    /// A token <see cref="TryAccept"/> passed before it was stored, read again for the registration
    /// it was stored with. Its signature is not checked again, so no read needs the relay's keys,
    /// and it is returned after it expires, so the instance can say it expired.
    /// </summary>
    public static bool TryReadStored(
        string? token, string expectedIssuer, string instanceId, string keyThumbprint,
        [NotNullWhen(true)] out RelayEntitlement? entitlement) =>
        TryRead(token, null, expectedIssuer, instanceId, keyThumbprint, null, out entitlement, out _);

    /// <summary>When a stored token was issued, read without any other check; null when it does not decode.</summary>
    public static DateTimeOffset? IssuedAtOf(string? token) =>
        RelayJose.TryRead<Claims>(token, RelayProtocol.EntitlementType, null, out _, out var claims)
            ? DateTimeOffset.FromUnixTimeSeconds(claims.Iat)
            : null;

    private static bool TryRead(
        string? token,
        IReadOnlyDictionary<string, RelayPublicJwk>? relayKeys,
        string expectedIssuer,
        string instanceId,
        string keyThumbprint,
        DateTimeOffset? now,
        [NotNullWhen(true)] out RelayEntitlement? entitlement,
        out Refusal refusal)
    {
        entitlement = null;
        if (!RelayJose.TryRead<Claims>(token, RelayProtocol.EntitlementType, relayKeys, out var keyId, out var claims))
        {
            refusal = relayKeys is not null && keyId is not null && !relayKeys.ContainsKey(keyId)
                ? Refusal.UnknownSigningKey
                : Refusal.Invalid;
            return false;
        }

        refusal = Refusal.Invalid;
        if (claims.Iss != expectedIssuer
            || claims.Sub != instanceId
            || claims.Cnf?.Jkt != keyThumbprint
            || claims.State is not { } state
            || !Enum.IsDefined(state))
        {
            return false;
        }

        var issuedAt = DateTimeOffset.FromUnixTimeSeconds(claims.Iat);
        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(claims.Exp);
        if (expiresAt <= issuedAt || now is { } at && (issuedAt > at + RelayProtocol.ClockSkew || expiresAt <= at))
            return false;

        refusal = Refusal.None;
        entitlement = new RelayEntitlement(
            token!,
            claims.Sub,
            keyThumbprint,
            state,
            At(claims.PaidThrough),
            At(claims.GraceUntil),
            claims.Features ?? [],
            issuedAt,
            expiresAt);
        return true;
    }

    public bool IsCurrent(DateTimeOffset now) => now < ExpiresAt;

    /// <summary>
    /// The state to act on: the token's, or <see cref="RelayEntitlementState.Ended"/> once
    /// <see cref="GraceUntil"/> has passed, so a relayed alert never counts as delivering past the
    /// date the relay gave for everything to stop.
    /// </summary>
    public RelayEntitlementState StateAt(DateTimeOffset now) =>
        GraceUntil is { } until && now >= until ? RelayEntitlementState.Ended : State;

    /// <summary>Whether a channel that sends through the relay counts as delivering at <paramref name="now"/>.</summary>
    public bool RelayDelivers(DateTimeOffset now) => IsCurrent(now) && StateAt(now) != RelayEntitlementState.Ended;

    /// <summary>
    /// Whether owners and admins are warned that the relay stops: from a failed payment, through
    /// grace, and from <see cref="RelayProtocol.EndingWarning"/> before <see cref="GraceUntil"/>.
    /// </summary>
    public bool EndingSoon(DateTimeOffset now) =>
        StateAt(now) != RelayEntitlementState.Ended
        && (State is RelayEntitlementState.PastDue or RelayEntitlementState.Grace
            || GraceUntil is { } until && now >= until - RelayProtocol.EndingWarning);

    private static DateTimeOffset? At(long? seconds) =>
        seconds is { } s ? DateTimeOffset.FromUnixTimeSeconds(s) : null;

    private sealed record Claims
    {
        [JsonPropertyName("iss")]
        public string? Iss { get; init; }

        [JsonPropertyName("sub")]
        public string Sub { get; init; } = string.Empty;

        [JsonPropertyName("cnf")]
        public Confirmation? Cnf { get; init; }

        [JsonPropertyName("state")]
        public RelayEntitlementState? State { get; init; }

        [JsonPropertyName("paid_through")]
        public long? PaidThrough { get; init; }

        [JsonPropertyName("grace_until")]
        public long? GraceUntil { get; init; }

        [JsonPropertyName("features")]
        public List<string>? Features { get; init; }

        [JsonPropertyName("limits")]
        public Dictionary<string, JsonElement>? Limits { get; init; }

        [JsonPropertyName("iat")]
        public long Iat { get; init; }

        [JsonPropertyName("exp")]
        public long Exp { get; init; }
    }

    private sealed record Confirmation
    {
        [JsonPropertyName("jkt")]
        public string? Jkt { get; init; }
    }
}
