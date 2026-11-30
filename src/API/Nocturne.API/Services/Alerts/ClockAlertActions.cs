using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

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
/// <param name="SnoozeRefused">Why a face that offers snoozing does not offer it on this alarm.</param>
public sealed record ClockAlertOffer(bool CanAcknowledge, int? SnoozeMinutes, ClockSnoozeRefusal? SnoozeRefused);

/// <summary>
/// Acknowledges and snoozes an alarm from a clock face's screen, for whoever is standing at it. The
/// face's link is the only credential, so each action is behind its own opt-in
/// (<see cref="ClockSettings.AllowAcknowledge"/>, <see cref="ClockSettings.AllowSnooze"/>) and is
/// offered only while the owner may still give <see cref="Scope.AlertsReadWrite"/>. A press snoozes
/// for at most <see cref="ClockAlertActions.MaxSnoozeMinutes"/>, never an urgent alarm, and counts
/// toward the rule's snooze limit with every other snooze; the smart snooze may extend it. An urgent
/// alarm may be acknowledged. The alarm's timeline records each press as the face
/// (<see cref="AlertActorKind.Clock"/>), in the save that makes the change.
/// </summary>
/// <remarks>
/// The owner's scopes are read for every press, as for every read the face serves
/// (<see cref="ClockFaceOwnerScopes.ReadAsOwnerAsync"/>), so a member who loses the scope, leaves or
/// is made inactive stops the face's actions at once.
/// </remarks>
public interface IClockAlertActions
{
    /// <summary>
    /// What <paramref name="face"/> offers on <paramref name="excursion"/>, loaded with its rule and
    /// instances, for an owner holding <paramref name="ownerScopes"/>. Nothing on an alarm someone has
    /// acknowledged.
    /// </summary>
    ClockAlertOffer Offer(
        ClockFace face, IReadOnlySet<string> ownerScopes, AlertExcursionEntity excursion, DateTime now);

    /// <summary>Acknowledges <paramref name="excursionId"/> for everyone, as <paramref name="face"/>.</summary>
    Task<ClockAlertActionResult> AcknowledgeAsync(
        ClockFace face, IReadOnlySet<string> ownerScopes, Guid excursionId, CancellationToken ct);

    /// <summary>
    /// Snoozes every unresolved instance of <paramref name="excursionId"/> for
    /// <paramref name="minutes"/>, as <paramref name="face"/>, all or none
    /// (<see cref="IAlertSnoozeService.SnoozeTogetherAsync"/>).
    /// </summary>
    Task<ClockAlertActionResult> SnoozeAsync(
        ClockFace face, IReadOnlySet<string> ownerScopes, Guid excursionId, int minutes, CancellationToken ct);
}

/// <inheritdoc cref="IClockAlertActions"/>
internal sealed class ClockAlertActions(
    INocturneDbContextFactory contexts,
    IAlertAcknowledgementService acknowledgements,
    IAlertSnoozeService snoozes,
    ExcursionLifecycle lifecycle,
    ITenantAccessor tenant,
    TimeProvider timeProvider,
    ILogger<ClockAlertActions> logger) : IClockAlertActions
{
    /// <summary>The longest snooze one press on a clock makes.</summary>
    public const int MaxSnoozeMinutes = 15;

    public ClockAlertOffer Offer(
        ClockFace face, IReadOnlySet<string> ownerScopes, AlertExcursionEntity excursion, DateTime now)
    {
        var settings = face.Config.Settings;
        var acknowledged = excursion.AcknowledgedAt is not null;
        var canAcknowledge = !acknowledged && Serves(face, ownerScopes, settings.AllowAcknowledge);
        if (acknowledged || !Serves(face, ownerScopes, settings.AllowSnooze))
            return new ClockAlertOffer(canAcknowledge, null, null);

        // A rule that cannot be read is taken as urgent, so the face never offers to snooze it.
        if (AlertRuleMapper.Readable(excursion.AlertRule?.Severity ?? AlertRuleSeverity.Critical) == AlertRuleSeverity.Critical)
            return new ClockAlertOffer(canAcknowledge, null, ClockSnoozeRefusal.Urgent);

        var unresolved = excursion.Instances.Where(i => i.ResolvedAt == null).ToList();
        if (unresolved.Count == 0)
            return new ClockAlertOffer(canAcknowledge, null, null);

        var action = AlertSnoozeService.SnoozeAction(MaxSnoozeMinutes, excursion.AlertRule?.ClientConfiguration);
        List<RustLifecycleRefusal?> refusals;
        try
        {
            refusals = unresolved
                .Select(i => lifecycle.Ask(AlertSnoozeService.TrackerOf(i, excursion, now), action, now).Transition!.Refusal)
                .ToList();
        }
        catch (RustAlertEngineException ex)
        {
            // The alarm is still listed; only what the face may do to it is withheld.
            logger.LogWarning(ex,
                "The alert engine refused the snooze check of excursion {ExcursionId}; a clock offers no action on it",
                excursion.Id);
            return new ClockAlertOffer(false, null, null);
        }
        if (refusals.Contains(RustLifecycleRefusal.SnoozeLimit))
            return new ClockAlertOffer(canAcknowledge, null, ClockSnoozeRefusal.LimitReached);
        return refusals.All(r => r is null)
            ? new ClockAlertOffer(canAcknowledge, MaxSnoozeMinutes, null)
            : new ClockAlertOffer(canAcknowledge, null, null);
    }

    public async Task<ClockAlertActionResult> AcknowledgeAsync(
        ClockFace face, IReadOnlySet<string> ownerScopes, Guid excursionId, CancellationToken ct)
    {
        if (!Serves(face, ownerScopes, face.Config.Settings.AllowAcknowledge))
            return ClockAlertActionResult.NotOffered;
        if (await ShownAsync(excursionId, ct) is not { } shown)
            return ClockAlertActionResult.NotShown;
        if (shown.AcknowledgedAt is not null)
            return ClockAlertActionResult.Done;

        var outcome = await acknowledgements.AcknowledgeExcursionAsync(
            tenant.TenantId, excursionId, face.Name, AlertAcknowledgementAuthority.ForClock(face.Id, face.Name),
            broadcast: true, ct);
        return outcome == AlertAcknowledgementOutcome.Closed
            ? ClockAlertActionResult.NotShown
            : ClockAlertActionResult.Done;
    }

    public async Task<ClockAlertActionResult> SnoozeAsync(
        ClockFace face, IReadOnlySet<string> ownerScopes, Guid excursionId, int minutes, CancellationToken ct)
    {
        if (!Serves(face, ownerScopes, face.Config.Settings.AllowSnooze))
            return ClockAlertActionResult.NotOffered;
        if (minutes is < 1 or > MaxSnoozeMinutes)
            return ClockAlertActionResult.InvalidDuration;
        if (await ShownAsync(excursionId, ct) is not { } shown)
            return ClockAlertActionResult.NotShown;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var offer = Offer(face, ownerScopes, shown, now);
        switch (offer.SnoozeRefused)
        {
            case ClockSnoozeRefusal.Urgent:
                return ClockAlertActionResult.Urgent;
            case ClockSnoozeRefusal.LimitReached:
                return ClockAlertActionResult.LimitReached;
        }
        if (offer.SnoozeMinutes is null)
            return ClockAlertActionResult.NotOffered;

        var instances = shown.Instances.Where(i => i.ResolvedAt == null).Select(i => i.Id).ToList();
        var outcome = await snoozes.SnoozeTogetherAsync(instances, minutes, Actor(face), now, ct);
        return outcome.Result switch
        {
            SnoozeResult.Snoozed => ClockAlertActionResult.Done,
            SnoozeResult.LimitReached => ClockAlertActionResult.LimitReached,
            _ => ClockAlertActionResult.NotShown,
        };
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
    /// The alarm if the face shows it: an open excursion of the face's tenant, as
    /// <c>ClockFaceAlertsController.GetClockAlerts</c> lists them, with its rule and instances.
    /// </summary>
    private async Task<AlertExcursionEntity?> ShownAsync(Guid excursionId, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var tenantId = tenant.TenantId;
        return await db.AlertExcursions
            .AsNoTracking()
            .Include(e => e.AlertRule)
            .Include(e => e.Instances)
            .OfCondition(includeTest: true)
            .Where(e => e.Id == excursionId && e.TenantId == tenantId && e.EndedAt == null)
            .FirstOrDefaultAsync(ct);
    }
}
