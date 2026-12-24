using Nocturne.API.Services.Alerts.Providers;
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
/// last heartbeat is older than 2 minutes (see <c>StalenessThreshold</c>). The platforms the bot
/// reaches through Nocturne Relay are stored with the relay registration, not here, so that every
/// replica reads the same ones (<see cref="Relay.RelayHealth.RelayPlatforms"/>).
/// </remarks>
public sealed class BotHealthService(TimeProvider time)
{
    private static readonly TimeSpan StalenessThreshold = TimeSpan.FromMinutes(2);

    private string[] _lastPlatforms = [];
    private DateTime _lastHeartbeat = DateTime.MinValue;
    private readonly DateTime _startedAt = time.GetUtcNow().UtcDateTime;
    private readonly object _lock = new();

    /// <summary>Records a bot heartbeat with the set of currently active platforms.</summary>
    /// <param name="platforms">Array of platform identifiers (e.g. <c>"discord"</c>, <c>"telegram"</c>) reported by the bot.</param>
    public void Record(string[] platforms)
    {
        lock (_lock)
        {
            _lastPlatforms = platforms;
            _lastHeartbeat = time.GetUtcNow().UtcDateTime;
        }
    }

    /// <summary>
    /// Whether nothing sends a message on the platform of <paramref name="channelType"/>: the bot does not
    /// reach it, or has not been heard from for <c>StalenessThreshold</c>. That runs from the start of this
    /// process until the first heartbeat, so a restart of the API alone does not count as a stopped bot.
    /// </summary>
    public bool CannotSend(ChannelType channelType)
    {
        if (ChannelDestinations.PlatformOf(channelType) is not { } platform)
            return false;
        lock (_lock)
        {
            var heard = _lastHeartbeat != DateTime.MinValue;
            return time.GetUtcNow().UtcDateTime - (heard ? _lastHeartbeat : _startedAt) > StalenessThreshold
                || (heard && !_lastPlatforms.Contains(platform));
        }
    }

    /// <summary>
    /// Returns the current availability status for every known <see cref="ChannelType"/>.
    /// </summary>
    /// <param name="relay">
    /// Nocturne Relay now: a channel on it is marked so, and is unavailable while it does not
    /// deliver on its platform. Null when the relay carries nothing.
    /// </param>
    /// <returns>A read-only list of <see cref="ChannelStatusEntry"/> — one entry per <see cref="ChannelType"/>.</returns>
    public IReadOnlyList<ChannelStatusEntry> GetChannelStatuses(Relay.RelayHealth? relay = null)
    {
        string[] platforms;
        DateTime heartbeat;

        lock (_lock)
        {
            platforms = _lastPlatforms;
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

                entry.ViaRelay = relay?.IsRelayed(ct) == true;
                entry.FallsBack = ChatBotProvider.SupportedChannelTypes.Contains(ct);
                if (!reportedPlatforms.Contains(platform))
                {
                    entry.Status = ChannelStatus.Unavailable;
                    entry.Reason = ChannelUnavailableReason.AdapterNotConfigured;
                }
                else if (entry.ViaRelay && relay!.HoldOn(ct) != Nocturne.API.Models.Relay.RelayHold.None)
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

    /// <summary>Whether an alert that this channel cannot send goes to the fallback channels.</summary>
    public bool FallsBack { get; set; }
}
