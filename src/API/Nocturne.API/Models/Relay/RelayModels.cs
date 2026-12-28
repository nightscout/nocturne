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

/// <summary>What an admin's "Check now" found (<c>RelayPlanCheck</c>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RelayPlanCheckOutcome>))]
public enum RelayPlanCheckOutcome
{
    /// <summary>The plan runs: relay channels deliver, and the socket opens from the fresh token.</summary>
    [EnumMember(Value = "relaying"), JsonStringEnumMemberName("relaying")]
    Relaying,

    /// <summary>The relay answered, and the plan is still stopped.</summary>
    [EnumMember(Value = "stopped"), JsonStringEnumMemberName("stopped")]
    Stopped,

    /// <summary>The relay did not answer with a token this server accepts.</summary>
    [EnumMember(Value = "unreachable"), JsonStringEnumMemberName("unreachable")]
    Unreachable,

    /// <summary>This server has no key the relay accepts, so there is no plan to check. An admin connects again.</summary>
    [EnumMember(Value = "not_connected"), JsonStringEnumMemberName("not_connected")]
    NotConnected,
}

/// <summary>An admin's "Check now", and the status after it.</summary>
public sealed class RelayPlanCheckResponse
{
    public RelayPlanCheckOutcome Outcome { get; init; }

    public RelayStatus Status { get; init; } = new();
}

/// <summary>How the relay is doing for alert delivery (<c>RelayHealth.Judge</c>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RelayHealthState>))]
public enum RelayHealthState
{
    /// <summary>This server is not connected to the relay.</summary>
    [EnumMember(Value = "not_connected"), JsonStringEnumMemberName("not_connected")]
    NotConnected,

    [EnumMember(Value = "up"), JsonStringEnumMemberName("up")]
    Up,

    /// <summary>Relay channels still deliver: the socket is reconnecting, heartbeats are late, or a transport reports errors.</summary>
    [EnumMember(Value = "degraded"), JsonStringEnumMemberName("degraded")]
    Degraded,

    /// <summary>Relay channels do not deliver; <see cref="RelayHold"/> says why.</summary>
    [EnumMember(Value = "down"), JsonStringEnumMemberName("down")]
    Down,
}

/// <summary>Why channels on the relay do not deliver, or <see cref="None"/> when they do.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RelayHold>))]
public enum RelayHold
{
    [EnumMember(Value = "none"), JsonStringEnumMemberName("none")]
    None,

    [EnumMember(Value = "not_connected"), JsonStringEnumMemberName("not_connected")]
    NotConnected,

    /// <summary>The relay does not accept the key of this server, or this server cannot read it.</summary>
    [EnumMember(Value = "key_refused"), JsonStringEnumMemberName("key_refused")]
    KeyRefused,

    /// <summary>This server has no current plan token.</summary>
    [EnumMember(Value = "no_plan_token"), JsonStringEnumMemberName("no_plan_token")]
    NoPlanToken,

    [EnumMember(Value = "plan_ended"), JsonStringEnumMemberName("plan_ended")]
    PlanEnded,

    /// <summary>No socket to the relay for <c>RelayHealth.DownAfter</c>.</summary>
    [EnumMember(Value = "not_reachable"), JsonStringEnumMemberName("not_reachable")]
    NotReachable,

    /// <summary>The last <c>RelayHealth.FailedSendsDown</c> sends through the relay failed.</summary>
    [EnumMember(Value = "sends_failing"), JsonStringEnumMemberName("sends_failing")]
    SendsFailing,

    /// <summary>The relay reports that it cannot reach a channel's platform. Said of a channel only, never of the relay.</summary>
    [EnumMember(Value = "transport_failing"), JsonStringEnumMemberName("transport_failing")]
    TransportFailing,
}

/// <summary>Why an alert went to the fallback channels. Only a send through Nocturne Relay falls back for a hold of the relay.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RelayFallbackReason>))]
public enum RelayFallbackReason
{
    [EnumMember(Value = "not_connected"), JsonStringEnumMemberName("not_connected")]
    NotConnected,

    [EnumMember(Value = "key_refused"), JsonStringEnumMemberName("key_refused")]
    KeyRefused,

    [EnumMember(Value = "no_plan_token"), JsonStringEnumMemberName("no_plan_token")]
    NoPlanToken,

    [EnumMember(Value = "plan_ended"), JsonStringEnumMemberName("plan_ended")]
    PlanEnded,

    [EnumMember(Value = "not_reachable"), JsonStringEnumMemberName("not_reachable")]
    NotReachable,

    [EnumMember(Value = "sends_failing"), JsonStringEnumMemberName("sends_failing")]
    SendsFailing,

    [EnumMember(Value = "transport_failing"), JsonStringEnumMemberName("transport_failing")]
    TransportFailing,

    /// <summary>No status came back for the send in <c>RelayDeliveryWatch.Bound</c>.</summary>
    [EnumMember(Value = "no_status"), JsonStringEnumMemberName("no_status")]
    NoStatus,

    /// <summary>The bot did not report the send in <c>ChatBotProvider.ReportBound</c>.</summary>
    [EnumMember(Value = "no_report"), JsonStringEnumMemberName("no_report")]
    NoReport,

    /// <summary>The send failed.</summary>
    [EnumMember(Value = "send_failed"), JsonStringEnumMemberName("send_failed")]
    SendFailed,
}
