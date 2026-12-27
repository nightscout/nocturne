using Nocturne.API.Services.Alerts.Providers;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Platform;

/// <summary>
/// In-memory singleton that tracks bot heartbeat state and derives per-channel availability.
/// The bot framework posts heartbeats containing the active platform list; this service converts
/// those heartbeats into <see cref="ChannelStatusEntry"/> records reflecting whether each
/// <see cref="ChannelType"/> is available, degraded (the bot is silent, or not heard from yet), or unavailable
/// (adapter not configured).
/// </summary>
/// <remarks>
/// The heartbeat only speaks for the bot's adapters, so a channel type the bot does not deliver
/// is reported available regardless of heartbeat state. The bot counts as stopped once it was silent
/// for <c>StalenessThreshold</c>, which runs from the start of this process until the first heartbeat:
/// a restart of the API alone does not count as a stopped bot, nor as one with no platforms. The state
/// is per process, as the API runs as one (<see cref="TenantRunGuard"/>). The platforms the bot
/// reaches through Nocturne Relay are stored with the relay registration, not here, so that every
/// replica reads the same ones (<see cref="Relay.RelayHealth.RelayPlatforms"/>).
/// </remarks>
public sealed class BotHealthService(TimeProvider time)
{
    private static readonly TimeSpan StalenessThreshold = TimeSpan.FromMinutes(2);

    /// <summary>The platforms of the last heartbeat; null until the first one.</summary>
    private string[]? _lastPlatforms;
    private DateTime _silentSince = time.GetUtcNow().UtcDateTime;
    private readonly object _lock = new();

    /// <summary>Records a bot heartbeat with the set of currently active platforms.</summary>
    /// <param name="platforms">Array of platform identifiers (e.g. <c>"discord"</c>, <c>"telegram"</c>) reported by the bot.</param>
    public void Record(string[] platforms)
    {
        lock (_lock)
        {
            _lastPlatforms = platforms;
            _silentSince = time.GetUtcNow().UtcDateTime;
        }
    }

    /// <summary>The platforms of the last heartbeat, null until the first one, and whether the bot counts as stopped.</summary>
    private (string[]? Platforms, bool Stopped) Read()
    {
        lock (_lock)
            return (_lastPlatforms, time.GetUtcNow().UtcDateTime - _silentSince > StalenessThreshold);
    }

    /// <summary>
    /// Whether nothing sends a message on the platform of <paramref name="channelType"/>: the bot does not
    /// reach it, or counts as stopped.
    /// </summary>
    public bool CannotSend(ChannelType channelType)
    {
        if (ChannelDestinations.PlatformOf(channelType) is not { } platform)
            return false;
        var (platforms, stopped) = Read();
        return stopped || platforms?.Contains(platform) == false;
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
        var (platforms, stopped) = Read();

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
                if (platforms?.Contains(platform) == false)
                {
                    entry.Status = ChannelStatus.Unavailable;
                    entry.Reason = ChannelUnavailableReason.AdapterNotConfigured;
                }
                else if (entry.ViaRelay && relay!.HoldOn(ct) != Nocturne.API.Models.Relay.RelayHold.None)
                {
                    entry.Status = ChannelStatus.Unavailable;
                    entry.Reason = ChannelUnavailableReason.RelayUnavailable;
                }
                else if (stopped)
                {
                    entry.Status = ChannelStatus.Degraded;
                    entry.Reason = ChannelUnavailableReason.HeartbeatStale;
                }
                else if (platforms is null)
                {
                    entry.Status = ChannelStatus.Degraded;
                    entry.Reason = ChannelUnavailableReason.NotReportedYet;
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
