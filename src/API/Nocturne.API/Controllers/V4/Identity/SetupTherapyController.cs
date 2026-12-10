using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.SetupHub;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.SetupHub;

namespace Nocturne.API.Controllers.V4.Identity;

/// <summary>
/// The therapy settings step of setup. A caller can read this step, confirm the current therapy
/// settings, and enter a therapy profile by hand. Only the owner can use these endpoints.
/// </summary>
/// <remarks>
/// The owner's full access also carries the therapy write scope that its writes declare.
/// </remarks>
[ApiController]
[Tags("Identity")]
[Route("api/v4/setup-hub/therapy")]
[Produces("application/json")]
[Authorize]
public class SetupTherapyController(ITherapySetupService therapy) : ControllerBase, IWriteScopedController
{
    public string WriteScope => Scope.TherapyReadWrite;

    [HttpGet]
    [RequireScope(Scope.FullAccess)]
    [RemoteQuery]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(TherapyReview), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<TherapyReview>> GetTherapyReview(CancellationToken ct)
    {
        return Ok(await therapy.GetReviewAsync(ct));
    }

    [DenyDemoSubject]
    [RequireScope(Scope.FullAccess)]
    [RequireDeclaredWriteScope]
    [HttpPost("confirm")]
    [RemoteCommand(Invalidates = ["GetTherapyReview"])]
    [ProducesResponseType(typeof(TherapyReview), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TherapyReview>> ConfirmTherapySettings(CancellationToken ct)
    {
        try
        {
            return Ok(await therapy.ConfirmAsync(ct));
        }
        catch (InvalidOperationException ex)
        {
            return Problem(detail: ex.Message, statusCode: 409, title: "Conflict");
        }
    }

    [DenyDemoSubject]
    [RequireScope(Scope.FullAccess)]
    [RequireDeclaredWriteScope]
    [HttpPost("entry")]
    [RemoteCommand(Invalidates = ["GetTherapyReview", "PatientRecord_GetCarbAbsorptionRate", "SetupHub_GetSetupHub"])]
    [ProducesResponseType(typeof(TherapyReview), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TherapyReview>> EnterTherapySettings(
        [FromBody] EnterTherapySettingsRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await therapy.EnterAsync(
                request.GlucoseUnits, request.Basal, request.CarbRatio, request.Sensitivity, request.TargetRange, request.CarbsHr, ct));
        }
        catch (ArgumentException ex)
        {
            return this.BadRequestProblem(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return Problem(detail: ex.Message, statusCode: 409, title: "Conflict");
        }
    }
}

/// <summary>A hand-entered profile, with sensitivity and targets in <see cref="GlucoseUnits"/>.</summary>
public record EnterTherapySettingsRequest
{
    /// <summary>"mg/dl" or "mmol": the owner's display units the form was filled in.</summary>
    [JsonRequired]
    [RegularExpression("^(mg/dl|mmol)$")]
    public string GlucoseUnits { get; init; } = "";

    public List<TherapyEntryInput> Basal { get; init; } = [];

    public List<TherapyEntryInput> CarbRatio { get; init; } = [];

    public List<TherapyEntryInput> Sensitivity { get; init; } = [];

    public List<TargetEntryInput> TargetRange { get; init; } = [];

    /// <summary>Carbs absorbed per hour in grams, above zero; null leaves it unset.</summary>
    public int? CarbsHr { get; init; }
}
