using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Projections;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Repository for managing meter glucose (fingerstick) records in the database. A LegacyId-only type
/// (no SyncId-upsert, no deduplication), so it uses the shared
/// <see cref="V4RepositoryBase{TModel,TEntity}"/> behaviour unchanged plus the meter-glucose-specific
/// queries below.
/// </summary>
public class MeterGlucoseRepository : V4RepositoryBase<MeterGlucose, MeterGlucoseEntity>, IMeterGlucoseRepository
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MeterGlucoseRepository"/> class.
    /// </summary>
    // logger is unused for this LegacyId-only type but retained for DI + direct test construction.
    public MeterGlucoseRepository(INocturneDbContextFactory contextFactory, IAuditContext auditContext, ILogger<MeterGlucoseRepository> logger, IRecordChangePublisher? changes = null, IDataEventSink<Entry>? entrySink = null)
        : base(contextFactory, auditContext, logger, changes, entrySink)
    {
    }

    /// <inheritdoc />
    protected override Entry? ProjectToLegacyEntry(MeterGlucose model) => EntryProjection.FromMeterGlucose(model);

    /// <inheritdoc />
    protected override MeterGlucoseEntity ToEntity(MeterGlucose model) => MeterGlucoseMapper.ToEntity(model);

    /// <inheritdoc />
    protected override MeterGlucose ToDomain(MeterGlucoseEntity entity) => MeterGlucoseMapper.ToDomainModel(entity);

    /// <inheritdoc />
    protected override void ApplyUpdate(MeterGlucoseEntity target, MeterGlucose source) =>
        MeterGlucoseMapper.UpdateEntity(target, source);

    /// <inheritdoc />
    public async Task<int> DeleteAsync(RecordSelector selector, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await AuditedSoftDeleteAndBroadcastAsync(
            ctx, ctx.MeterGlucose.Selected(selector), selector.Scope, DuplicateDelete.PromoteSurvivor, origin, ct);
    }

    /// <summary>
    /// Deletes all meter glucose records within the given time range.
    /// </summary>
    /// <param name="from">Inclusive start, or null for no lower bound.</param>
    /// <param name="to">Inclusive end, or null for no upper bound.</param>
    /// <param name="origin">Whether the delete is a live event; see <see cref="V4RepositoryBase{TModel,TEntity}.RaiseBroadcastAsync"/>.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Number of records deleted.</returns>
    public async Task<int> DeleteByTimeRangeAsync(DateTime? from, DateTime? to, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var query = ctx.MeterGlucose.InWindow(from, to);

        return await AuditedSoftDeleteAndBroadcastAsync(
            ctx, query, $"timestamp={from:O}..{to:O}", DuplicateDelete.PromoteSurvivor, origin, ct);
    }

    /// <inheritdoc />
    public async Task<int> DeleteByClientIdOrTimestampAsync(
        string clientId, DateTime timestamp, Guid? onlyId, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var rows = ctx.MeterGlucose.MatchingEntry(clientId, timestamp, onlyId);
        return await AuditedSoftDeleteAndBroadcastAsync(
            ctx, rows, $"client id or timestamp={timestamp:O}", DuplicateDelete.PromoteSurvivor, origin, ct);
    }

    /// <inheritdoc />
    public async Task<int> DeleteAtInstantsAsync(
        IReadOnlyCollection<DateTime> instants, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await AuditedSoftDeleteAndBroadcastAsync(
            ctx, ctx.MeterGlucose.AtInstants(instants), $"timestamp={instants.Count} instants, {instants.Min():O}..{instants.Max():O}",
            DuplicateDelete.PromoteSurvivor, origin, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MeterGlucose>> GetUnattributedAsync(DateTime? from, DateTime? to, int limit, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx.GetUnattributedAsync<MeterGlucoseEntity>(from, to, limit, ct);
        return entities.Select(MeterGlucoseMapper.ToDomainModel).ToList();
    }

    /// <inheritdoc />
    public async Task<int> SetPatientDeviceIdsAsync(IReadOnlyDictionary<Guid, Guid> patientDeviceIdByRecordId, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.SetPatientDeviceIdsAsync<MeterGlucoseEntity>(patientDeviceIdByRecordId, ct);
    }
}
