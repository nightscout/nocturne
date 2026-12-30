using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Devices;

/// <summary>
/// The body map of site rotation: which zones are in use, rest or have rested, which one to use next, and the
/// settings behind them.
/// </summary>
/// <remarks>
/// The settings are one choice for the whole tenant, so they are written with `tenant.settings`. Public share links and
/// guest links are refused.
/// </remarks>
[ApiController]
[System.ComponentModel.DisplayName("Site Rotation")]
[Tags("Devices")]
[Route("api/v4/site-rotation")]
[DenyNoAccountViewer]
[ErrorEnvelope]
[Produces("application/json")]
[ClientPropertyName("siteRotation")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class SiteRotationController(
    ISitePlacementRepository placements, ISiteRotationSettingsRepository settings, TimeProvider time) : ControllerBase
{
    /// <summary>
    /// Returns the state of every zone of the body map for one kind of site, and the zone to use next.
    /// </summary>
    /// <remarks>
    /// A caller limited to the last 24 hours gets only which zones are in use, with `historyLimited`: how long a zone
    /// has rested is history they may not see. The map of injections needs `treatments.read`, and without it the other maps
    /// name no injection.
    /// </remarks>
    /// <param name="kind">The kind of site to rotate.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("zones")]
    [RequireScope(Scope.DevicesRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(SiteRotationState), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ScopeDecidedBy(typeof(InjectionSiteReadAccess))]
    public async Task<ActionResult<SiteRotationState>> GetSiteZones(
        [FromQuery] SitePlacementKind kind = SitePlacementKind.InfusionSite, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(kind))
            return this.BadRequestProblem("kind is not valid.");
        if (!InjectionSiteReadAccess.Allows(HttpContext, kind))
            return this.ForbiddenForScope(Scope.TreatmentsRead);

        var now = time.GetUtcNow().UtcDateTime;
        var restDays = (await settings.GetAsync(ct)).Of(kind).RestDays;
        var uses = await placements.GetZoneUsesAsync(now, InjectionSiteReadAccess.Allows(HttpContext), ct);
        return Ok(SiteRotation.StateOf(kind, uses, restDays, now, HttpContext.IsCallerHistoryClamped()));
    }

    /// <summary>
    /// Lists the running trackers of a sensor, site or pod whose site is not recorded, for the kinds that are on. Empty
    /// for a caller that reads no trackers.
    /// </summary>
    [HttpGet("runs-without-site")]
    [RequireScope(Scope.DevicesRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<RunWithoutSite>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<RunWithoutSite>>> GetRunsWithoutSite(CancellationToken ct = default)
    {
        if (!TrackerReadAccess.Allows(HttpContext))
            return Ok(new List<RunWithoutSite>());

        var kinds = await settings.GetAsync(ct);
        return Ok((await placements.GetRunsWithoutSiteAsync(ct)).Where(r => kinds.Of(r.Kind).Enabled).ToList());
    }

    /// <summary>Returns which kinds of site the tenant records, and how long a zone rests after each.</summary>
    [HttpGet("settings")]
    [RequireScope(Scope.DevicesRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(SiteRotationSettings), StatusCodes.Status200OK)]
    public async Task<ActionResult<SiteRotationSettings>> GetSiteRotationSettings(CancellationToken ct = default) =>
        Ok(await settings.GetAsync(ct));

    /// <summary>
    /// Changes the settings of each kind in the request. A kind that is left out keeps its settings. Needs tenant.settings.
    /// </summary>
    [HttpPut("settings")]
    [RequireScope(Scope.TenantSettings)]
    [DenyDemoSubject]
    [RemoteCommand(Invalidates = ["GetSiteRotationSettings", "GetSiteZones", "GetRunsWithoutSite"])]
    [ProducesResponseType(typeof(SiteRotationSettings), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<SiteRotationSettings>> SaveSiteRotationSettings(
        [FromBody] SiteRotationSettingsUpdate request, CancellationToken ct = default)
    {
        var sent = request.Kinds ?? [];
        if (sent.Any(k => !Enum.IsDefined(k.Kind)) || sent.DistinctBy(k => k.Kind).Count() != sent.Count)
            return this.BadRequestProblem("Each kind must be valid and named once.");
        if (sent.Any(k => k.RestDays is < 0 or > SiteRotation.MaxRestDays))
            return this.BadRequestProblem($"restDays must be 0 to {SiteRotation.MaxRestDays}.");

        var stored = await settings.GetAsync(ct);
        var saved = new SiteRotationSettings([.. stored.Kinds.Select(k => sent.FirstOrDefault(s => s.Kind == k.Kind) ?? k)]);
        await settings.SaveAsync(saved, ct);
        return Ok(saved);
    }
}

/// <summary>The settings to change.</summary>
public class SiteRotationSettingsUpdate
{
    public List<SiteKindSettings>? Kinds { get; set; }
}
