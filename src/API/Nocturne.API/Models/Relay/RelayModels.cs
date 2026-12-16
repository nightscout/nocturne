using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.API.Models.Relay;

/// <summary>What the relay says this instance's plan allows, from the entitlement token's <c>state</c>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RelayEntitlementState>))]
public enum RelayEntitlementState
{
    [EnumMember(Value = "active"), JsonStringEnumMemberName("active")]
    Active,

    /// <summary>A payment failed; everything still works until the period ends.</summary>
    [EnumMember(Value = "past_due"), JsonStringEnumMemberName("past_due")]
    PastDue,

    /// <summary>The paid period ended; everything but new OAuth connections works until <c>grace_until</c>.</summary>
    [EnumMember(Value = "grace"), JsonStringEnumMemberName("grace")]
    Grace,

    /// <summary>The relay carries nothing for this instance.</summary>
    [EnumMember(Value = "ended"), JsonStringEnumMemberName("ended")]
    Ended,
}

/// <summary>Where this instance is in connecting to the relay.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RelayConnectionPhase>))]
public enum RelayConnectionPhase
{
    [EnumMember(Value = "not_connected"), JsonStringEnumMemberName("not_connected")]
    NotConnected,

    /// <summary>A connect waits for an admin to approve its code at the relay. A reconnect keeps the old key until then.</summary>
    [EnumMember(Value = "pending"), JsonStringEnumMemberName("pending")]
    Pending,

    [EnumMember(Value = "connected"), JsonStringEnumMemberName("connected")]
    Connected,

    /// <summary>The relay no longer holds this instance's key: the instance was removed or connected again elsewhere.</summary>
    [EnumMember(Value = "key_refused"), JsonStringEnumMemberName("key_refused")]
    KeyRefused,
}

/// <summary>Why the last connect failed or the registration stopped.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RelayProblem>))]
public enum RelayProblem
{
    /// <summary>The code was refused at the relay, or approved by an account that does not own this instance.</summary>
    [EnumMember(Value = "access_denied"), JsonStringEnumMemberName("access_denied")]
    AccessDenied,

    /// <summary>Nobody approved the code before it expired.</summary>
    [EnumMember(Value = "expired_token"), JsonStringEnumMemberName("expired_token")]
    ExpiredToken,

    [EnumMember(Value = "key_refused"), JsonStringEnumMemberName("key_refused")]
    KeyRefused,

    /// <summary>The relay answered with something this instance does not accept.</summary>
    [EnumMember(Value = "invalid_response"), JsonStringEnumMemberName("invalid_response")]
    InvalidResponse,

    /// <summary>
    /// The Data Protection key ring can no longer read the stored relay key (it was lost, revoked or
    /// moved). Nothing is sent to the relay until an admin connects again, which makes a new key.
    /// </summary>
    [EnumMember(Value = "key_unreadable"), JsonStringEnumMemberName("key_unreadable")]
    KeyUnreadable,
}

/// <summary>How far this instance can trust what it knows of its entitlement.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RelayEntitlementStanding>))]
public enum RelayEntitlementStanding
{
    /// <summary>No token passed the checks.</summary>
    [EnumMember(Value = "none"), JsonStringEnumMemberName("none")]
    None,

    [EnumMember(Value = "current"), JsonStringEnumMemberName("current")]
    Current,

    /// <summary>
    /// The last valid token expired and no fresh one came. Relay channels count as not delivering,
    /// but the plan is not taken to have ended.
    /// </summary>
    [EnumMember(Value = "expired"), JsonStringEnumMemberName("expired")]
    Expired,
}

/// <summary>A relayed service's health as the relay reports it in its heartbeat.</summary>
public sealed class RelayTransportStatus
{
    /// <summary>The service, for example <c>discord</c>.</summary>
    public string Name { get; init; } = string.Empty;

    public bool Ok { get; init; }

    /// <summary>The relay's reason when it is not ok, as it sent it.</summary>
    public string? Reason { get; init; }
}

/// <summary>What the instance knows of its entitlement, for owners and admins.</summary>
public sealed class RelayEntitlementSummary
{
    public RelayEntitlementStanding Standing { get; init; }

    /// <summary>
    /// The state this instance acts on: the token's, or <see cref="RelayEntitlementState.Ended"/>
    /// once <see cref="GraceUntil"/> has passed.
    /// </summary>
    public RelayEntitlementState? State { get; init; }

    public DateTimeOffset? PaidThrough { get; init; }

    /// <summary>When everything the relay carries for this instance stops, unless the plan is paid.</summary>
    public DateTimeOffset? GraceUntil { get; init; }

    /// <summary>When the token stops counting unless a fresh one comes.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    public DateTimeOffset? FetchedAt { get; init; }

    public List<string> Features { get; init; } = [];

    /// <summary>Whether a channel that sends through the relay counts as delivering now.</summary>
    public bool RelayDelivers { get; init; }

    /// <summary>Whether owners and admins are being warned that the relay stops (<see cref="Services.Relay.RelayEntitlement.EndingSoon"/>).</summary>
    public bool EndingSoon { get; init; }
}

/// <summary>The relay socket as this process last saw it.</summary>
public sealed class RelaySocketSummary
{
    public bool Connected { get; init; }

    /// <summary>When the socket last opened or closed.</summary>
    public DateTimeOffset? Since { get; init; }

    public DateTimeOffset? LastHeartbeatAt { get; init; }

    public int? LastRoundTripMilliseconds { get; init; }

    /// <summary>Whether this process holds the socket. Another replica may hold it instead.</summary>
    public bool HeldHere { get; init; }

    public List<RelayTransportStatus> Transports { get; init; } = [];
}

/// <summary>A connect that waits for approval at the relay.</summary>
public sealed class RelayPendingConnect
{
    public string UserCode { get; init; } = string.Empty;

    public string VerificationUri { get; init; } = string.Empty;

    public string? VerificationUriComplete { get; init; }

    public DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Whether approval swaps the key of the existing registration rather than making a new one.</summary>
    public bool Reconnect { get; init; }
}

/// <summary>This instance's relay registration as Platform &gt; Administration &gt; Integrations shows it.</summary>
public sealed class RelayStatus
{
    public string RelayUrl { get; init; } = string.Empty;

    public RelayConnectionPhase Phase { get; init; }

    public string? InstanceId { get; init; }

    public DateTimeOffset? ConnectedAt { get; init; }

    public RelayPendingConnect? Pending { get; init; }

    public RelayProblem? Problem { get; init; }

    public RelayEntitlementSummary? Entitlement { get; init; }

    public RelaySocketSummary? Socket { get; init; }

    /// <summary>
    /// Whether this server has a base domain. The relay registers a server by its public origin, so
    /// without one a connect cannot start.
    /// </summary>
    public bool HasPublicOrigin { get; init; }

    /// <summary>
    /// Whether the base domain changed since the relay registered this server. The relay's sign-in
    /// sends people back only to the registered address, so sign-in through it is off until a connect again.
    /// </summary>
    public bool OriginChanged { get; init; }

    /// <summary>
    /// How many people can sign in only through Nocturne Relay. A disconnect, or a connect as a new
    /// instance, changes every relay identity, so they need recovery; turning
    /// <see cref="SignInSwitchOn"/> off stops their sign-in until it is on again.
    /// </summary>
    public int SignInOnlyWayIn { get; init; }

    /// <summary>The platform setting "Offer sign-in through Nocturne Relay" (<c>IRelaySignInSwitch</c>).</summary>
    public bool SignInSwitchOn { get; init; }
}
