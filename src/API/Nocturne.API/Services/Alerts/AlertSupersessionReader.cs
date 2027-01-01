using Nocturne.API.Services.Platform;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Reads the <see cref="AlertSupersession"/> the engine decides silence from: the stored relation, and
/// which of its rules can reach nobody now, so silence nothing (docs/alerts/engine-semantics.md §6.5.6).
/// </summary>
public interface IAlertSupersessionReader
{
    /// <summary>The supersession now, for a decision on alerts that are open.</summary>
    /// <remarks>
    /// Throws when the members a channel goes to cannot be read, so the caller leaves each alert as it is: a
    /// silence is neither made nor ended on a guess.
    /// </remarks>
    Task<AlertSupersession> ReadAsync(CancellationToken ct);

    /// <summary>
    /// The supersession for an evaluation pass over <paramref name="opening"/>, whose alerts may open in it.
    /// Members who cannot be read leave their channels unconfirmed, which a send skips too, so such a rule
    /// silences no alert that opens.
    /// </summary>
    Task<AlertSupersession> ReadForPassAsync(IEnumerable<Guid> opening, CancellationToken ct);
}

/// <remarks>
/// A rule reaches somebody while one of its own channels, at any level and no alert screen
/// (<see cref="DeviceKinds.IsAlertScreen"/>), carries its alert
/// (<see cref="AlertChannelVerdict.CarriesAlert"/>) and the bot is there to send it
/// (<see cref="BotHealthService.CannotSend"/>), which a channel on Nocturne Relay does without, as its
/// fallback takes over. Nothing is stored, so a channel that works again counts at the next read.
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
    public Task<AlertSupersession> ReadAsync(CancellationToken ct) => ReadAsync([], confirmed: true, ct);

    public Task<AlertSupersession> ReadForPassAsync(IEnumerable<Guid> opening, CancellationToken ct) =>
        ReadAsync(opening, confirmed: false, ct);

    private async Task<AlertSupersession> ReadAsync(IEnumerable<Guid> opening, bool confirmed, CancellationToken ct)
    {
        var stored = await repository.GetSupersessionAsync(ct);
        var silencing = stored.Open.Concat(opening).Where(stored.Supersedes.ContainsKey).ToHashSet();
        if (silencing.Count == 0)
            return stored;

        var channels = await rules.GetChannelsAsync(silencing, ct);
        var all = channels.Values.SelectMany(c => c).ToList();
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var states = confirmed
            ? await AlertChannelStates.LoadAsync(all, tenantAccessor.TenantId, now, members, contexts, relay, ct)
            : await AlertChannelStates.LoadOrUnreadAsync(all, tenantAccessor.TenantId, now, members, contexts, relay, logger, ct);

        bool Reaches(AlertRuleChannelSnapshot channel) =>
            !channel.IsAlertScreen
            && states.Of(channel) is { CarriesAlert: true } verdict
            && (verdict.Relayed || !botHealth.CannotSend(channel.ChannelType));

        return stored with
        {
            Unreachable = silencing.Where(id => channels.GetValueOrDefault(id)?.Any(Reaches) != true).ToHashSet(),
        };
    }
}
