using Nocturne.Core.Contracts.V4.Repositories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Controllers.V4;

/// <summary>
/// Sleep sessions recorded by wearables or health platforms. A session is a time-bounded sleep period
/// with optional stage intervals and biometric samples. Callers can list, read, add (singly or in bulk),
/// update and delete sessions.
/// </summary>
/// <remarks>
/// Sleep sessions include time-bounded sleep periods with optional stage intervals
/// and biometric samples. The list endpoint returns sessions without stages/biometrics
/// for efficiency; the detail endpoint includes them. Heart rate, HRV, blood oxygen and breathing rate are empty
/// for a caller without the heart rate scope.
/// </remarks>
/// <seealso cref="ISleepService"/>
/// <seealso cref="SleepSession"/>
[ApiController]
[Tags("Health")]
[Route("api/v4/sleep/sessions")]
[Authorize]
[SendsTreatmentsUpstream]
public class SleepController : ControllerBase
{
    private readonly ISleepService _sleepService;

    public SleepController(ISleepService sleepService)
    {
        _sleepService = sleepService;
    }

    /// <summary>
    /// Query sleep sessions with optional filtering (stages and biometrics excluded)
    /// </summary>
    [HttpGet]
    [RequireScope(Scope.SleepRead)]
    [ProducesResponseType(typeof(PaginatedResponse<SleepSession>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PaginatedResponse<SleepSession>>> GetSessions(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] SleepSessionType? type = null,
        [FromQuery] SleepSource? source = null,
        [FromQuery] int limit = 100,
        [FromQuery] int offset = 0,
        [FromQuery] string sort = "timestamp_desc",
        CancellationToken cancellationToken = default)
    {
        if (this.PrepareListPage(sort, ref limit, ref offset, out var descending) is { } invalid)
            return invalid;
        if (this.RejectDateSpan(from, to) is { } overlong)
            return overlong;

        var data = await _sleepService.GetSessionsAsync(from, to, type, source, limit, offset, descending, cancellationToken: cancellationToken);
        var total = await _sleepService.CountSessionsAsync(from, to, type, source, cancellationToken);
        return Ok(new PaginatedResponse<SleepSession> { Data = data.Select(s => SleepBodyFigures.Shown(HttpContext, s)).ToList(), Pagination = new PaginationInfo(limit, offset, total) });
    }

    /// <summary>
    /// Get a sleep session by ID (includes stages and biometric samples)
    /// </summary>
    [HttpGet("{id:guid}")]
    [RequireScope(Scope.SleepRead)]
    [ProducesResponseType(typeof(SleepSession), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SleepSession>> GetSession(Guid id, CancellationToken cancellationToken = default)
    {
        var session = await _sleepService.GetSessionByIdAsync(id, cancellationToken);
        if (session == null)
            return NotFound();
        return Ok(SleepBodyFigures.Shown(HttpContext, session));
    }

    /// <summary>
    /// Create or upsert a sleep session
    /// </summary>
    [HttpPost]
    [RequireScope(Scope.SleepReadWrite)]
    [ProducesResponseType(typeof(SleepSession), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SleepSession>> CreateSession(
        [FromBody] SleepSession session,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var created = await UpsertAsync(session, cancellationToken);
            return CreatedAtAction(nameof(GetSession), new { id = created.Id }, created);
        }
        catch (DbUpdateException)
        {
            // A concurrent request inserted a session with the same key between
            // the upsert's dedup lookup and its insert.
            return Problem(detail: "A sleep session with the same identifier was created concurrently.", statusCode: 409, title: "Conflict");
        }
    }

    /// <summary>
    /// Create or upsert sleep sessions in bulk (max 100). Sessions are upserted one by one, so a
    /// retried batch is idempotent. A session matching one the user deleted is left out of the
    /// write and of the response, where the single create answers `409 Conflict`. On a concurrent
    /// insert conflict the request fails with `409 Conflict`; sessions upserted before it stay saved,
    /// and retrying the whole batch is safe. A session that ends before it starts, or is invalid in
    /// another way, refuses the whole batch with `400 Bad Request` naming its index, and nothing is saved.
    /// </summary>
    /// <remarks>
    /// Sessions are upserted one by one with the same dedup semantics as the single create, so a
    /// retried batch is idempotent. A session matching one the user deleted is left out of the
    /// write and of the response, where the single create answers `409 Conflict`. On a
    /// concurrent-insert conflict the request stops with `409 Conflict`; sessions upserted before
    /// the conflict remain persisted, and retrying the whole batch is safe.
    /// </remarks>
    [HttpPost("bulk")]
    [RequireScope(Scope.SleepReadWrite)]
    [ProducesResponseType(typeof(SleepSession[]), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SleepSession[]>> CreateSessionsBulk(
        [FromBody] SleepSession[] sessions,
        CancellationToken cancellationToken = default)
    {
        // Sessions embed stage intervals and biometric samples, so the cap is lower than the
        // flat-record bulks' V4BulkValidation.MaxItems.
        if (this.ValidateBulkSize(sessions, "Sleep session", "sessions", maxItems: 100) is { } invalid)
            return invalid;

        if (await this.ValidateEachAsync(sessions, "Sleep session", cancellationToken) is { } rejected)
            return rejected;

        var results = new List<SleepSession>(sessions.Length);
        try
        {
            foreach (var session in sessions)
            {
                try
                {
                    results.Add(await UpsertAsync(session, cancellationToken));
                }
                catch (RecreationBlockedException)
                {
                }
            }
        }
        catch (DbUpdateException)
        {
            // A concurrent request inserted a session with the same key between
            // the upsert's dedup lookup and its insert.
            return Problem(detail: "A sleep session with the same identifier was created concurrently.", statusCode: 409, title: "Conflict");
        }

        return StatusCode(201, results.ToArray());
    }

    /// <summary>
    /// Stores <paramref name="session"/> for this caller: over a stored session it keeps the body figures the caller
    /// is not shown, and the answer leaves them out. The stored one is found as the upsert finds it.
    /// </summary>
    private async Task<SleepSession> UpsertAsync(SleepSession session, CancellationToken cancellationToken)
    {
        if (!SleepBodyFigures.MayRead(HttpContext))
        {
            var stored = string.IsNullOrEmpty(session.OriginalId)
                ? null
                : await _sleepService.GetSessionBySourceRecordAsync(session.Source, session.OriginalId, cancellationToken);
            if (stored is null && Guid.TryParse(session.Id, out var id))
                stored = await _sleepService.GetSessionByIdAsync(id, cancellationToken);
            if (stored is not null)
                SleepBodyFigures.KeepStored(session, stored);
        }

        return SleepBodyFigures.Shown(HttpContext, await _sleepService.UpsertSessionAsync(session, cancellationToken));
    }

    /// <summary>
    /// Update an existing sleep session
    /// </summary>
    [HttpPut("{id:guid}")]
    [RequireScope(Scope.SleepReadWrite)]
    [ProducesResponseType(typeof(SleepSession), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SleepSession>> UpdateSession(
        Guid id,
        [FromBody] SleepSession session,
        CancellationToken cancellationToken = default)
    {
        if (!SleepBodyFigures.MayRead(HttpContext)
            && await _sleepService.GetSessionByIdAsync(id, cancellationToken) is { } stored)
            SleepBodyFigures.KeepStored(session, stored);

        var updated = await _sleepService.UpdateSessionAsync(id, session, cancellationToken);
        if (updated == null)
            return NotFound();
        return Ok(SleepBodyFigures.Shown(HttpContext, updated));
    }

    /// <summary>
    /// Delete a sleep session
    /// </summary>
    [HttpDelete("{id:guid}")]
    [RequireScope(Scope.SleepReadWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteSession(Guid id, CancellationToken cancellationToken = default)
    {
        var deleted = await _sleepService.DeleteSessionAsync(id, cancellationToken);
        if (!deleted)
            return NotFound();
        return NoContent();
    }
}
