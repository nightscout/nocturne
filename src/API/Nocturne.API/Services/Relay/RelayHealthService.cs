using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// How the relay is doing now (<see cref="RelayHealth"/>), from the stored registration that every
/// replica shares: the token, the socket its holder reports, the sends that failed in a row and the
/// platforms the bot reaches through it.
/// </summary>
/// <remarks>
/// It keeps the judgement for <see cref="CacheFor"/>, so the alert sweep of every tenant reads the
/// registration once. A send counted through <see cref="RecordSendAsync"/> drops it, so a third
/// failure in a row holds relay channels at once. A read that a drop overlaps may hold what the write
/// replaced, so it answers its caller and is not kept. A registration that cannot be read never stops a
/// send: the relay counts as down, on the platforms it last carried, or on every chat platform when
/// this process never read them, so that each channel that might use it falls back.
/// </remarks>
public class RelayHealthService(
    IRelayRegistrationStore store,
    RelayEntitlements entitlements,
    TimeProvider time,
    ILogger<RelayHealthService> logger)
{
    internal static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);

    private readonly Lock _lock = new();
    private (RelayHealth Health, DateTimeOffset At)? _cached;
    private IReadOnlySet<string>? _lastPlatforms;
    private long _drops;

    public virtual async Task<RelayHealth> CurrentAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        long drops;
        lock (_lock)
        {
            drops = _drops;
            if (_cached is { } cached && now - cached.At < CacheFor && now >= cached.At)
                return cached.Health;
        }

        RelayHealth health;
        try
        {
            var summary = await store.ReadSummaryAsync(ct);
            health = RelayHealth.Judge(summary, entitlements.Stored(summary), now);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            IReadOnlySet<string>? platforms;
            lock (_lock)
                platforms = _lastPlatforms;
            logger.LogError(ex, "The relay registration could not be read; channels that may use Nocturne Relay fall back");
            return RelayHealth.Unreadable(platforms);
        }

        lock (_lock)
        {
            if (_drops != drops)
            {
                _lastPlatforms ??= health.RelayPlatforms;
                return health;
            }

            _cached = (health, now);
            if (health.RelayPlatforms is { } known)
                _lastPlatforms = known;
        }

        return health;
    }

    /// <summary>
    /// Counts a send through the relay that was delivered, or that failed through the relay's own
    /// fault. A count that cannot be stored is logged and dropped: it never stops a fallback.
    /// </summary>
    public virtual async Task RecordSendAsync(bool delivered, CancellationToken ct)
    {
        try
        {
            await store.RecordSendAsync(delivered, time.GetUtcNow(), ct);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogError(ex, "Could not count a send through Nocturne Relay ({Delivered})", delivered);
        }

        Invalidate();
    }

    /// <summary>Drops the cached judgement, so the next read sees what was just stored.</summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            _cached = null;
            _drops++;
        }
    }
}

/// <summary>Whether alert channels send through Nocturne Relay, and whether the relay delivers.</summary>
public interface IRelayChannelGate
{
    /// <summary>
    /// The relay now: which channel types it carries (<see cref="RelayHealth.IsRelayed"/>) and
    /// whether each delivers (<see cref="RelayHealth.HoldOn"/>). Never throws a store failure.
    /// </summary>
    Task<RelayHealth> HealthAsync(CancellationToken ct);

    /// <inheritdoc cref="RelayHealthService.RecordSendAsync"/>
    Task RecordSendAsync(bool delivered, CancellationToken ct);
}

/// <inheritdoc />
public sealed class RelayChannelGate(RelayHealthService health) : IRelayChannelGate
{
    public Task<RelayHealth> HealthAsync(CancellationToken ct) => health.CurrentAsync(ct);

    public Task RecordSendAsync(bool delivered, CancellationToken ct) => health.RecordSendAsync(delivered, ct);
}
