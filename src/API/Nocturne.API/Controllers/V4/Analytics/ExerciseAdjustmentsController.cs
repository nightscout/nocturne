using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// Which temporary targets and overrides Loop Analysis counts as exercise, besides Exercise spans:
/// every one the tenant has used, and its unused Loop override presets, for the person to mark.
/// </summary>
/// <remarks>
/// Reads need reports.read, as Loop Analysis does, and treatments.read, the category of the spans
/// listed. The choice is one definition for the whole tenant, applied to every member's analysis, so
/// it is written as tenant settings are (<see cref="Profiles.GlucoseProcessingSettingsController"/>):
/// tenant.settings, never by the demo visitor, and only from the member's own sign-in. Share and guest
/// links are refused everything, and the table is hidden from shares.
/// </remarks>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/loop-analysis/exercise-adjustments")]
[RequireScope(true, Scope.ReportsRead, Scope.TreatmentsRead)]
[DenyNoAccountViewer]
[ErrorEnvelope]
[Produces("application/json")]
[ClientPropertyName("exerciseAdjustments")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class ExerciseAdjustmentsController(IExerciseAdjustmentService service) : ControllerBase
{
    /// <summary>The most identities one save may mark.</summary>
    public const int MaxMarked = 500;

    /// <summary>
    /// Every temporary target and override identity used, with how often and for how long, the Loop
    /// override presets that never ran, and which are marked as exercise.
    /// </summary>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(ExerciseAdjustmentList), StatusCodes.Status200OK)]
    public async Task<ActionResult<ExerciseAdjustmentList>> GetExerciseAdjustments(CancellationToken cancellationToken) =>
        Ok(await service.GetAsync(cancellationToken));

    /// <summary>
    /// Replaces the identities Loop Analysis counts as exercise with <c>marked</c>; an empty list keeps
    /// only exercise spans. Needs tenant.settings.
    /// </summary>
    /// <remarks>
    /// A credential limited to 24 hours is clamped whatever its scopes
    /// (<see cref="MemberScopeResolver.IsHistoryClamped"/>), so tenant.settings alone does not keep a
    /// clamped caller out.
    /// </remarks>
    [HttpPut]
    [RequireScope(Scope.TenantSettings)]
    [DenyDemoSubject]
    [RequireInteractiveSession]
    [RemoteCommand(Invalidates = ["GetExerciseAdjustments"])]
    [ProducesResponseType(typeof(ExerciseAdjustmentList), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<ExerciseAdjustmentList>> SaveExerciseAdjustments(
        [FromBody] ExerciseAdjustmentsUpdate request, CancellationToken cancellationToken)
    {
        if (HttpContext.IsCallerHistoryClamped())
            return Forbid();

        if (request.Marked.Count > MaxMarked)
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: $"Mark at most {MaxMarked} temporary targets and overrides.");
        if (request.Marked.Any(i => i is null || i.Name?.Length > AdjustmentIdentity.MaxNameLength || !Enum.IsDefined(i.Kind)))
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Each marked item needs a kind and a name no longer than 200 characters.");

        return Ok(await service.SaveAsync(request.Marked, cancellationToken));
    }
}

/// <summary>The identities to count as exercise: <see cref="ExerciseAdjustmentRow.Identity"/> of each row to mark.</summary>
public class ExerciseAdjustmentsUpdate
{
    public List<AdjustmentIdentity> Marked { get; set; } = [];
}
