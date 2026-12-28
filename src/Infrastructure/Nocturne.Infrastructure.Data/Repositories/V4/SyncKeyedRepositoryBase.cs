using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// <see cref="V4RepositoryBase{TModel,TEntity}"/> for the record types the upstream source names by an
/// <see cref="ISyncDedupable"/> key, adding the lookup and the delete issued against that key rather
/// than a Nocturne id — the surface a connector needs to reconcile its own records.
/// </summary>
/// <typeparam name="TModel">The V4 domain record type.</typeparam>
/// <typeparam name="TEntity">The EF entity type backing <typeparamref name="TModel"/>.</typeparam>
public abstract class SyncKeyedRepositoryBase<TModel, TEntity> : V4RepositoryBase<TModel, TEntity>
    where TModel : class, IV4Record
    where TEntity : class, IV4TimeSeriesEntity, IAuditable, ISystemTimestamped, ISyncDedupable
{
    /// <inheritdoc />
    protected SyncKeyedRepositoryBase(
        INocturneDbContextFactory contextFactory,
        IAuditContext auditContext,
        ILogger logger,
        IRecordChangePublisher? changes = null,
        IDataEventSink<Entry>? entrySink = null,
        IDuplicateLinker? linker = null)
        : base(contextFactory, auditContext, logger, changes, entrySink, linker)
    {
    }

    /// <summary>
    /// Soft-deletes the live record holding the given (data source, sync identifier) pair — at most
    /// one, because every entity served here carries the partial unique index of
    /// <see cref="NocturneDbContext.SyncDedupedEntities"/>. The global query filter scopes the
    /// lookup to the current tenant and skips rows already soft-deleted, so a repeat call for the
    /// same key returns 0. Every other source's copy deduplication linked it to goes with it, unless
    /// <see cref="V4RepositoryBase{TModel,TEntity}.UserDeletesOfAsync"/> keeps it.
    /// </summary>
    /// <remarks>
    /// Declared only on the contracts whose callers delete by the upstream key (boluses, carb
    /// intakes, basal injections, notes, device events). No writer deletes a BG check, temp basal
    /// or device-status snapshot that way; a snapshot goes with the devicestatus document it was
    /// decomposed from, which <c>DeviceStatusDecomposer</c> deletes by legacy id.
    /// </remarks>
    /// <param name="dataSource">The external data source name.</param>
    /// <param name="syncIdentifier">The external sync identifier.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of records soft-deleted.</returns>
    public async Task<int> DeleteBySyncIdentifierAsync(
        string dataSource, string syncIdentifier, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await UserDeleteAndBroadcastAsync(
            ctx,
            ctx.Set<TEntity>().Where(e => e.DataSource == dataSource && e.SyncIdentifier == syncIdentifier),
            $"sync_identifier={dataSource}/{syncIdentifier}", origin, ct);
    }

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.IBolusRepository.WithdrawBySyncIdentifierAsync"/>
    public async Task<int> WithdrawBySyncIdentifierAsync(
        string dataSource, string syncIdentifier, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await AuditedSoftDeleteAndBroadcastAsync(
            ctx,
            Withdrawable(ctx.Set<TEntity>()).Where(e => e.DataSource == dataSource && e.SyncIdentifier == syncIdentifier),
            $"sync_identifier={dataSource}/{syncIdentifier}", DuplicateDelete.PromoteSurvivor, origin, ct);
    }

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.ISyncKeyedRepository{T}.WithdrawUneditedAsync"/>
    public async Task<IReadOnlyList<TModel>> WithdrawUneditedAsync(
        string dataSource, IReadOnlyCollection<string> keys, DateTime? auditedSince, WriteOrigin origin,
        CancellationToken ct = default)
    {
        if (keys.Count == 0)
            return [];

        string[] syncIdentifiers = [.. keys];
        var legacyIds = LegacyKeyCase.LookupForms<TEntity>(keys);
        var deleted = await DeleteUneditedAsync(
            ctx => WithoutAdditions(ctx, ctx.Set<TEntity>().Where(e => e.DataSource == dataSource
                && (syncIdentifiers.Contains(e.SyncIdentifier!)
                    || (e.SyncIdentifier == null && legacyIds.Contains(e.LegacyId!)))), dataSource),
            $"data_source={dataSource};key={string.Join(",", syncIdentifiers)}", auditedSince, origin, ct);
        return [.. deleted.Entities.Select(ToDomain)];
    }

    /// <summary><paramref name="rows"/> of <paramref name="dataSource"/> without those a person added something to that another table holds.</summary>
    protected virtual IQueryable<TEntity> WithoutAdditions(NocturneDbContext ctx, IQueryable<TEntity> rows, string dataSource) => rows;

    /// <summary>The rows a withdrawal may find, for a type whose reads hide some of its own source's rows.</summary>
    protected virtual IQueryable<TEntity> Withdrawable(IQueryable<TEntity> rows) => rows;

    /// <summary>
    /// Finds a single record by data source and sync identifier. The global query filter
    /// automatically scopes the lookup to the current tenant and excludes soft-deleted rows.
    /// </summary>
    /// <param name="dataSource">The external data source name.</param>
    /// <param name="syncIdentifier">The external sync identifier.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The matching record, or <see langword="null"/> when none matches.</returns>
    public async Task<TModel?> FindBySyncIdentifierAsync(
        string dataSource, string syncIdentifier, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entity = await ctx.Set<TEntity>()
            .FirstOrDefaultAsync(e => e.DataSource == dataSource && e.SyncIdentifier == syncIdentifier, ct);
        return entity is null ? null : ToDomain(entity);
    }
}
