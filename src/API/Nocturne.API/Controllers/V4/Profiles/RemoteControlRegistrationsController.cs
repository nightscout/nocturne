using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Controllers.V4.Profiles;

/// <summary>
/// What a caregiver app needs to send remote commands to the app that uploads for a person: its push
/// token, the commands it accepts, its override presets, its profile edit limits and its scheduled profile
/// switches. One registration per data source, replaced whole by each write. The legacy profile reads
/// serve the most recently written one on the newest profile document, where LoopFollow and Loop
/// Caregiver read it.
/// </summary>
/// <remarks>
/// Writes need <c>therapy.readwrite</c>, as profile writes do. Reads need <c>therapy.read</c>, and name the
/// phone to the callers the profile reads name it to (<see cref="PushTargetReadGuard"/>). Never response-cached: a new token must read back at once.
/// </remarks>
/// <seealso cref="RemoteControlRegistrations"/>
[ApiController]
[Tags("Profiles")]
[Route("api/v4/profile/remote-control")]
[Authorize]
[ErrorEnvelope]
[Produces("application/json")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class RemoteControlRegistrationsController(RemoteControlRegistrations registrations)
    : ControllerBase, IWriteScopedController
{
    /// <summary>
    /// The registration describes the device that takes commands for the person's therapy, and it is served on
    /// the profile document, so it is gated as the profile writes are.
    /// </summary>
    public string WriteScope => Scope.TherapyReadWrite;

    /// <summary>Every registration, the most recently written first.</summary>
    [HttpGet]
    [RequireScope(Scope.TherapyRead)]
    [ProducesResponseType(typeof(IReadOnlyList<RemoteControlRegistration>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<RemoteControlRegistration>>> GetRemoteControlRegistrations(
        CancellationToken ct = default) =>
        Ok((await registrations.GetAllAsync(ct)).Select(registration => PushTargetReadGuard.Redact(registration, HttpContext)).ToList());

    /// <summary>The registration of <paramref name="dataSource"/>.</summary>
    [HttpGet("{dataSource}")]
    [RequireScope(Scope.TherapyRead)]
    [ProducesResponseType(typeof(RemoteControlRegistration), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RemoteControlRegistration>> GetRemoteControlRegistration(
        string dataSource, CancellationToken ct = default) =>
        await registrations.GetAsync(dataSource, ct) is { } registration ? Ok(PushTargetReadGuard.Redact(registration, HttpContext)) : NotFound();

    /// <summary>
    /// Replace the registration of <paramref name="dataSource"/> with the body, or add it. Fields the body
    /// leaves out are no longer served. 201 when the data source had none, otherwise 200.
    /// </summary>
    /// <param name="dataSource">The uploader's data source, as its records name it.</param>
    /// <param name="registration">The registration. Its <c>dataSource</c>, <c>createdAt</c> and <c>modifiedAt</c> are ignored.</param>
    /// <param name="ct">Cancels the operation.</param>
    [HttpPut("{dataSource}")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(typeof(RemoteControlRegistration), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(RemoteControlRegistration), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<RemoteControlRegistration>> PutRemoteControlRegistration(
        string dataSource, [FromBody] RemoteControlRegistration registration, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(dataSource) || dataSource.Length > RecordColumnLengths.Provenance)
            return this.BadRequestProblem($"The data source must be 1 to {RecordColumnLengths.Provenance} characters.");

        registration.DataSource = dataSource;
        var written = await registrations.PutAsync(registration, ct);

        return written.Created
            ? CreatedAtAction(nameof(GetRemoteControlRegistration), new { dataSource }, written.Registration)
            : Ok(written.Registration);
    }

    /// <summary>Remove the registration of <paramref name="dataSource"/>, so the profile reads serve another or none.</summary>
    [HttpDelete("{dataSource}")]
    [RequireDeclaredWriteScope]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DeleteRemoteControlRegistration(string dataSource, CancellationToken ct = default) =>
        await registrations.DeleteAsync(dataSource, ct) ? NoContent() : NotFound();
}
