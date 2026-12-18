using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Monitoring;

/// <summary>
/// Invite links for alerts. Create, validate, redeem and revoke invites. Only a member in force on the
/// tenant can make one. An invite lasts 7 days, or until its maker's access ends if that is sooner, and
/// can be redeemed once while its maker is a member in force. Validation answers what a redeem at the
/// same moment would. Redeeming an invite records who used it.
/// </summary>
/// <remarks>
/// An invite attaches a follower to an alert rule channel, so creating, redeeming and revoking one
/// all change who an alert reaches and require <see cref="Scope.AlertsReadWrite"/>. The
/// per-action <c>[Authorize]</c> alone is satisfied by read-only credentials such as a guest-link
/// session, which holds <c>alerts.read</c>. Validation stays <c>[AllowAnonymous]</c> — the
/// redemption flow reads it before the invitee has signed in.
/// </remarks>
/// <seealso cref="IAlertInviteRepository"/>
[ApiController]
[Tags("Monitoring")]
[Route("api/v4/alert-invites")]
public class AlertInvitesController : ControllerBase
{
    private readonly IAlertInviteRepository _invites;
    private readonly IAlertRuleRepository _alertRules;
    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of <see cref="AlertInvitesController"/>.
    /// </summary>
    /// <param name="invites">Reads and writes the invites.</param>
    /// <param name="alertRules">Reads the rule channels an invite attaches to.</param>
    /// <param name="time">Clock that dates an invite and judges its expiry.</param>
    public AlertInvitesController(
        IAlertInviteRepository invites,
        IAlertRuleRepository alertRules,
        TimeProvider time)
    {
        _invites = invites;
        _alertRules = alertRules;
        _time = time;
    }

    /// <summary>
    /// Generate an invite link for a follower to attach to a rule channel.
    /// </summary>
    [HttpPost]
    [Authorize]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand]
    [ProducesResponseType(typeof(AlertInviteResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<AlertInviteResponse>> CreateInvite(
        [FromBody] CreateAlertInviteRequest request, CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        if (!await _alertRules.ChannelExistsAsync(request.AlertRuleChannelId, ct))
            return this.BadRequestProblem("Channel not found");

        var subjectId = HttpContext.GetSubjectId();
        if (subjectId is null)
            return Unauthorized();

        var invite = await _invites.CreateAsync(
            new NewAlertInvite(
                subjectId.Value,
                request.AlertRuleChannelId,
                request.PermissionScope ?? "view_acknowledge",
                _time.GetUtcNow().UtcDateTime),
            ct);
        if (invite is null)
            return this.ProblemWithCode(
                AlertInviteProblemCodes.MakerNotInForce,
                "Only a member with current access to this site can make an invite.",
                StatusCodes.Status403Forbidden);

        return CreatedAtAction(nameof(ValidateInvite), new { token = invite.Token }, ToResponse(invite));
    }

    /// <summary>
    /// Validate an invite token (public endpoint for redemption flow).
    /// </summary>
    [HttpGet("{token}")]
    [AllowAnonymous]
    [EnableRateLimiting("invite-lookup")]
    [RemoteQuery]
    [ProducesResponseType(typeof(AlertInviteResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    public async Task<ActionResult<AlertInviteResponse>> ValidateInvite([CredentialRouteValue] string token, CancellationToken ct)
    {
        var validity = await _invites.ValidateAsync(token, _time.GetUtcNow().UtcDateTime, ct);
        return validity.Refusal is { } refusal ? Refused(refusal) : Ok(ToResponse(validity.Invite!));
    }

    /// <summary>
    /// Redeem an invite token.
    /// </summary>
    [HttpPost("{token}/redeem")]
    [Authorize]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    public async Task<ActionResult> RedeemInvite([CredentialRouteValue] string token, CancellationToken ct)
    {
        var did = await _invites.RedeemAsync(token, HttpContext.GetSubjectId(), _time.GetUtcNow().UtcDateTime, ct);
        return did == AlertInviteRedemption.Redeemed ? NoContent() : Refused(did);
    }

    /// <summary>
    /// Revoke an unredeemed invite.
    /// </summary>
    [HttpDelete("{id:guid}")]
    [Authorize]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> RevokeInvite(Guid id, CancellationToken ct)
    {
        return await _invites.RevokeAsync(id, ct) switch
        {
            AlertInviteRevocation.Revoked => NoContent(),
            AlertInviteRevocation.AlreadyRedeemed => Problem(detail: "Cannot revoke an already-redeemed invite", statusCode: 409, title: "Conflict"),
            AlertInviteRevocation.NotFound => NotFound(),
            var other => throw new UnreachableException($"Unknown invite revocation {other}"),
        };
    }

    private ActionResult Refused(AlertInviteRedemption refusal) => refusal switch
    {
        AlertInviteRedemption.AlreadyRedeemed => Problem(detail: "Invite has already been redeemed", statusCode: 410, title: "Gone"),
        AlertInviteRedemption.Expired => Problem(detail: "Invite has expired", statusCode: 410, title: "Gone"),
        AlertInviteRedemption.NoSubject => Unauthorized(),
        AlertInviteRedemption.NotFound => NotFound(),
        var other => throw new UnreachableException($"Unknown invite refusal {other}"),
    };

    private static AlertInviteResponse ToResponse(AlertInviteRecord invite) => new()
    {
        Id = invite.Id,
        Token = invite.Token,
        AlertRuleChannelId = invite.AlertRuleChannelId,
        PermissionScope = invite.PermissionScope,
        IsUsed = invite.IsUsed,
        ExpiresAt = invite.ExpiresAt,
        CreatedAt = invite.CreatedAt,
    };
}

/// <summary>The problem codes the alert invite routes answer with, which the web app words itself.</summary>
public static class AlertInviteProblemCodes
{
    /// <summary>The caller holds no membership in force on the tenant, so no invite it made could be redeemed.</summary>
    public const string MakerNotInForce = "alert_invite_maker_not_in_force";
}

#region DTOs

public class AlertInviteResponse
{
    public Guid Id { get; set; }
    public string Token { get; set; } = string.Empty;
    public Guid AlertRuleChannelId { get; set; }
    public string PermissionScope { get; set; } = string.Empty;
    public bool IsUsed { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class CreateAlertInviteRequest
{
    public Guid AlertRuleChannelId { get; set; }
    public string? PermissionScope { get; set; }
}

#endregion
