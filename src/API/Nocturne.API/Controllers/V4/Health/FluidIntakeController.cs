using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Health;

/// <summary>
/// Drinks a person logged, with the volume of each, from apps such as Google Health. Callers can
/// list, read, add, update and delete them.
/// </summary>
/// <remarks>
/// Fluid intake is nutrition data, so it is read and written under the food scopes, and a share sees
/// it when it is granted food.
/// </remarks>
/// <seealso cref="IFluidIntakeService"/>
[ApiController]
[Tags("Health")]
[Route("api/v4/[controller]")]
[Produces("application/json")]
public class FluidIntakeController(IFluidIntakeService fluidIntakeService)
    : HealthSeriesControllerBase<FluidIntake, UpsertFluidIntakeRequest>
{
    protected override string RecordTypeName => "Fluid intake";

    protected override Task<IEnumerable<FluidIntake>> ReadPageAsync(int count, int skip, CancellationToken ct) =>
        fluidIntakeService.GetFluidIntakesAsync(count, skip, cancellationToken: ct);

    protected override Task<IEnumerable<FluidIntake>> ReadRangeAsync(
        DateTime from, DateTime to, int count, int skip, CancellationToken ct) =>
        fluidIntakeService.GetFluidIntakesByDateRangeAsync(from, to, count, skip, ct);

    protected override Task<FluidIntake?> ReadAsync(string id, CancellationToken ct) =>
        fluidIntakeService.GetFluidIntakeByIdAsync(id, ct);

    protected override Task<IEnumerable<FluidIntake>> WriteManyAsync(IReadOnlyList<FluidIntake> models, CancellationToken ct) =>
        fluidIntakeService.CreateFluidIntakesAsync(models, WriteOrigin.Live, ct);

    protected override Task<FluidIntake?> WriteAsync(string id, FluidIntake model, CancellationToken ct) =>
        fluidIntakeService.UpdateFluidIntakeAsync(id, model, ct);

    protected override Task<bool> EraseAsync(string id, CancellationToken ct) =>
        fluidIntakeService.DeleteFluidIntakeAsync(id, ct);

    protected override FluidIntake ToModel(UpsertFluidIntakeRequest request) => new()
    {
        Timestamp = request.Timestamp.UtcDateTime,
        UtcOffset = request.UtcOffset ?? request.Timestamp.WrittenOffsetMinutes(),
        VolumeMl = request.VolumeMl,
        Device = request.Device,
        EnteredBy = request.App,
        DataSource = request.DataSource,
        SyncIdentifier = request.SyncIdentifier,
    };

    /// <summary>
    /// Get fluid intake records with optional pagination and date filtering.
    /// A date range without <c>count</c> returns at most the maximum page size of records; page through the rest with <c>skip</c>.
    /// </summary>
    /// <param name="count">Maximum number of records to return (default: 10, or up to the ceiling when from/to are specified)</param>
    /// <param name="skip">Number of records to skip for pagination (default: 0)</param>
    /// <param name="from">Start of date range (inclusive).</param>
    /// <param name="to">End of date range (exclusive).</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [HttpGet]
    [RemoteQuery]
    [RequireScope(Scope.FoodRead)]
    [ProducesResponseType(typeof(IEnumerable<FluidIntake>), 200)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public Task<ActionResult<IEnumerable<FluidIntake>>> GetFluidIntakes(
        [FromQuery] int? count = null,
        [FromQuery] int skip = 0,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        CancellationToken cancellationToken = default
    ) => ListResponseAsync(count, skip, from, to, cancellationToken);

    /// <summary>Get a specific fluid intake record by ID</summary>
    /// <param name="id">Record ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [HttpGet("{id}")]
    [RequireScope(Scope.FoodRead)]
    [ProducesResponseType(typeof(FluidIntake), 200)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public Task<ActionResult<FluidIntake>> GetFluidIntake(
        string id,
        CancellationToken cancellationToken = default
    ) => GetResponseAsync(id, cancellationToken);

    /// <summary>Create one or more fluid intake records.</summary>
    [HttpPost]
    [RequireScope(Scope.FoodReadWrite)]
    [ProducesResponseType(typeof(IEnumerable<FluidIntake>), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public Task<ActionResult<IEnumerable<FluidIntake>>> CreateFluidIntakes(
        [FromBody] UpsertFluidIntakeRequest[] requests,
        CancellationToken cancellationToken = default
    ) => CreateResponseAsync(requests, cancellationToken);

    /// <summary>Update an existing fluid intake record</summary>
    [HttpPut("{id}")]
    [RequireScope(Scope.FoodReadWrite)]
    [ProducesResponseType(typeof(FluidIntake), 200)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public Task<ActionResult<FluidIntake>> UpdateFluidIntake(
        string id,
        [FromBody] UpsertFluidIntakeRequest request,
        CancellationToken cancellationToken = default
    ) => UpdateResponseAsync(id, ToModel(request), cancellationToken);

    /// <summary>Delete a fluid intake record by ID</summary>
    [HttpDelete("{id}")]
    [RequireScope(Scope.FoodReadWrite)]
    [ProducesResponseType(200)]
    [ProducesResponseType(404)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public Task<ActionResult> DeleteFluidIntake(
        string id,
        CancellationToken cancellationToken = default
    ) => DeleteResponseAsync(id, cancellationToken);
}
