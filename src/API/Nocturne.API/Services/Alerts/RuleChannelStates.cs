using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The channels of a set of rules and whether each delivers (<see cref="AlertChannelStates"/>), read
/// once for a sweep run and handed to every notice that judges channels.
/// </summary>
public sealed record RuleChannelStates(
    IReadOnlyDictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>> Channels,
    AlertChannelStates States)
{
    /// <summary>Reads the channels of <paramref name="ruleIds"/> and judges them at <paramref name="now"/>.</summary>
    public static async Task<RuleChannelStates> LoadAsync(
        IReadOnlyCollection<Guid> ruleIds,
        IAlertRuleRepository rules,
        Guid tenantId,
        DateTime now,
        ITenantMembershipRepository members,
        INocturneDbContextFactory contexts,
        IRelayChannelGate relay,
        CancellationToken ct)
    {
        var channels = ruleIds.Count == 0
            ? new Dictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>>()
            : await rules.GetChannelsAsync(ruleIds, ct);
        var states = await AlertChannelStates.LoadAsync(
            channels.Values.SelectMany(c => c), tenantId, now, members, contexts, relay, ct);
        return new RuleChannelStates(channels, states);
    }
}
