using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.API.Services.Alerts;

/// <summary>What became of a press on a clock face's acknowledge or snooze action.</summary>
public enum ClockAlertActionResult
{
    /// <summary>The alarm is acknowledged or snoozed.</summary>
    Done,

    /// <summary>The face does not offer the action on this alarm now.</summary>
    NotOffered,

    /// <summary>The face does not show an alarm with that id: none such in its tenant, or it has ended.</summary>
    NotShown,

    /// <summary>The alarm is urgent, and a clock never snoozes an urgent alarm.</summary>
    Urgent,

    /// <summary>The snooze asked for is shorter than a minute or longer than <see cref="ClockAlertActions.MaxSnoozeMinutes"/>.</summary>
    InvalidDuration,

    /// <summary>The alarm has been snoozed as many times as its rule allows.</summary>
    LimitReached,
}

/// <summary>What a clock face offers to do to one alarm it shows.</summary>
/// <param name="CanAcknowledge">Whether someone at the clock may acknowledge it.</param>
/// <param name="SnoozeMinutes">How long someone at the clock may snooze it for; null when they may not.</param>
/// <param name="SnoozeRefusedAsUrgent">Whether the face would offer a snooze but for the alarm being urgent.</param>
public sealed record ClockAlertOffer(bool CanAcknowledge, int? SnoozeMinutes, bool SnoozeRefusedAsUrgent);

/// <summary>
/// Acknowledges and snoozes an alarm from a clock face's screen, for whoever is standing at it. The
/// face's link is the only credential, so each action is behind its own opt-in
/// (<see cref="ClockSettings.AllowAcknowledge"/>, <see cref="ClockSettings.AllowSnooze"/>) and is
/// offered only while the owner may still give <see cref="Scope.AlertsReadWrite"/>; a snooze is
/// short and never of an urgent alarm. The alarm's timeline records each press as the face
/// (<see cref="AlertActorKind.Clock"/>), in the save that makes the change.
/// </summary>
/// <remarks>
/// The owner's scopes are read for every press, as for every read the face serves
/// (<see cref="ClockFaceOwnerScopes.ReadAsOwnerAsync"/>), so a member who loses the scope, leaves or
/// is made inactive stops the face's actions at once.
/// </remarks>
public sealed class ClockAlertActions(
    INocturneDbContextFactory contexts,
    IAlertAcknowledgementService acknowledgements,
    IAlertSnoozeService snoozes,
    ITenantAccessor tenant,
    TimeProvider timeProvider)
{
    /// <summary>The longest snooze a clock may make.</summary>
    public const int MaxSnoozeMinutes = 15;

    /// <summary>
    /// What <paramref name="face"/> offers on an alarm of <paramref name="severity"/>, for an owner
    /// holding <paramref name="ownerScopes"/>. Nothing on an alarm someone has acknowledged.
    /// </summary>
    public static ClockAlertOffer Offer(
        ClockFace face, IReadOnlySet<string> ownerScopes, AlertRuleSeverity severity, bool acknowledged)
    {
        var settings = face.Config.Settings;
        var snooze = !acknowledged && Serves(face, ownerScopes, settings.AllowSnooze);
        var urgent = severity == AlertRuleSeverity.Critical;
        return new ClockAlertOffer(
            CanAcknowledge: !acknowledged && Serves(face, ownerScopes, settings.AllowAcknowledge),
            SnoozeMinutes: snooze && !urgent ? MaxSnoozeMinutes : null,
            SnoozeRefusedAsUrgent: snooze && urgent);
    }

    /// <summary>Acknowledges <paramref name="excursionId"/> for everyone, as <paramref name="face"/>.</summary>
    public async Task<ClockAlertActionResult> AcknowledgeAsync(
        ClockFace face, IReadOnlySet<string> ownerScopes, Guid excursionId, CancellationToken ct)
    {
        if (!Serves(face, ownerScopes, face.Config.Settings.AllowAcknowledge))
            return ClockAlertActionResult.NotOffered;
        if (await ShownAsync(excursionId, ct) is not { } shown)
            return ClockAlertActionResult.NotShown;
        if (shown.Acknowledged)
            return ClockAlertActionResult.Done;

        var outcome = await acknowledgements.AcknowledgeExcursionAsync(
            tenant.TenantId, excursionId, face.Name, Authority(face), broadcast: true, ct);
        return outcome == AlertAcknowledgementOutcome.Closed
            ? ClockAlertActionResult.NotShown
            : ClockAlertActionResult.Done;
    }

    /// <summary>
    /// Snoozes every unresolved instance of <paramref name="excursionId"/> for
    /// <paramref name="minutes"/>, as <paramref name="face"/>, at one instant so its timeline reads them
    /// as one.
    /// </summary>
    public async Task<ClockAlertActionResult> SnoozeAsync(
        ClockFace face, IReadOnlySet<string> ownerScopes, Guid excursionId, int minutes, CancellationToken ct)
    {
        if (!Serves(face, ownerScopes, face.Config.Settings.AllowSnooze))
            return ClockAlertActionResult.NotOffered;
        if (minutes is < 1 or > MaxSnoozeMinutes)
            return ClockAlertActionResult.InvalidDuration;
        if (await ShownAsync(excursionId, ct) is not { } shown)
            return ClockAlertActionResult.NotShown;

        var offer = Offer(face, ownerScopes, shown.Severity, shown.Acknowledged);
        if (offer.SnoozeRefusedAsUrgent)
            return ClockAlertActionResult.Urgent;
        if (offer.SnoozeMinutes is null)
            return ClockAlertActionResult.NotOffered;
        if (shown.Instances.Count == 0)
            return ClockAlertActionResult.NotShown;

        var at = timeProvider.GetUtcNow().UtcDateTime;
        var actor = Actor(face);
        ClockAlertActionResult? refusal = null;
        foreach (var instanceId in shown.Instances)
        {
            var outcome = await snoozes.SnoozeAsync(instanceId, minutes, actor, at, ct);
            refusal ??= outcome.Result switch
            {
                SnoozeResult.Snoozed => null,
                SnoozeResult.LimitReached => ClockAlertActionResult.LimitReached,
                _ => ClockAlertActionResult.NotShown,
            };
        }

        return refusal ?? ClockAlertActionResult.Done;
    }

    /// <summary>
    /// Whether the face serves an action whose opt-in is <paramref name="optIn"/>: it shows alerts, and
    /// its owner may give <see cref="Scope.AlertsReadWrite"/> now.
    /// </summary>
    private static bool Serves(ClockFace face, IReadOnlySet<string> ownerScopes, bool optIn) =>
        optIn && face.Config.Settings.ShowAlerts && Scope.Satisfies(ownerScopes, Scope.AlertsReadWrite);

    /// <summary>The face, named as it is now, for anyone at its screen.</summary>
    public static AlertActor Actor(ClockFace face) => new(AlertActorKind.Clock, face.Id, face.Name);

    /// <summary>
    /// The face acknowledges for everyone: <see cref="Serves"/> has checked its owner may give
    /// <see cref="Scope.AlertsReadWrite"/>, and no one at the screen has a membership to mute for.
    /// </summary>
    private static AlertAcknowledgementAuthority Authority(ClockFace face) =>
        new(null, new HashSet<string>(StringComparer.Ordinal) { Scope.AlertsReadWrite }, Actor(face));

    private sealed record ShownAlarm(AlertRuleSeverity Severity, bool Acknowledged, List<Guid> Instances);

    /// <summary>
    /// The alarm if the face shows it: an open excursion of the face's tenant, as
    /// <c>ClockFaceAlertsController.GetClockAlerts</c> lists them.
    /// </summary>
    private async Task<ShownAlarm?> ShownAsync(Guid excursionId, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var tenantId = tenant.TenantId;
        var excursion = await db.AlertExcursions
            .AsNoTracking()
            .OfCondition(includeTest: true)
            .Where(e => e.Id == excursionId && e.TenantId == tenantId && e.EndedAt == null)
            .Select(e => new
            {
                Severity = e.AlertRule != null ? e.AlertRule.Severity : AlertRuleSeverity.Critical,
                Acknowledged = e.AcknowledgedAt != null,
                Instances = e.Instances.Where(i => i.ResolvedAt == null).Select(i => i.Id).ToList(),
            })
            .FirstOrDefaultAsync(ct);

        return excursion is null
            ? null
            : new ShownAlarm(AlertRuleMapper.Readable(excursion.Severity), excursion.Acknowledged, excursion.Instances);
    }
}
