using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.SetupHub;

/// <summary>
/// Whether a tenant's alerts reach someone now: each of its own rules that is on, starter or not,
/// has a channel that counts as delivering (<see cref="Counts"/>), and each starter has one whose
/// test alert the owner confirmed arrived. A caregiver's tested channel must also deliver while
/// Nocturne is closed.
/// </summary>
/// <remarks>
/// A rule of the tenant that is not a starter and has no channels asks for none, so it is left out;
/// a starter without channels alerts no one. When no starter is on, one of the other rules needs the
/// tested channel, since without it nothing says that an alert arrives. A rule a feature manages is
/// not the owner's to set up and is left out.
/// </remarks>
public sealed class AlertDeliveryCheck(
    INocturneDbContextFactory contexts,
    ITenantRepository tenants,
    IAlertRuleRepository rules,
    ITenantMembershipRepository members,
    IRelayChannelGate relay,
    TimeProvider time,
    ILogger<AlertDeliveryCheck> logger)
{
    /// <summary>
    /// Channel types that reach someone with no Nocturne page open. <c>in_app</c> shows only in an
    /// open, signed-in page, <c>web_push</c> reaches no browser at all, and <c>device_action</c> is
    /// reported handled whether or not a device took it: a device running its own engine drops it.
    /// </summary>
    public static bool DeliversWhileClosed(ChannelType type) =>
        type is not (ChannelType.InApp or ChannelType.WebPush or ChannelType.DeviceAction);

    /// <summary>
    /// Whether a channel counts as delivering: it delivers, its state is not known, or it waits for
    /// Nocturne Relay to come back by itself. One that a person must act on does not count.
    /// </summary>
    internal static bool Counts(AlertChannelVerdict verdict) =>
        verdict.IsActive
        || verdict.Unknown
        || verdict.RelayHold is RelayHold.NotReachable or RelayHold.SendsFailing or RelayHold.TransportFailing;

    /// <summary>What keeps the tenant's alerts from reaching someone, or null when nothing does.</summary>
    public async Task<AlertsProblem?> ProblemAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var on = await db.AlertRules.AsNoTracking()
            .Where(r => r.IsEnabled && r.ManagedBy == null)
            .OrderBy(r => r.SortOrder).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.Name, r.StarterKind })
            .ToListAsync(ct);
        var channels = await rules.GetChannelsAsync(on.Select(r => r.Id).ToList(), ct);
        var judged = on
            .Select(r => new Rule(r.Name, r.StarterKind, channels.GetValueOrDefault(r.Id) ?? []))
            .Where(r => r.Starter is not null || r.Channels.Count > 0)
            .OrderBy(r => r.Starter is null).ThenBy(r => r.Starter)
            .ToList();
        if (judged.Count == 0)
            return new AlertsProblem(AlertsProblemCause.NoAlertOn, NotSent: false);

        var states = await AlertChannelStates.LoadOrUnreadAsync(
            judged.SelectMany(r => r.Channels), db.TenantId, time.GetUtcNow().UtcDateTime, members, contexts, relay, logger, ct);
        var tested = await TestedAsync(db, ct);
        var caregiver = (await tenants.GetAsync(db.TenantId, ct))?.PatientRelationship == PatientRelationship.Caregiver;

        var problems = judged.Select(r => ProblemOf(r, states, tested, caregiver, r.Starter is not null)).OfType<AlertsProblem>().ToList();
        if (problems.Count > 0)
            return problems.Find(p => p.NotSent) ?? problems[0];
        return judged.Any(r => ProblemOf(r, states, tested, caregiver, needsTest: true) is null)
            ? null
            : ProblemOf(judged[0], states, tested, caregiver, needsTest: true);
    }

    private static AlertsProblem? ProblemOf(
        Rule rule,
        AlertChannelStates states,
        IReadOnlySet<(ChannelType, string)> tested,
        bool caregiver,
        bool needsTest)
    {
        if (rule.Channels.Count == 0)
            return new AlertsProblem(AlertsProblemCause.NoChannel, NotSent: true, rule.Name);

        var judged = rule.Channels.Select(c => (Channel: c, Verdict: states.Of(c))).ToList();
        if (!judged.Exists(c => Counts(c.Verdict)))
            return NotSending(judged[0].Verdict);
        if (!needsTest)
            return null;

        var reaching = judged.Where(c => !caregiver || DeliversWhileClosed(c.Channel.ChannelType)).ToList();
        if (reaching.Count == 0)
            return new AlertsProblem(AlertsProblemCause.OnlyWhileOpen, NotSent: false, rule.Name);
        var counting = reaching.Where(c => Counts(c.Verdict)).ToList();
        if (counting.Count == 0)
            return NotSending(reaching[0].Verdict);
        return counting.Exists(c => tested.Contains(ChannelDestinations.Key(c.Channel.ChannelType, c.Channel.Destination)))
            ? null
            : new AlertsProblem(AlertsProblemCause.NotTested, NotSent: false, rule.Name);

        AlertsProblem NotSending(AlertChannelVerdict verdict) => new(CauseOf(verdict), NotSent: true, rule.Name);
    }

    private static AlertsProblemCause CauseOf(AlertChannelVerdict verdict) => verdict.State switch
    {
        AlertChannelState.Stopped => AlertsProblemCause.Stopped,
        AlertChannelState.RelayUnavailable => verdict.RelayHold switch
        {
            RelayHold.KeyRefused => AlertsProblemCause.RelayKeyRefused,
            RelayHold.NoPlanToken => AlertsProblemCause.RelayNoPlanToken,
            RelayHold.PlanEnded => AlertsProblemCause.RelayPlanEnded,
            _ => AlertsProblemCause.RelayNotConnected,
        },
        _ => AlertsProblemCause.NoRecipient,
    };

    /// <summary>
    /// The channels, by type and destination, whose test alert the owner confirmed arrived. The last
    /// confirmed test of a channel decides, so one that arrived once and not the next time is not here.
    /// </summary>
    /// <remarks>
    /// A test vouches for the destination, not for the rule it was sent through: it stands when that
    /// rule is turned off or sends elsewhere.
    /// </remarks>
    private static async Task<HashSet<(ChannelType, string)>> TestedAsync(NocturneDbContext db, CancellationToken ct)
    {
        var sent = await SentByTests(db)
            .Where(d => d.AlertInstance!.ReceiptConfirmedAt != null
                        && d.AlertInstance.AlertExcursion!.AlertRule!.ManagedBy == null)
            .Select(d => new { d.ChannelType, d.Destination, d.ReceiptConfirmed, d.AlertInstance!.TriggeredAt })
            .ToListAsync(ct);
        return sent
            .GroupBy(d => ChannelDestinations.Key(d.ChannelType, d.Destination))
            .Where(g => g.OrderBy(d => d.TriggeredAt).ThenBy(d => d.ReceiptConfirmed != false).Last().ReceiptConfirmed != false)
            .Select(g => g.Key)
            .ToHashSet();
    }

    /// <summary>What test alerts sent to a rule's channels and did not fail on.</summary>
    internal static IQueryable<AlertDeliveryEntity> SentByTests(NocturneDbContext db) =>
        db.AlertDeliveries.Where(d => d.AlertInstance!.IsTest && d.Status != "failed" && d.FallbackForDeliveryId == null);

    private sealed record Rule(string Name, StarterAlertKind? Starter, IReadOnlyList<AlertRuleChannelSnapshot> Channels);
}
