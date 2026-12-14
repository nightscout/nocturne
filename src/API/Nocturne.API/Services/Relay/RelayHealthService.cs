using Nocturne.API.Services.Platform;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// How the relay is doing now (<see cref="RelayHealth"/>), from the stored registration that every
/// replica shares: the token, the socket its holder reports and the sends that failed in a row.
/// </summary>
/// <remarks>
/// It keeps the judgement for <see cref="CacheFor"/>, so the alert sweep of every tenant reads the
/// registration once. A send counted through <see cref="RecordSendAsync"/> drops it, so a third
/// failure in a row holds relay channels at once.
/// </remarks>
public class RelayHealthService(IRelayRegistrationStore store, RelayEntitlements entitlements, TimeProvider time)
{
    internal static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);

    private readonly Lock _lock = new();
    private (RelayHealth Health, DateTimeOffset At)? _cached;

    public virtual async Task<RelayHealth> CurrentAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (_cached is { } cached && now - cached.At < CacheFor && now >= cached.At)
                return cached.Health;
        }

        var summary = await store.ReadSummaryAsync(ct);
        var health = RelayHealth.Judge(summary, entitlements.Stored(summary), now);
        lock (_lock)
            _cached = (health, now);
        return health;
    }

    /// <summary>Counts a send through the relay that was delivered or that failed.</summary>
    public virtual async Task RecordSendAsync(bool delivered, CancellationToken ct)
    {
        await store.RecordSendAsync(delivered, ct);
        lock (_lock)
            _cached = null;
    }
}

/// <summary>Which alert channels send through Nocturne Relay, and whether the relay delivers.</summary>
public interface IRelayChannelGate
{
    /// <summary>Whether a channel of <paramref name="channelType"/> sends through the relay.</summary>
    bool IsRelayed(ChannelType channelType);

    /// <summary>Whether any channel type sends through the relay.</summary>
    bool AnyRelayed { get; }

    Task<RelayHealth> HealthAsync(CancellationToken ct);

    /// <inheritdoc cref="RelayHealthService.RecordSendAsync"/>
    Task RecordSendAsync(bool delivered, CancellationToken ct);
}

/// <summary>
/// The bot names the platforms it reaches through the relay in its heartbeat
/// (<see cref="BotHealthService.IsRelayed"/>); the relay's health says whether they deliver.
/// </summary>
public sealed class RelayChannelGate(BotHealthService bot, RelayHealthService health) : IRelayChannelGate
{
    public bool IsRelayed(ChannelType channelType) => bot.IsRelayed(channelType);

    public bool AnyRelayed => bot.AnyRelayed;

    public Task<RelayHealth> HealthAsync(CancellationToken ct) => health.CurrentAsync(ct);

    public Task RecordSendAsync(bool delivered, CancellationToken ct) => health.RecordSendAsync(delivered, ct);
}
