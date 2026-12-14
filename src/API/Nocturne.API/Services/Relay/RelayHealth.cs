using Nocturne.API.Models.Relay;

namespace Nocturne.API.Services.Relay;

/// <summary>What the process holding the socket reports of it each time it renews the lease.</summary>
/// <param name="ChangedAt">When the socket last opened or closed.</param>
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
/// many sends through the relay failed in a row.
/// </summary>
public sealed record RelaySocketRecord(
    RelaySocketReport Report,
    DateTimeOffset? LeaseExpiresAt,
    int SendFailures)
{
    public static readonly RelaySocketRecord None = new(RelaySocketReport.Closed, null, 0);
}

/// <summary>Whether channels on the relay deliver at one instant, and how the relay is doing.</summary>
/// <param name="DownSince">Since when no socket was open, when that is why the relay is down.</param>
/// <param name="Transports">The relay's status of each transport, by name.</param>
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
    /// How long after the holder last renewed its lease its report of an open socket stops counting:
    /// a holder that died, or lost the database, says nothing more.
    /// </summary>
    public static readonly TimeSpan StaleReport = TimeSpan.FromSeconds(30);

    /// <summary>How many sends through the relay fail in a row before relay channels stop counting as delivering.</summary>
    public const int FailedSendsDown = 3;

    public static readonly RelayHealth NotConnected =
        new(RelayHealthState.NotConnected, RelayHold.NotConnected, null, new Dictionary<string, RelayTransportStatus>());

    /// <summary>Whether channels on the relay deliver.</summary>
    public bool Delivers => Hold == RelayHold.None;

    /// <summary>Why channels on the relay do not deliver, for a delivery's error; null when they do.</summary>
    public string? Reason => Hold switch
    {
        RelayHold.None => null,
        RelayHold.NotConnected => "This server is not connected to Nocturne Relay",
        RelayHold.KeyRefused => "Nocturne Relay does not accept the key of this server",
        RelayHold.NoPlanToken => "This server has no current Nocturne Relay plan token",
        RelayHold.PlanEnded => "The Nocturne Relay plan of this server has ended",
        RelayHold.NotReachable => DownSince is { } since && since != DateTimeOffset.MinValue
            ? $"Nocturne Relay is not reachable since {since.UtcDateTime:yyyy-MM-dd HH:mm} UTC"
            : "Nocturne Relay is not reachable",
        RelayHold.SendsFailing => $"The last {FailedSendsDown} sends through Nocturne Relay failed",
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
    /// </remarks>
    public static RelayHealth Judge(
        RelayRegistrationSummary registration,
        RelayEntitlement? entitlement,
        DateTimeOffset now)
    {
        if (!registration.IsConnected)
            return NotConnected;

        var socket = registration.Socket ?? RelaySocketRecord.None;
        var transports = socket.Report.Transports
            .GroupBy(t => t.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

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

        if (socket.SendFailures >= FailedSendsDown)
            return new(RelayHealthState.Down, RelayHold.SendsFailing, null, transports);

        if (!open)
            return new(RelayHealthState.Degraded, RelayHold.None, null, transports);

        var lastHeard = socket.Report.HeartbeatAt ?? socket.Report.ChangedAt;
        var late = lastHeard is null || now - lastHeard > LateHeartbeat;
        return late || transports.Values.Any(t => !t.Ok)
            ? new(RelayHealthState.Degraded, RelayHold.None, null, transports)
            : new(RelayHealthState.Up, RelayHold.None, null, transports);
    }
}
