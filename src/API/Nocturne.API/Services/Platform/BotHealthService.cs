using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Platform;

/// <summary>
/// In-memory singleton that tracks bot heartbeat state and derives per-channel availability.
/// The bot framework posts heartbeats containing the active platform list; this service converts
/// those heartbeats into <see cref="ChannelStatusEntry"/> records reflecting whether each
/// <see cref="ChannelType"/> is available, degraded (heartbeat stale), or unavailable (adapter not configured).
/// </summary>
/// <remarks>
/// The heartbeat only speaks for the bot's adapters, so a channel type the bot does not deliver
/// is reported available regardless of heartbeat state. Bot-backed channels are degraded if the
/// last heartbeat is older than 2 minutes (see <c>StalenessThreshold</c>). The heartbeat also
/// names the platforms the bot reaches through Nocturne Relay; a channel on one of them delivers
/// only while the relay does (<see cref="Relay.RelayChannelGate"/>). Each replica keeps what the
/// heartbeats it received said.
/// </remarks>
public sealed class BotHealthService(TimeProvider time)
{
    private static readonly TimeSpan StalenessThreshold = TimeSpan.FromMinutes(2);

    private string[] _lastPlatforms = [];
    private IReadOnlySet<string> _relayPlatforms = new HashSet<string>();
    private DateTime _lastHeartbeat = DateTime.MinValue;
    private readonly object _lock = new();

    /// <summary>Records a bot heartbeat with the set of currently active platforms.</summary>
    /// <param name="platforms">Array of platform identifiers (e.g. <c>"discord"</c>, <c>"telegram"</c>) reported by the bot.</param>
    /// <param name="relayPlatforms">The platforms among them the bot reaches through Nocturne Relay.</param>
    public void Record(string[] platforms, string[]? relayPlatforms = null)
    {
        lock (_lock)
        {
            _lastPlatforms = platforms;
            _relayPlatforms = (relayPlatforms ?? []).Where(platforms.Contains).ToHashSet(StringComparer.Ordinal);
            _lastHeartbeat = time.GetUtcNow().UtcDateTime;
        }
    }

    /// <summary>Whether a channel of <paramref name="channelType"/> sends through Nocturne Relay.</summary>
    public bool IsRelayed(ChannelType channelType)
    {
        if (ChannelDestinations.PlatformOf(channelType) is not { } platform)
            return false;

        lock (_lock)
            return _relayPlatforms.Contains(platform);
    }

    /// <summary>Whether any platform goes through Nocturne Relay.</summary>
    public bool AnyRelayed
    {
        get
        {
            lock (_lock)
                return _relayPlatforms.Count > 0;
        }
    }

    /// <summary>
    /// Returns the current availability status for every known <see cref="ChannelType"/>.
    /// </summary>
    /// <param name="relayDelivers">
    /// Whether Nocturne Relay delivers now; a channel on it is unavailable while it does not.
    /// </param>
    /// <returns>A read-only list of <see cref="ChannelStatusEntry"/> — one entry per <see cref="ChannelType"/>.</returns>
    public IReadOnlyList<ChannelStatusEntry> GetChannelStatuses(bool relayDelivers = true)
    {
        string[] platforms;
        IReadOnlySet<string> relayed;
        DateTime heartbeat;

        lock (_lock)
        {
            platforms = _lastPlatforms;
            relayed = _relayPlatforms;
            heartbeat = _lastHeartbeat;
        }

        var reportedPlatforms = platforms.ToHashSet();

        var isStale = heartbeat != DateTime.MinValue
            && time.GetUtcNow().UtcDateTime - heartbeat > StalenessThreshold;

        return Enum.GetValues<ChannelType>()
            .Select(ct =>
            {
                var entry = new ChannelStatusEntry
                {
                    ChannelType = ct,
                    Status = ChannelStatus.Available,
                    Offered = ChannelDestinations.Offered.Contains(ct),
                    RequiresDestination = ChannelDestinations.RequiresDestination(ct),
                    RequiresLink = ChannelDestinations.ResolvesFromLinkedIdentity(ct),
                    DeliversWhileClosed = Nocturne.API.Services.SetupHub.AlertDeliveryCheck.DeliversWhileClosed(ct),
                };

                var platform = ChannelDestinations.PlatformOf(ct);
                if (platform is null)
                {
                    return entry;
                }

                entry.ViaRelay = relayed.Contains(platform);
                if (!reportedPlatforms.Contains(platform))
                {
                    entry.Status = ChannelStatus.Unavailable;
                    entry.Reason = ChannelUnavailableReason.AdapterNotConfigured;
                }
                else if (entry.ViaRelay && !relayDelivers)
                {
                    entry.Status = ChannelStatus.Unavailable;
                    entry.Reason = ChannelUnavailableReason.RelayUnavailable;
                }
                else if (isStale)
                {
                    entry.Status = ChannelStatus.Degraded;
                    entry.Reason = ChannelUnavailableReason.HeartbeatStale;
                }

                return entry;
            })
            .ToList();
    }
}

/// <summary>Represents the derived availability status of a single alert delivery channel.</summary>
public class ChannelStatusEntry
{
    public ChannelType ChannelType { get; set; }
    public ChannelStatus Status { get; set; }
    public ChannelUnavailableReason? Reason { get; set; }

    /// <summary>Whether the rule editor may add a channel of this type.</summary>
    public bool Offered { get; set; }

    /// <summary>Whether the user must supply this channel's destination for it to deliver.</summary>
    public bool RequiresDestination { get; set; }

    /// <summary>Whether this channel's destination comes from the caller's linked chat identity.</summary>
    public bool RequiresLink { get; set; }

    /// <inheritdoc cref="Nocturne.API.Services.SetupHub.AlertDeliveryCheck.DeliversWhileClosed"/>
    public bool DeliversWhileClosed { get; set; }

    /// <summary>Whether this channel sends through Nocturne Relay.</summary>
    public bool ViaRelay { get; set; }
}
