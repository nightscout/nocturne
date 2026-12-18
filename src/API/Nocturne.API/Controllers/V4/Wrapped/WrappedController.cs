using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Wrapped;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Controllers.V4.Wrapped;

/// <summary>
/// The year in review: whether it is open now, and the composed story of a year (<see cref="WrappedPeriod"/>).
/// </summary>
/// <remarks>
/// Like the year overview it is an aggregate of the year, behind <see cref="Scope.ReportsRead"/>; within it each
/// source is read only under its own read scope (<see cref="WrappedAccess"/>). A share, a history-clamped reader and
/// a year outside the window get a typed reason, not an error. Responses vary by caller, so they are cached by the
/// client only.
/// </remarks>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/wrapped")]
[Produces("application/json")]
[RequireScope(Scope.ReportsRead)]
[ClientPropertyName("wrapped")]
public class WrappedController(IWrappedService wrapped) : ControllerBase
{
    /// <summary>Whether the caller has a year in review now, and the window's dates.</summary>
    [HttpGet("availability")]
    [RemoteQuery]
    [ResponseCache(Duration = 300, Location = ResponseCacheLocation.Client)]
    [ProducesResponseType(typeof(WrappedAvailability), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ErrorEnvelope]
    public async Task<ActionResult<WrappedAvailability>> GetAvailability(CancellationToken cancellationToken = default) =>
        Ok(await wrapped.GetAvailabilityAsync(Caller(), cancellationToken));

    /// <summary>
    /// The composed story of <paramref name="year"/>. Outside the window, or for a caller who gets no story, the
    /// story carries only its <see cref="WrappedStory.Reason"/>.
    /// </summary>
    [HttpGet("story")]
    [RemoteQuery]
    [ResponseCache(Duration = 600, Location = ResponseCacheLocation.Client)]
    [ProducesResponseType(typeof(WrappedStory), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ErrorEnvelope]
    public async Task<ActionResult<WrappedStory>> GetStory([FromQuery] int year, CancellationToken cancellationToken = default)
    {
        var story = await wrapped.GetStoryAsync(year, Caller(), cancellationToken);
        if (story.Reason is not null)
            Response.Headers.CacheControl = "no-store";
        return Ok(story);
    }

    private WrappedCaller Caller() => new(
        HttpContext.GetSubjectId(),
        HttpContext.GetGrantedScopes(),
        !DenyNoAccountViewerAttribute.Refuses(HttpContext),
        HttpContext.IsCallerHistoryClamped());
}
