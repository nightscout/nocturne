using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Controllers.V4.Platform;

/// <summary>
/// Whether to show the caller the banner that Nocturne Relay, and every alert sent through it,
/// stops soon or has stopped. Only an owner of the site or a platform admin is shown it.
/// </summary>
[ApiController]
[ErrorEnvelope]
[Tags("Platform")]
[Route("api/v4/relay/notice")]
[Authorize]
[Produces("application/json")]
public class RelayNoticeController(
    RelayEntitlements entitlements,
    IRelayRegistrationStore registrations,
    ITenantAccessor tenant,
    ITenantMembershipRepository members,
    TimeProvider time) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(RelayNoticeResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<RelayNoticeResponse>> GetRelayNotice(CancellationToken ct)
    {
        var admin = HttpContext.GetAuthContext() is { IsPlatformAdmin: true };
        if (!admin && !await CallerIsOwnerAsync(ct))
            return Ok(new RelayNoticeResponse());

        var registration = await registrations.ReadSummaryAsync(ct);
        if (!registration.IsConnected || entitlements.Stored(registration) is not { } entitlement)
            return Ok(new RelayNoticeResponse());

        var now = time.GetUtcNow();
        var ended = entitlement.StateAt(now) == RelayEntitlementState.Ended;
        return Ok(new RelayNoticeResponse
        {
            Show = ended || entitlement.EndingSoon(now),
            Ended = ended,
            PaymentFailed = !ended && entitlement.State == RelayEntitlementState.PastDue,
            GraceUntil = entitlement.GraceUntil,
            ServerAdmin = admin,
        });
    }

    private async Task<bool> CallerIsOwnerAsync(CancellationToken ct)
    {
        return OwnAccountCaller.SubjectId(HttpContext) is { } subjectId
            && tenant.TenantId != Guid.Empty
            && await members.FindMemberAsync(tenant.TenantId, subjectId, ct) is { IsOwner: true } member
            && !MembershipLiveness.HasEnded(member.AccessEndsAt, time.GetUtcNow().UtcDateTime);
    }
}

/// <summary>Whether to show the banner that Nocturne Relay stops soon or has stopped.</summary>
public sealed class RelayNoticeResponse
{
    public bool Show { get; init; }

    /// <summary>Whether the relay, and every alert sent through it, has already stopped.</summary>
    public bool Ended { get; init; }

    /// <summary>Whether a payment for the relay plan failed and the relay has not stopped yet.</summary>
    public bool PaymentFailed { get; init; }

    /// <summary>When the relay stops unless the plan is paid; null when the relay has not dated it.</summary>
    public DateTimeOffset? GraceUntil { get; init; }

    /// <summary>
    /// Whether the caller is a server admin, who holds the relay plan. A site owner who is not is
    /// told to ask one rather than to pay.
    /// </summary>
    public bool ServerAdmin { get; init; }
}
