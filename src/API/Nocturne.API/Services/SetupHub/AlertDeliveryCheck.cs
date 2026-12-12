using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.SetupHub;

/// <summary>
/// Whether a tenant's alerts are known to reach someone: an enabled rule of its own whose test alert
/// the owner confirmed arrived, sent to the channels the rule has now, which every enabled starter
/// rule still shares. A caregiver's test must also have gone to a channel that delivers while
/// Nocturne is closed.
/// </summary>
public static class AlertDeliveryCheck
{
    /// <summary>
    /// Channel types that reach someone with no Nocturne page open. <c>in_app</c> shows only in an
    /// open, signed-in page, <c>web_push</c> reaches no browser at all, and <c>device_action</c> is
    /// reported handled whether or not a device took it: a device running its own engine drops it.
    /// </summary>
    public static bool DeliversWhileClosed(ChannelType type) =>
        type is not (ChannelType.InApp or ChannelType.WebPush or ChannelType.DeviceAction);

    public static async Task<bool> VerifiedAsync(
        NocturneDbContext db, ITenantRepository tenants, IAlertRuleRepository rules, CancellationToken ct)
    {
        var tests = await db.AlertInstances.AsNoTracking()
            .Where(i => i.IsTest
                        && i.ReceiptConfirmedAt != null
                        && i.AlertExcursion!.AlertRule!.IsEnabled
                        && i.AlertExcursion.AlertRule.ManagedBy == null)
            .Select(i => new { i.Id, i.AlertExcursion!.AlertRuleId })
            .ToListAsync(ct);
        if (tests.Count == 0)
            return false;

        var caregiver = (await tenants.GetAsync(db.TenantId, ct))?.PatientRelationship == PatientRelationship.Caregiver;

        var ruleIds = tests.Select(t => t.AlertRuleId).Distinct().ToList();
        var channels = await rules.GetChannelsAsync(ruleIds, ct);
        var starters = await EnabledStarterChannelsAsync(rules, ct);

        foreach (var test in tests)
        {
            var sent = await SentToAsync(db, test.Id, ct);
            if (Matches(sent, channels.GetValueOrDefault(test.AlertRuleId) ?? [])
                && starters.All(rule => Matches(sent, rule))
                && (!caregiver || sent.Any(s => DeliversWhileClosed(s.Type))))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The channels of each enabled starter rule. A test goes through one of them, and it vouches for
    /// the rest only while they send where it did: one sent elsewhere from the rule builder, or
    /// switched on after the test, is not known to reach anyone.
    /// </summary>
    public static async Task<List<IReadOnlyList<AlertRuleChannelSnapshot>>> EnabledStarterChannelsAsync(
        IAlertRuleRepository rules, CancellationToken ct) =>
        (await rules.GetStarterRulesAsync(ct)).Values
            .Where(r => r.IsEnabled)
            .Select(r => r.Channels)
            .ToList();

    /// <summary>The rule channels a test was sent to and did not fail on.</summary>
    public static async Task<HashSet<(ChannelType Type, string Destination)>> SentToAsync(
        NocturneDbContext db, Guid instanceId, CancellationToken ct) =>
        (await db.AlertDeliveries.AsNoTracking()
            .Where(d => d.AlertInstanceId == instanceId && d.AlertRuleChannelId != null && d.Status != "failed")
            .Select(d => new { d.ChannelType, d.Destination })
            .ToListAsync(ct))
        .Select(d => ChannelDestinations.Key(d.ChannelType, d.Destination))
        .ToHashSet();

    /// <summary>
    /// Whether a test went to exactly the rule's current channels. An <c>in_app</c> channel the test
    /// did not go to is left out: it is a member added to urgent lows, whom a test never reaches.
    /// </summary>
    public static bool Matches(
        HashSet<(ChannelType Type, string Destination)> sent, IEnumerable<AlertRuleChannelSnapshot> current)
    {
        var testedInApp = sent.Where(s => s.Type == ChannelType.InApp).Select(s => s.Destination).ToHashSet();
        var now = current
            .Where(c => c.ChannelType != ChannelType.InApp || testedInApp.Contains(c.Destination))
            .Select(c => ChannelDestinations.Key(c.ChannelType, c.Destination))
            .ToHashSet();
        return sent.Count > 0 && sent.SetEquals(now);
    }
}
