using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.JsonConverters;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// Lab HbA1c results entered by hand, usually one or two a year. Callers can list, add and delete them.
/// The results are compared with the estimated eHbA1c on the eHbA1c report.
/// </summary>
/// <remarks>
/// Not part of the V4 sync/dedup family: these rows are typed in once, never uploaded by a device or
/// connector, and never read by the eHbA1c calculation itself.
/// </remarks>
/// <seealso cref="ILabHbA1cResultRepository"/>
/// <seealso cref="LabHbA1cResult"/>
[ApiController]
[System.ComponentModel.DisplayName("Lab HbA1c")]
[Tags("Health")]
[Route("api/v4/lab-results/hba1c")]
[RequireScope(Scope.GlucoseRead)]
[Produces("application/json")]
[ClientPropertyName("labHbA1c")]
public class LabHbA1cController : ControllerBase
{
    private readonly ILabHbA1cResultRepository _repository;

    /// <summary>Initializes a new instance of <see cref="LabHbA1cController"/>.</summary>
    /// <param name="repository">The lab HbA1c result store.</param>
    public LabHbA1cController(ILabHbA1cResultRepository repository)
    {
        _repository = repository;
    }

    /// <summary>Gets every saved lab HbA1c result for the current tenant, ordered by date.</summary>
    [HttpGet]
    [RemoteQuery]
    public async Task<ActionResult<IReadOnlyList<LabHbA1cResult>>> GetAll(
        CancellationToken cancellationToken = default
    )
    {
        var results = await _repository.GetAllAsync(cancellationToken);
        return Ok(results);
    }

    /// <summary>Records a new lab HbA1c result.</summary>
    [HttpPost]
    [RequireScope(Scope.GlucoseReadWrite)]
    [RemoteCommand(Invalidates = ["GetAll"])]
    public async Task<ActionResult<LabHbA1cResult>> Create(
        [FromBody] CreateLabHbA1cResultRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var unit = EnumWireNames<A1cUnitsPreference>.Parse(request.Unit);
        if (unit is null)
            return this.BadRequestProblem($"Unit must be {string.Join(" or ", EnumWireNames.Names(typeof(A1cUnitsPreference)))}");
        if (request.Value.HasValue == request.ValuePercent.HasValue)
            return this.BadRequestProblem("Provide either Value or ValuePercent");
        if (request.ValuePercent.HasValue && unit != A1cUnitsPreference.Percent)
            return this.BadRequestProblem("ValuePercent must use percent units");
        var valuePercent = request.ValuePercent ?? (unit == A1cUnitsPreference.MmolPerMol
            ? A1cDisplayValue.ToPercent(request.Value!.Value)
            : request.Value!.Value);
        if (!double.IsFinite(valuePercent) || valuePercent is < 3.0 or > 20.0)
            return this.BadRequestProblem("Lab value must be equivalent to 3.0–20.0% (NGSP)");
        if (request.MeasuredAt > DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1))
            return this.BadRequestProblem("MeasuredAt cannot be in the future");

        var created = await _repository.CreateAsync(
            new LabHbA1cResult
            {
                MeasuredAt = request.MeasuredAt,
                ValuePercent = valuePercent,
                Note = request.Note,
            },
            cancellationToken
        );
        return Ok(created);
    }

    /// <summary>Deletes a lab HbA1c result.</summary>
    [HttpDelete("{id:guid}")]
    [RequireScope(Scope.GlucoseReadWrite)]
    [RemoteCommand(Invalidates = ["GetAll"])]
    public async Task<ActionResult> Delete(Guid id, CancellationToken cancellationToken = default)
    {
        var deleted = await _repository.DeleteAsync(id, cancellationToken);
        if (!deleted)
            return NotFound();
        return NoContent();
    }
}

/// <summary>Request body for recording a lab HbA1c result.</summary>
public class CreateLabHbA1cResultRequest
{
    /// <summary>The calendar date the blood was drawn, as <c>YYYY-MM-DD</c> or an ISO 8601 instant whose UTC date is the day.</summary>
    [JsonConverter(typeof(DayOrInstantDateOnlyConverter))]
    public DateOnly MeasuredAt { get; set; }

    /// <summary>Lab-reported HbA1c in DCCT/NGSP percent (3.0-20.0).</summary>
    public double? ValuePercent { get; set; }

    public double? Value { get; set; }
    public string Unit { get; set; } = "percent";

    /// <summary>Optional free-text note (e.g. lab name), at most <see cref="ColumnLengths.LabHbA1cResult.Note"/> characters.</summary>
    public string? Note { get; set; }
}
