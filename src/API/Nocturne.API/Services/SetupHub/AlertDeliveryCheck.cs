using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.SetupHub;

/// <summary>
/// Whether a tenant's alerts reach someone now: each of its own rules that is on, starter or not,
/// has a channel that counts as delivering (<see cref="Counts"/>), and each starter has one whose
/// test alert the owner confirmed arrived. For a caregiver that channel must also deliver while
/// Nocturne is closed, or, when no starter is on, a channel of one of the other rules.
/// </summary>
/// <remarks>
/// A rule of the tenant that is not a starter and has no channels asks for none, so it is left out;
/// a starter without channels alerts no one, and neither does a rule whose only channels are alert screens
/// (<see cref="DeviceKinds.IsAlertScreen"/>). When no starter is on, a test confirmed on any channel is
/// enough, since setup sends a test only through the starters. A rule a feature manages is not the
/// owner's to set up and is left out.
/// </remarks>
public sealed class AlertDeliveryCheck(
    INocturneDbContextFactory contexts,
    ITenantRepository tenants,
    IAlertRepository alerts,
    ITenantMembershipRepository members,
    IRelayChannelGate relay,
    TimeProvider time,
    ILogger<AlertDeliveryCheck> logger)
{
    /// <summary>
    /// Channel types that reach someone with no Nocturne page open. <c>in_app</c> shows only in an
    /// open, signed-in page, <c>web_push</c> reaches no browser at all, and <c>device_action</c> shows
    /// only while the device is on and connected, which this cannot promise for the next alert.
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
    /// <remarks>
    /// When the item was done before (<paramref name="wasDone"/>), no test is asked for while no starter
    /// is on: the test that made it done is gone if the starter it was sent through was deleted, and
    /// there is none to send another through.
    /// </remarks>
    public async Task<AlertsProblem?> ProblemAsync(bool wasDone, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var judged = (await alerts.GetRulesAsync(ct))
            .Where(r => r.IsEnabled && r.ManagedBy == null && (r.StarterKind is not null || r.Channels.Count > 0))
            .OrderBy(r => r.StarterKind is null).ThenBy(r => r.StarterKind)
            .ToList();
        if (judged.Count == 0)
            return new AlertsProblem(AlertsProblemCause.NoAlertOn, NotSent: false);

        var states = await AlertChannelStates.LoadOrUnreadAsync(
            judged.SelectMany(r => r.Channels), db.TenantId, time.GetUtcNow().UtcDateTime, members, contexts, relay, logger, ct);
        var tested = await TestedAsync(db, ct);
        var caregiver = (await tenants.GetAsync(db.TenantId, ct))?.PatientRelationship == PatientRelationship.Caregiver;

        var problems = judged.Select(r => ProblemOf(r, states, tested, caregiver)).OfType<AlertsProblem>().ToList();
        if (problems.Count > 0)
            return problems.Find(p => p.NotSent) ?? problems[0];
        if (judged.Exists(r => r.StarterKind is not null))
            return null;
        if (caregiver && !judged.Exists(r => r.Channels.Any(c => DeliversWhileClosed(c.ChannelType) && Counts(states.Of(c)))))
            return new AlertsProblem(AlertsProblemCause.OnlyWhileOpen, NotSent: false, judged[0].Rule.Name, judged[0].Rule.Id);
        return wasDone || tested.Count > 0 ? null : new AlertsProblem(AlertsProblemCause.NotTested, NotSent: false);
    }

    private static AlertsProblem? ProblemOf(
        AlertRuleRecord rule,
        AlertChannelStates states,
        IReadOnlySet<(ChannelType, string)> tested,
        bool caregiver)
    {
        var judged = rule.Channels
            .Where(c => !c.IsAlertScreen)
            .Select(c => (Channel: c, Verdict: states.Of(c)))
            .ToList();
        if (judged.Count == 0)
            return Problem(AlertsProblemCause.NoChannel, notSent: true);

        if (!judged.Exists(c => Counts(c.Verdict)))
            return NotSending(judged[0].Verdict);
        if (rule.StarterKind is null)
            return null;

        var reaching = judged.Where(c => !caregiver || DeliversWhileClosed(c.Channel.ChannelType)).ToList();
        if (reaching.Count == 0)
            return Problem(AlertsProblemCause.OnlyWhileOpen, notSent: false);
        if (!reaching.Exists(c => Counts(c.Verdict)))
            return NotSending(reaching[0].Verdict);

        // A tested channel that fails is what the owner must hear of, though an untested one beside it sends.
        var arrives = reaching.Where(c => tested.Contains(ChannelDestinations.Key(c.Channel.ChannelType, c.Channel.Destination))).ToList();
        if (arrives.Exists(c => Counts(c.Verdict)))
            return null;
        return arrives.Count > 0
            ? NotSending(arrives[0].Verdict)
            : Problem(AlertsProblemCause.NotTested, notSent: false);

        AlertsProblem NotSending(AlertChannelVerdict verdict) => Problem(CauseOf(verdict), notSent: true);
        AlertsProblem Problem(AlertsProblemCause cause, bool notSent) =>
            new(cause, notSent, rule.Rule.Name, rule.StarterKind is null ? rule.Rule.Id : null);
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
    /// rule is turned off or sends elsewhere. It is stored under that rule, so deleting the rule loses it.
    /// A delivery the owner said arrived counts also when no report of it came and it was then failed.
    /// A test on an alert screen is no test: the screen reaches nobody who is not in front of it.
    /// </remarks>
    private static async Task<HashSet<(ChannelType, string)>> TestedAsync(NocturneDbContext db, CancellationToken ct)
    {
        var sent = await db.AlertDeliveries.AsNoTracking()
            .Where(d => d.AlertInstance!.ReceiptConfirmedAt != null && (d.ReceiptConfirmed != null || d.Status != "failed"))
            .Select(d => new { d.ChannelType, d.Destination, d.ReceiptConfirmed, d.AlertInstance!.TriggeredAt })
            .ToListAsync(ct);
        return sent
            .Where(d => !ChannelDestinations.IsAlertScreen(d.ChannelType, d.Destination))
            .GroupBy(d => ChannelDestinations.Key(d.ChannelType, d.Destination))
            .Where(g => g.MaxBy(d => d.TriggeredAt)!.ReceiptConfirmed != false)
            .Select(g => g.Key)
            .ToHashSet();
    }
}
