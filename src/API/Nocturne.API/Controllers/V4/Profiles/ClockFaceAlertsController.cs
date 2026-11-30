using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.API.Controllers.V4.Profiles;

/// <summary>
/// Alerts shown on a public clock face whose owner has chosen to show them. Read the alerts, record
/// that someone at the clock saw an alert, and, where the owner allowed each, acknowledge or snooze
/// one. These endpoints need no sign-in: the id of the clock face gives access.
/// </summary>
/// <remarks>
/// Shown when <see cref="ClockSettings.ShowAlerts"/> is on for the face.
///
/// The clock id is the capability, as for <see cref="ClockFacesController.GetGlucose"/>: a caller
/// holding a valid id for the host's tenant gets what the face is set to show, read under tenant
/// RLS as a reader who is not a share. The face serves alerts only while its owner may still read
/// them, so a member whose alert access is taken away cannot keep it through a face made earlier.
/// </remarks>
[ApiController]
[Tags("Profiles")]
[Route("api/v4/clockfaces/{id:guid}/alerts")]
[AllowAnonymous]
[EnableRateLimiting(ServiceRegistrationExtensions.NoAccountAlertsRateLimitPolicy)]
public class ClockFaceAlertsController(
    IClockFaceService clockFaces,
    INocturneDbContextFactory contexts,
    AlertReceiptService receipts,
    IClockAlertActions actions,
    ITenantMemberService members,
    ITenantAccessor tenant,
    TimeProvider time) : ControllerBase
{
    /// <summary>The alarms firing now, or none when the face does not show alerts.</summary>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(ClockAlertDto[]), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ClockAlertDto[]>> GetClockAlerts([CredentialRouteValue] Guid id)
    {
        var ct = HttpContext.RequestAborted;
        var face = await clockFaces.GetByIdAsync(id, ct);
        if (face is null)
            return ClockFacesController.FaceNotFound(this);

        var owner = await HttpContext.ReadAsOwnerAsync(members, tenant.TenantId, face, ct);
        if (!face.Config.Settings.ShowAlerts || !Scope.Satisfies(owner, Scope.AlertsRead))
            return Ok(Array.Empty<ClockAlertDto>());

        await using var db = await contexts.CreateAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;
        var excursions = await db.AlertExcursions
            .AsNoTracking()
            .Include(e => e.AlertRule)
            .Include(e => e.Instances)
            .OfCondition(includeTest: true)
            .Where(e => e.EndedAt == null)
            .OrderByDescending(e => e.StartedAt)
            .ToListAsync(ct);
        var seen = await AlertReceiptService.ReadAsync(
            db, excursions.Select(e => e.Id).ToList(), ClockAlertActions.Actor(face), ct);

        return Ok(excursions.Select(e => ToDto(e, face, owner, seen[e.Id].Any(), now)).ToArray());
    }

    private ClockAlertDto ToDto(
        AlertExcursionEntity e, ClockFace face, IReadOnlySet<string> owner, bool seenHere, DateTime now)
    {
        var offer = actions.Offer(face, owner, e, now);
        var sounding = EngineAlarmRelay.IsAlarming(e, now);
        return new ClockAlertDto
        {
            Id = e.Id,
            RuleName = e.AlertRule?.Name ?? string.Empty,
            Severity = AlertRuleMapper.Readable(e.AlertRule?.Severity ?? AlertRuleSeverity.Warning),
            ConditionType = AlertRuleMapper.Readable(e.AlertRule?.ConditionType ?? AlertConditionType.Threshold),
            StartedAt = e.StartedAt,
            Acknowledged = e.AcknowledgedAt is not null,
            SeenHere = seenHere,
            SnoozedUntil = e.Instances
                .Where(i => i.ResolvedAt == null)
                .Select(i => AlertSnooze.ActiveUntil(i.SnoozedUntil, now))
                .Max(),
            SilencedAt = e.SilencedAt,
            CanAcknowledge = offer.CanAcknowledge,
            SnoozeMinutes = offer.SnoozeMinutes,
            SnoozeRefused = offer.SnoozeRefused,
            Sounding = sounding,
            Sound = sounding ? SoundOf(e) : null,
        };
    }

    /// <summary>
    /// The urgent sound for a critical rule, as the in-app alarm raises it urgent
    /// (<see cref="EngineAlarmEvents.UrgentAlarm"/>); a rule that cannot be read is taken as critical.
    /// </summary>
    internal static ClockAlarmSound SoundOf(AlertExcursionEntity e) =>
        AlertRuleMapper.Readable(e.AlertRule?.Severity ?? AlertRuleSeverity.Critical) == AlertRuleSeverity.Critical
            ? ClockAlarmSound.Urgent
            : ClockAlarmSound.Alarm;

    /// <summary>
    /// Record that someone at the clock saw an alarm that is firing, for a face whose owner set
    /// <see cref="ClockSettings.AllowMarkSeen"/>. It acknowledges and mutes nothing; members see
    /// that the face saw it.
    /// </summary>
    [HttpPost("{excursionId:guid}/seen")]
    [RemoteCommand(Invalidates = [nameof(GetClockAlerts)])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> MarkClockAlertSeen([CredentialRouteValue] Guid id, Guid excursionId)
    {
        var ct = HttpContext.RequestAborted;
        var face = await clockFaces.GetByIdAsync(id, ct);
        if (face is null || !face.Config.Settings.ShowAlerts || !face.Config.Settings.AllowMarkSeen
            || !Scope.Satisfies(await HttpContext.ReadAsOwnerAsync(members, tenant.TenantId, face, ct), Scope.AlertsRead))
            return NotFound();

        return await receipts.RecordAsync(excursionId, ClockAlertActions.Actor(face), ct) ? NoContent() : NotFound();
    }

    /// <summary>
    /// Acknowledge a firing alarm for everyone, from the clock, for a face whose owner set
    /// <see cref="ClockSettings.AllowAcknowledge"/> and may still give <c>alerts.readwrite</c>
    /// (<see cref="ClockAlertActions"/>). The alarm's timeline names the face.
    /// </summary>
    [HttpPost("{excursionId:guid}/acknowledge")]
    [EnableRateLimiting(ServiceRegistrationExtensions.ClockAlertActionsRateLimitPolicy)]
    [RemoteCommand(Invalidates = [nameof(GetClockAlerts)])]
    [RequestSizeLimit(ClockFacesController.MaxBodyBytes)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> AcknowledgeClockAlert([CredentialRouteValue] Guid id, Guid excursionId)
    {
        var ct = HttpContext.RequestAborted;
        if (await clockFaces.GetByIdAsync(id, ct) is not { } face)
            return NotFound();

        var owner = await HttpContext.ReadAsOwnerAsync(members, tenant.TenantId, face, ct);
        return Answer(await actions.AcknowledgeAsync(face, owner, excursionId, ct));
    }

    /// <summary>
    /// Snooze a firing alarm that is not urgent for everyone, on every channel, for at most
    /// <see cref="ClockAlertActions.MaxSnoozeMinutes"/> minutes, from the clock, for a face whose owner
    /// set <see cref="ClockSettings.AllowSnooze"/> and may still give <c>alerts.readwrite</c>
    /// (<see cref="ClockAlertActions"/>). The alarm's timeline names the face.
    /// </summary>
    [HttpPost("{excursionId:guid}/snooze")]
    [EnableRateLimiting(ServiceRegistrationExtensions.ClockAlertActionsRateLimitPolicy)]
    [RemoteCommand(Invalidates = [nameof(GetClockAlerts)])]
    [RequestSizeLimit(ClockFacesController.MaxBodyBytes)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> SnoozeClockAlert(
        [CredentialRouteValue] Guid id, Guid excursionId, [FromBody] ClockSnoozeRequest request)
    {
        var ct = HttpContext.RequestAborted;
        if (await clockFaces.GetByIdAsync(id, ct) is not { } face)
            return NotFound();

        var owner = await HttpContext.ReadAsOwnerAsync(members, tenant.TenantId, face, ct);
        return Answer(await actions.SnoozeAsync(face, owner, excursionId, request.Minutes, ct));
    }

    /// <summary>
    /// An action the face does not offer reads as not found, as <see cref="MarkClockAlertSeen"/> does,
    /// so a link holder learns nothing of an alarm or a setting the face does not show.
    /// </summary>
    private ActionResult Answer(ClockAlertActionResult result) => result switch
    {
        ClockAlertActionResult.Done => NoContent(),
        ClockAlertActionResult.InvalidDuration => Problem(
            detail: $"A clock snoozes an alarm for 1 to {ClockAlertActions.MaxSnoozeMinutes} minutes.",
            statusCode: StatusCodes.Status400BadRequest, title: "Bad Request"),
        ClockAlertActionResult.Urgent => Problem(
            detail: "A clock cannot snooze an urgent alarm.",
            statusCode: StatusCodes.Status409Conflict, title: "Conflict"),
        ClockAlertActionResult.LimitReached => Problem(
            detail: "This alarm was snoozed the most times its rule allows.",
            statusCode: StatusCodes.Status409Conflict, title: "Conflict"),
        _ => NotFound(),
    };
}

/// <summary>How long a clock snoozes an alarm for.</summary>
public class ClockSnoozeRequest
{
    /// <summary>Minutes, from 1 to <see cref="ClockAlertActions.MaxSnoozeMinutes"/>.</summary>
    public int Minutes { get; set; } = ClockAlertActions.MaxSnoozeMinutes;
}
