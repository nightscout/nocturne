using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Controllers.V4.Glucose;

/// <summary>
/// Blood glucose checks taken by fingerstick or another manual method. List, read, create (one or
/// in bulk), update and delete checks. List deleted checks and restore them.
/// </summary>
/// <remarks>
/// Backed by <see cref="IBGCheckRepository"/>. Inherits standard list, get-by-ID, create, update, and delete operations from
/// <see cref="V4CrudControllerBase{TModel,TCreateRequest,TUpdateRequest,TRepository}"/>.
/// Both create and update use the same <see cref="UpsertBGCheckRequest"/> shape.
/// The <c>SyncIdentifier</c> field on create is preserved verbatim; updates retain the
/// original value from the existing record.
/// </remarks>
/// <seealso cref="IBGCheckRepository"/>
/// <seealso cref="BGCheck"/>
/// <seealso cref="UpsertBGCheckRequest"/>
/// <seealso cref="V4CrudControllerBase{TModel,TCreateRequest,TUpdateRequest,TRepository}"/>
[ApiController]
[System.ComponentModel.DisplayName("BG Checks")]
[Tags("Glucose")]
[Route("api/v4/observations/bg-checks")]
[RequireScope(Scope.GlucoseRead)]
[Produces("application/json")]
public class BGCheckController(IBGCheckRepository repo)
    : V4CrudControllerBase<BGCheck, UpsertBGCheckRequest, UpsertBGCheckRequest, IBGCheckRepository>(repo)
{
    /// <inheritdoc/>
    /// <remarks>
    /// BG checks hold a glucose value and sit under the <c>glucose.read</c> share category with the
    /// other glucose tables, so they follow glucose rather than the treatments category their
    /// legacy <c>BG Check</c> event type came from.
    /// </remarks>
    public override string WriteScope => Scope.GlucoseReadWrite;

    /// <inheritdoc/>
    protected override V4BulkNaming BulkNaming => new("BG check", "checks");

    /// <summary>
    /// Maps a <see cref="UpsertBGCheckRequest"/> to a new <see cref="BGCheck"/> domain model for creation.
    /// </summary>
    /// <param name="request">The create request containing glucose value, units, and measurement metadata.</param>
    /// <returns>A new <see cref="BGCheck"/> instance ready for persistence.</returns>
    protected override BGCheck MapCreateToModel(UpsertBGCheckRequest request) => new BGCheck
    {
        Glucose = request.Glucose,
        Units = request.Units,
        GlucoseType = request.GlucoseType,
        SyncIdentifier = request.SyncIdentifier,
    }.WithHeaderFrom(request);

    /// <summary>
    /// Maps a <see cref="UpsertBGCheckRequest"/> to an updated <see cref="BGCheck"/>, preserving
    /// immutable fields (<c>CorrelationId</c>, <c>LegacyId</c>, <c>CreatedAt</c>, <c>SyncIdentifier</c>,
    /// and <c>AdditionalProperties</c>) from the <paramref name="existing"/> record.
    /// </summary>
    /// <param name="id">The record ID being updated.</param>
    /// <param name="request">The update request.</param>
    /// <param name="existing">The existing record whose immutable fields are carried forward.</param>
    /// <returns>A <see cref="BGCheck"/> instance with updated mutable fields and preserved immutable fields.</returns>
    protected override BGCheck MapUpdateToModel(Guid id, UpsertBGCheckRequest request, BGCheck existing) => new BGCheck
    {
        Id = id,
        Glucose = request.Glucose,
        Units = request.Units,
        GlucoseType = request.GlucoseType,
        CorrelationId = existing.CorrelationId,
        LegacyId = existing.LegacyId,
        CreatedAt = existing.CreatedAt,
        AdditionalProperties = existing.AdditionalProperties,
    }.WithHeaderFrom(request);

    /// <inheritdoc/>
    protected override UpsertBGCheckRequest StoredAsRequest(BGCheck stored) => new()
    {
        Timestamp = stored.Timestamp,
        UtcOffset = stored.UtcOffset,
        Device = stored.Device,
        App = stored.App,
        DataSource = stored.DataSource,
        Glucose = stored.Glucose,
        Units = stored.Units,
        GlucoseType = stored.GlucoseType,
    };

    /// <inheritdoc/>
    protected override IReadOnlyList<string[]> FieldsTogether { get; } =
        [[nameof(UpsertBGCheckRequest.Glucose), nameof(UpsertBGCheckRequest.Units)]];
}
