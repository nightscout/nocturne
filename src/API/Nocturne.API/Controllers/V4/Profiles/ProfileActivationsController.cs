using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Profiles;

/// <summary>
/// Profile switches recorded for a person. List switches, read the switch in force and the current status,
/// and create, renew, end, and delete switches.
/// </summary>
/// <remarks>
/// Reads the <see cref="ProfileActivation"/>s, each one stored and the one in force, and writes the
/// profile switches a person records in Nocturne (<see cref="NativeProfileSwitches"/>) and those an AID
/// uploader sends (<see cref="UploadedProfileSwitches"/>).
///
/// Never response-cached: an activation an uploader posts must read back on the next poll, and the
/// one in force changes with it. See <see cref="ProfileController.GetProfileSummary"/>.
/// </remarks>
[ApiController]
[Tags("Profiles")]
[Route("api/v4/profile/activations")]
[Authorize]
[Produces("application/json")]
public class ProfileActivationsController : ControllerBase
{
    private const int MaxActivations = 1000;
    private static readonly TimeSpan DefaultWindow = TimeSpan.FromDays(30);

    private readonly IProfileActivationRepository _activations;
    private readonly IProfileActivationResolver _resolver;
    private readonly NativeProfileSwitches _native;
    private readonly UploadedProfileSwitches _uploaded;

    public ProfileActivationsController(
        IProfileActivationRepository activations,
        IProfileActivationResolver resolver,
        NativeProfileSwitches native,
        UploadedProfileSwitches uploaded)
    {
        _activations = activations;
        _resolver = resolver;
        _native = native;
        _uploaded = uploaded;
    }

    /// <summary>
    /// The activations that ran during the window, requested and effective alike, oldest first.
    /// </summary>
    /// <param name="from">Window start; 30 days before <paramref name="to"/> when omitted.</param>
    /// <param name="to">Window end; now when omitted.</param>
    /// <param name="applied">
    /// Only the activations in force at some moment of the window, as the profile resolvers select them,
    /// each whole: what another instance replicates to read the same profile at every moment.
    /// </param>
    /// <param name="ct">Cancels the operation.</param>
    [HttpGet]
    [RequireScope(Scope.TherapyRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(IReadOnlyList<ProfileActivationDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IReadOnlyList<ProfileActivationDto>>> GetActivations(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] bool applied = false,
        CancellationToken ct = default)
    {
        var end = to?.AsUtc() ?? DateTime.UtcNow;
        var start = from?.AsUtc() ?? end - DefaultWindow;
        if (start > end)
            return this.BadRequestProblem("from must not be after to");

        if (applied)
        {
            // Each as its DTO at once: the schedules an activation carries are most of its size.
            return Ok(await _resolver.GetRangeAsync(start.ToMills(), end.ToMills(), ct)
                .Select(s => ProfileActivationDto.From(s.Active.Activation))
                .DistinctBy(a => a.Id)
                .OrderBy(a => a.StartMills)
                .ToListAsync(ct));
        }

        var activations = await _activations.GetOverlappingAsync(start, end, MaxActivations, ct);
        return Ok(activations.Select(ProfileActivationDto.From).ToList());
    }

    /// <summary>The activation in force at <paramref name="at"/>, or a null activation when the profile store's default is.</summary>
    /// <param name="at">The moment; now when omitted.</param>
    /// <param name="ct">Cancels the operation.</param>
    [HttpGet("active")]
    [RequireScope(Scope.TherapyRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(ActiveProfileActivationResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<ActiveProfileActivationResponse>> GetActiveActivation(
        [FromQuery] DateTime? at = null,
        CancellationToken ct = default)
    {
        var moment = (at ?? DateTime.UtcNow).ToMills();
        var active = await _resolver.GetAtAsync(moment, ct);
        return Ok(new ActiveProfileActivationResponse
        {
            Activation = active is null ? null : ProfileActivationDto.From(active.Activation),
        });
    }

    /// <summary>
    /// What applies now, what an AID system reports, and the switch recorded in Nocturne that is running,
    /// with whether it applies and whether its profile has changed since.
    /// </summary>
    [HttpGet("status")]
    [RemoteQuery]
    [RequireScope(Scope.TherapyRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(ProfileActivationStatus), StatusCodes.Status200OK)]
    public async Task<ActionResult<ProfileActivationStatus>> GetActivationStatus(CancellationToken ct = default) =>
        Ok(await _native.GetStatusAsync(ct));

    /// <summary>
    /// Records a switch to a stored profile starting now. It is recorded only: followers, uploaders and
    /// AAPS never read it, and it does not apply while an AID system reports what its pump runs
    /// (<see cref="NativeProfileSwitches"/>).
    /// </summary>
    [HttpPost]
    [RequireScope(Scope.TherapyReadWrite)]
    [RemoteCommand(Invalidates = ["GetActivationStatus", "Profile_GetProfileSummary"])]
    [ProducesResponseType(typeof(ProfileActivationDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ProfileActivationDto>> CreateActivation(
        [FromBody] CreateProfileActivationRequest request,
        CancellationToken ct = default) =>
        Recorded(await _native.CreateAsync(request, ct), StatusCodes.Status201Created);

    /// <summary>
    /// Writes a profile switch an AID uploader made, or updates in place the one its
    /// <c>(dataSource, syncIdentifier)</c> already names. It supersedes, and is superseded by, only that
    /// uploader's switches, and like a connector's it is not served on the v1 or v3 treatments feeds
    /// (<see cref="UploadedProfileSwitches"/>).
    /// </summary>
    /// <remarks>
    /// Answers <c>201 Created</c> for a new switch and <c>200 OK</c> for one updated, or stored as sent
    /// already. A credential limited to the last 24 hours changes no switch that ended before them: it gets
    /// <c>200 OK</c> with the switch as sent, or <c>409 Conflict</c> when it changed the switch and the
    /// changed one would run into those hours. A key held by a switch the owner deleted is refused with
    /// <c>409 Conflict</c>, since deleting a record stops its source from uploading it again, as is a key
    /// that names a treatment's, connector's or person's activation.
    /// </remarks>
    [HttpPost("uploads")]
    [RequireScope(Scope.TherapyReadWrite)]
    [ProducesResponseType(typeof(ProfileActivationDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProfileActivationDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ProfileActivationDto>> UpsertUploadedActivation(
        [FromBody] UpsertProfileActivationRequest request,
        CancellationToken ct = default)
    {
        var result = await _uploaded.UpsertAsync(request, ct);
        return result switch
        {
            { Outcome: UploadedProfileSwitchOutcome.Created, Activation: { } created } =>
                StatusCode(StatusCodes.Status201Created, ProfileActivationDto.From(created)),
            { Activation: { } written } => Ok(ProfileActivationDto.From(written)),
            { Outcome: UploadedProfileSwitchOutcome.UnknownDevice, Problem: var problem } =>
                this.BadRequestProblem(problem ?? "The patient device was not found."),
            _ => UploadRefused(result.Outcome),
        };
    }

    /// <summary>
    /// Deletes the switch an uploader sent under <paramref name="syncIdentifier"/>, and settles again the
    /// switches it ended. As for any record deleted through the API, the key is not uploaded again.
    /// </summary>
    /// <param name="dataSource">The uploader that sent the switch.</param>
    /// <param name="syncIdentifier">The switch's identifier within <paramref name="dataSource"/>.</param>
    /// <param name="ct">Cancels the operation.</param>
    [HttpDelete("uploads")]
    [RequireScope(Scope.TherapyReadWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult> DeleteUploadedActivation(
        [FromQuery] string dataSource,
        [FromQuery] string syncIdentifier,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(dataSource) || string.IsNullOrEmpty(syncIdentifier))
            return this.BadRequestProblem("dataSource and syncIdentifier are required");

        var outcome = await _uploaded.DeleteAsync(dataSource, syncIdentifier, ct);
        return outcome == UploadedProfileSwitchOutcome.Deleted ? NoContent() : UploadRefused(outcome);
    }

    private ObjectResult UploadRefused(UploadedProfileSwitchOutcome outcome) => outcome switch
    {
        UploadedProfileSwitchOutcome.DeletedByOwner => Problem(
            statusCode: StatusCodes.Status409Conflict, title: "Deleted switch",
            detail: "The switch with this dataSource and syncIdentifier was deleted, so it is not uploaded again."),
        UploadedProfileSwitchOutcome.OwnedByAnother => Problem(
            statusCode: StatusCodes.Status409Conflict, title: "Switch owned elsewhere",
            detail: "This dataSource and syncIdentifier name a switch a treatment, connector or person recorded."),
        _ => Problem(statusCode: StatusCodes.Status404NotFound, title: "Switch not found"),
    };

    /// <summary>
    /// Records a running switch again with its profile's current schedules, the same percentage and shift,
    /// and the end it already had.
    /// </summary>
    [HttpPost("{id:guid}/renew")]
    [RequireScope(Scope.TherapyReadWrite)]
    [RemoteCommand(Invalidates = ["GetActivationStatus", "Profile_GetProfileSummary"])]
    [ProducesResponseType(typeof(ProfileActivationDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ProfileActivationDto>> RenewActivation(Guid id, CancellationToken ct = default) =>
        Recorded(await _native.RenewAsync(id, ct), StatusCodes.Status201Created);

    /// <summary>Ends a switch recorded in Nocturne now. An uploaded or reported one belongs to its source.</summary>
    [HttpPost("{id:guid}/end")]
    [RequireScope(Scope.TherapyReadWrite)]
    [RemoteCommand(Invalidates = ["GetActivationStatus", "Profile_GetProfileSummary"])]
    [ProducesResponseType(typeof(ProfileActivationDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ProfileActivationDto>> EndActivation(Guid id, CancellationToken ct = default) =>
        Recorded(await _native.EndAsync(id, ct), StatusCodes.Status200OK);

    /// <summary>Deletes a switch recorded in Nocturne. An uploaded or reported one belongs to its source.</summary>
    [HttpDelete("{id:guid}")]
    [RequireScope(Scope.TherapyReadWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult> DeleteActivation(Guid id, CancellationToken ct = default)
    {
        var outcome = await _native.DeleteAsync(id, ct);
        if (outcome == NativeProfileSwitchOutcome.Written)
            return NoContent();
        return Refused(outcome);
    }

    private ActionResult<ProfileActivationDto> Recorded(NativeProfileSwitchResult result, int status) =>
        result is { Outcome: NativeProfileSwitchOutcome.Written, Activation: { } activation }
            ? StatusCode(status, ProfileActivationDto.From(activation))
            : Refused(result.Outcome);

    private ObjectResult Refused(NativeProfileSwitchOutcome outcome) => outcome switch
    {
        NativeProfileSwitchOutcome.ProfileNotFound => Problem(
            statusCode: StatusCodes.Status404NotFound, title: "Profile not found",
            detail: "The profile store has no profile of that name."),
        NativeProfileSwitchOutcome.AlreadyEnded => Problem(
            statusCode: StatusCodes.Status409Conflict, title: "Already ended",
            detail: "The switch has already ended."),
        NativeProfileSwitchOutcome.Uploaded => Problem(
            statusCode: StatusCodes.Status409Conflict, title: "Uploaded switch",
            detail: "This switch was uploaded as a treatment and belongs to the app that uploaded it. Change it there."),
        NativeProfileSwitchOutcome.OwnedBySource => Problem(
            statusCode: StatusCodes.Status409Conflict, title: "Reported switch",
            detail: "This switch was reported by a connector or uploader and belongs to it. Change it there."),
        _ => Problem(statusCode: StatusCodes.Status404NotFound, title: "Switch not found"),
    };
}

/// <summary>
/// Response carrying the activation in force, which a profile store on its default lacks.
/// </summary>
public class ActiveProfileActivationResponse
{
    /// <summary>Gets or sets the activation in force, or null when the profile store's default is.</summary>
    public ProfileActivationDto? Activation { get; set; }
}
