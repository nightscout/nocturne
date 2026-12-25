using Nocturne.API.Models.Relay;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Relay;

/// <summary>What the process holding the socket reports of it each time it renews the lease.</summary>
/// <param name="Open">Whether the socket is open.</param>
/// <param name="ChangedAt">When the socket last opened or closed.</param>
/// <param name="HeartbeatAt">When the relay last answered a heartbeat; null before the first answer.</param>
/// <param name="Transports">The relay's status of each transport, as its last heartbeat answer gave it.</param>
public sealed record RelaySocketReport(
    bool Open,
    DateTimeOffset? ChangedAt,
    DateTimeOffset? HeartbeatAt,
    IReadOnlyList<RelayTransportStatus> Transports)
{
    public static readonly RelaySocketReport Closed = new(false, null, null, []);
}

/// <summary>
/// The socket as the registration row last recorded it: the holder's report, its lease, and how
/// many sends through the relay failed in a row through the relay's fault, the last of them at
/// <paramref name="SendFailedAt"/>.
/// </summary>
public sealed record RelaySocketRecord(
    RelaySocketReport Report,
    DateTimeOffset? LeaseExpiresAt,
    int SendFailures,
    DateTimeOffset? SendFailedAt = null)
{
    public static readonly RelaySocketRecord None = new(RelaySocketReport.Closed, null, 0);
}

/// <summary>Whether channels on the relay deliver at one instant, and how the relay is doing.</summary>
/// <param name="State">How the relay is doing.</param>
/// <param name="Hold">Why channels on the relay do not deliver, or <see cref="RelayHold.None"/> when they do.</param>
/// <param name="DownSince">Since when the relay was not heard from, when that is why it is down.</param>
/// <param name="Transports">The relay's status of each transport, by name, which is the platform's name.</param>
public sealed record RelayHealth(
    RelayHealthState State,
    RelayHold Hold,
    DateTimeOffset? DownSince,
    IReadOnlyDictionary<string, RelayTransportStatus> Transports)
{
    /// <summary>How long with no socket before relay channels stop counting as delivering.</summary>
    public static readonly TimeSpan DownAfter = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long after a heartbeat the next one counts as late: the longest heartbeat this side keeps
    /// (<see cref="RelaySocketSession.MaxHeartbeatSeconds"/>) plus three ticks of the worker that
    /// reports it.
    /// </summary>
    public static readonly TimeSpan LateHeartbeat =
        TimeSpan.FromSeconds(RelaySocketSession.MaxHeartbeatSeconds) + RelayWorker.TickInterval * 3;

    /// <summary>
    /// How long with no heartbeat answered before an open socket counts as down: three heartbeats
    /// missed. A socket whose peer went away without closing it stays open on this side until TCP
    /// gives up, which takes far longer.
    /// </summary>
    public static readonly TimeSpan SilentDown =
        TimeSpan.FromSeconds(RelaySocketSession.MaxHeartbeatSeconds * 3) + RelayWorker.TickInterval * 3;

    /// <summary>
    /// How long after the holder last renewed its lease its report of an open socket stops counting:
    /// a holder that died, or lost the database, says nothing more.
    /// </summary>
    public static readonly TimeSpan StaleReport = TimeSpan.FromSeconds(30);

    /// <summary>How many sends the relay fails in a row before relay channels stop counting as delivering.</summary>
    public const int FailedSendsDown = 3;

    /// <summary>
    /// How long relay channels stop counting as delivering after <see cref="FailedSendsDown"/> failed
    /// sends. After it the next send through the relay tries it again: one that arrives clears the
    /// count, one that fails holds the channels for this long again.
    /// </summary>
    public static readonly TimeSpan SendsFailingHold = TimeSpan.FromMinutes(5);

    public static readonly RelayHealth NotConnected =
        new(RelayHealthState.NotConnected, RelayHold.NotConnected, null, new Dictionary<string, RelayTransportStatus>());

    /// <summary>
    /// The chat platforms the bot reaches through the relay; null when that is not known, and then
    /// every chat platform counts as on the relay, so that a channel which might use it falls back.
    /// </summary>
    public IReadOnlySet<string>? RelayPlatforms { get; init; } = new HashSet<string>();

    /// <summary>The health when the registration could not be read: every channel that might use the relay falls back.</summary>
    public static RelayHealth Unreadable(IReadOnlySet<string>? relayPlatforms) =>
        new(RelayHealthState.Down, RelayHold.NotReachable, null, new Dictionary<string, RelayTransportStatus>())
        {
            RelayPlatforms = relayPlatforms,
        };

    /// <summary>Whether channels on the relay deliver.</summary>
    public bool Delivers => Hold == RelayHold.None;

    /// <summary>
    /// Whether channels on the relay deliver only because the <see cref="SendsFailingHold"/> ran out:
    /// the next send tries the relay again, and none has arrived through it since the failures.
    /// </summary>
    public bool RetryingAfterFailedSends { get; init; }

    /// <summary>Whether a channel of <paramref name="channelType"/> sends through the relay.</summary>
    public bool IsRelayed(ChannelType channelType) =>
        ChannelDestinations.PlatformOf(channelType) is { } platform && IsRelayedPlatform(platform);

    /// <summary>Whether the bot reaches <paramref name="platform"/> through the relay.</summary>
    public bool IsRelayedPlatform(string platform) => RelayPlatforms?.Contains(platform) ?? true;

    /// <summary>Whether any platform goes, or may go, through the relay.</summary>
    public bool AnyRelayed => RelayPlatforms is not { Count: 0 };

    /// <summary>
    /// Why a channel of <paramref name="channelType"/> on the relay does not deliver: the relay's
    /// hold, else <see cref="RelayHold.TransportFailing"/> when the relay reports its platform failing;
    /// <see cref="RelayHold.None"/> when it delivers.
    /// </summary>
    public RelayHold HoldOn(ChannelType channelType) =>
        Hold != RelayHold.None ? Hold
        : ChannelDestinations.PlatformOf(channelType) is { } platform
          && Transports.TryGetValue(platform, out var transport) && !transport.Ok ? RelayHold.TransportFailing
        : RelayHold.None;

    /// <summary>Why channels on the relay do not deliver, for a delivery's error; null when they do.</summary>
    public string? Reason => ReasonOf(Hold);

    /// <summary>Why a channel of <paramref name="channelType"/> on the relay does not deliver; null when it does.</summary>
    public string? ReasonOn(ChannelType channelType) => ReasonOf(HoldOn(channelType));

    private string? ReasonOf(RelayHold hold) => hold switch
    {
        RelayHold.None => null,
        RelayHold.NotConnected => "This server is not connected to Nocturne Relay",
        RelayHold.KeyRefused => "Nocturne Relay does not accept the key of this server",
        RelayHold.NoPlanToken => "This server has no current Nocturne Relay plan token",
        RelayHold.PlanEnded => "The Nocturne Relay plan of this server has ended",
        RelayHold.NotReachable => DownSince is { } since && since != DateTimeOffset.MinValue
            ? $"Nocturne Relay stopped at {since.UtcDateTime:yyyy-MM-dd HH:mm} UTC"
            : "Nocturne Relay cannot be reached",
        RelayHold.SendsFailing => $"The last {FailedSendsDown} sends through Nocturne Relay failed",
        RelayHold.TransportFailing => "Nocturne Relay cannot deliver to this platform now",
        _ => "Nocturne Relay cannot deliver",
    };

    /// <summary>
    /// Judges the relay at <paramref name="now"/> from the registration, its stored token and the
    /// socket record.
    /// </summary>
    /// <remarks>
    /// The socket is down from the moment its holder reported it closed, or, when the holder stopped
    /// renewing its lease for <see cref="StaleReport"/>, from its last renewal; never from before the
    /// registration connected. Down for less than <see cref="DownAfter"/> is a reconnect, which still
    /// delivers: the adapter waits for it, and a relay deploy closes every socket for a few seconds.
    /// An open socket the relay has not answered on for <see cref="SilentDown"/> is down as well.
    /// </remarks>
    public static RelayHealth Judge(
        RelayRegistrationSummary registration,
        RelayEntitlement? entitlement,
        DateTimeOffset now)
    {
        if (!registration.IsConnected)
            return NotConnected with { RelayPlatforms = registration.RelayPlatforms ?? new HashSet<string>() };

        var health = JudgeConnected(registration, entitlement, now);
        return health with
        {
            RelayPlatforms = registration.RelayPlatforms,
            RetryingAfterFailedSends = health.Delivers && registration.Socket?.SendFailures >= FailedSendsDown,
        };
    }

    private static RelayHealth JudgeConnected(
        RelayRegistrationSummary registration,
        RelayEntitlement? entitlement,
        DateTimeOffset now)
    {
        var socket = registration.Socket ?? RelaySocketRecord.None;
        var transports = socket.Report.Transports
            .GroupBy(t => t.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        if (registration.DiscordWithdrawn)
            transports[RelayProtocol.DiscordPlatform] = new RelayTransportStatus
            {
                Name = RelayProtocol.DiscordPlatform,
                Ok = false,
                Reason = RelayRegistrationSummary.DiscordWithdrawnReason,
            };

        if (registration.Problem is RelayProblem.KeyRefused or RelayProblem.KeyUnreadable)
            return new(RelayHealthState.Down, RelayHold.KeyRefused, null, transports);
        if (entitlement is null || !entitlement.IsCurrent(now))
            return new(RelayHealthState.Down, RelayHold.NoPlanToken, null, transports);
        if (!entitlement.RelayDelivers(now))
            return new(RelayHealthState.Down, RelayHold.PlanEnded, null, transports);

        var renewedAt = socket.LeaseExpiresAt - RelayWorker.LeaseDuration;
        var open = socket.Report.Open && renewedAt is { } renewed && now - renewed <= StaleReport;
        if (!open)
        {
            var since = socket.Report.Open ? renewedAt : socket.Report.ChangedAt;
            if (registration.ConnectedAt is { } connectedAt && (since is null || connectedAt > since))
                since = connectedAt;
            var downSince = since ?? DateTimeOffset.MinValue;
            if (now - downSince >= DownAfter)
                return new(RelayHealthState.Down, RelayHold.NotReachable, downSince, transports);
        }

        var lastHeard = socket.Report.HeartbeatAt ?? socket.Report.ChangedAt;
        if (open && lastHeard is { } heard && now - heard > SilentDown)
            return new(RelayHealthState.Down, RelayHold.NotReachable, heard, transports);

        if (socket.SendFailures >= FailedSendsDown
            && (socket.SendFailedAt is not { } failedAt || now - failedAt < SendsFailingHold))
            return new(RelayHealthState.Down, RelayHold.SendsFailing, null, transports);

        if (!open)
            return new(RelayHealthState.Degraded, RelayHold.None, null, transports);

        var late = lastHeard is null || now - lastHeard > LateHeartbeat;
        return late || transports.Values.Any(t => !t.Ok)
            ? new(RelayHealthState.Degraded, RelayHold.None, null, transports)
            : new(RelayHealthState.Up, RelayHold.None, null, transports);
    }
}
