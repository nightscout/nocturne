using Nocturne.API.Services.Platform;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Reads the <see cref="AlertSupersession"/> the engine decides silence from: the stored relation, and
/// which of its rules can reach nobody now, so silence nothing (docs/alerts/engine-semantics.md §6.5.6).
/// </summary>
public interface IAlertSupersessionReader
{
    /// <param name="opening">The rules whose alert may open in the pass that reads this, beside those with one open.</param>
    /// <param name="ct">The cancellation token.</param>
    Task<AlertSupersession> ReadAsync(IEnumerable<Guid> opening, CancellationToken ct);
}

/// <remarks>
/// A rule reaches somebody while one of its own channels, at any level, delivers by the state the alert
/// pages show: <see cref="AlertChannelStates"/> for the channel, and <see cref="BotHealthService"/> for
/// the adapter of its chat platform. Nothing is stored, so a channel that works again counts at the next
/// read. Members who cannot be read leave their channels unconfirmed, which a send skips too, so such a
/// rule silences nothing.
/// </remarks>
internal sealed class AlertSupersessionReader(
    IAlertRepository repository,
    IAlertRuleRepository rules,
    ITenantAccessor tenantAccessor,
    ITenantMembershipRepository members,
    INocturneDbContextFactory contexts,
    IRelayChannelGate relay,
    BotHealthService botHealth,
    TimeProvider timeProvider,
    ILogger<AlertSupersessionReader> logger)
    : IAlertSupersessionReader
{
    public async Task<AlertSupersession> ReadAsync(IEnumerable<Guid> opening, CancellationToken ct)
    {
        var stored = await repository.GetSupersessionAsync(ct);
        var silencing = stored.Open.Concat(opening).Where(stored.Supersedes.ContainsKey).ToHashSet();
        if (silencing.Count == 0)
            return stored;

        var channels = await rules.GetChannelsAsync(silencing, ct);
        var states = await AlertChannelStates.LoadOrUnreadAsync(
            channels.Values.SelectMany(c => c), tenantAccessor.TenantId, timeProvider.GetUtcNow().UtcDateTime,
            members, contexts, relay, logger, ct);
        return stored with
        {
            Unreachable = silencing
                .Where(id => channels.GetValueOrDefault(id)?
                    .Any(c => states.Of(c).IsActive && !botHealth.LacksAdapter(c.ChannelType)) != true)
                .ToHashSet(),
        };
    }
}
