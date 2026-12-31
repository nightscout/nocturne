using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Monitoring;

/// <summary>
/// One answer for a phone that sounds for someone else, such as a parent's phone. It holds the newest readings,
/// the open alerts, whether the alert rules or the Do Not Disturb windows changed, and the last check-in of the
/// wearer's phone.
/// </summary>
/// <remarks>
/// Open to members only: a public share link and a guest link are refused, because the versions tell when the
/// household changed its alert settings.
/// </remarks>
/// <seealso cref="FollowReader"/>
[ApiController]
[Tags("Monitoring")]
[Authorize]
[Route("api/v4/follow")]
[DenyNoAccountViewer]
[ErrorEnvelope]
[Produces("application/json")]
public class FollowController(FollowReader reader) : ControllerBase
{
    /// <summary>
    /// Read what a phone that follows asks for every few minutes. The recurring Do Not Disturb schedule is not part
    /// of it: a phone that evaluates rules itself also reads <c>GET /api/v4/tenant-alert-settings</c>. The caller
    /// needs one of <c>glucose.read</c>, <c>alerts.read</c> and <c>devices.read</c>. Each part has a <c>status</c>:
    /// <c>read</c>, <c>not_permitted</c> when the caller's permissions do not include it, or <c>failed</c>. Only a
    /// part that was read has a value.
    /// </summary>
    /// <param name="since">
    /// Readings dated at or after this time are returned, at most the last 24 hours and the newest 1000. The answer
    /// says from when it is whole. Without it, or when it is later than the server's time, the last 3 hours.
    /// </param>
    /// <param name="ct">Cancels the read.</param>
    [HttpGet]
    [RequireScope(Scope.GlucoseRead, Scope.AlertsRead, Scope.DevicesRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(FollowResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<FollowResponse>> GetFollow([FromQuery] DateTime? since, CancellationToken ct)
    {
        var viewer = new OpenAlertViewer(
            HttpContext.GetAlertAcknowledgementAuthority(), NamesMembers: true, ReceiptsOnlyFor: null);
        return Ok(await reader.ReadAsync(since?.AsUtc(), viewer, ct));
    }
}
