using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.Health;

/// <summary>
/// <see cref="IHealthSeriesRepository{T}"/> over one health series table. These rows are not V4
/// records: they carry no legacy id, audit columns or duplicate links, so they upsert by
/// <see cref="HealthSeriesUpsertPlan{TEntity}"/> rather than through
/// <see cref="V4.SyncUpsertRepositoryBase{TModel,TEntity}"/>. Each call runs on its own context, or on the caller's <see cref="DbUnitOfWork"/> when constructed over one.
/// </summary>
/// <remarks>
/// A committed write that stores, changes, deletes or retires a row is announced
/// (<see cref="IRecordChangePublisher"/>) as <typeparamref name="TModel"/>, naming the records of a call that stored or changed any; one on a
/// unit is announced by the unit's owner after its commit (<see cref="DbUnitOfWork.AnnounceAsync"/>).
/// A write that changes no row announces nothing.
/// </remarks>
/// <typeparam name="TModel">The domain record type.</typeparam>
/// <typeparam name="TEntity">The entity backing <typeparamref name="TModel"/>.</typeparam>
public abstract class HealthSeriesRepository<TModel, TEntity> : IHealthSeriesRepository<TModel>
    where TModel : class, IProcessableDocument
    where TEntity : class, IOriginalIdentified, ITenantScoped, ISoftDeletable, ISyncDedupable, IPersonEditedEntity
{
    private readonly INocturneDbContextFactory? _contexts;
    private readonly DbUnitOfWork? _unit;
    private readonly TimeProvider _time;
    private readonly IRecordChangePublisher? _changes;

    protected HealthSeriesRepository(
        INocturneDbContextFactory contexts, TimeProvider time, IRecordChangePublisher? changes = null)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _changes = changes;
    }

    protected HealthSeriesRepository(DbUnitOfWork unit, TimeProvider time)
    {
        _unit = unit ?? throw new ArgumentNullException(nameof(unit));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    protected ValueTask<DbContextLease> OpenAsync(CancellationToken ct) => DbContextLease.OpenAsync(_unit, _contexts, ct);

    private async Task<T> AnnouncedAsync<T>(DbContextLease lease, T result, bool wrote)
    {
        if (wrote)
            await lease.WroteAsync(_changes, typeof(TModel));
        return result;
    }

    private async Task<IReadOnlyList<TModel>> NamedAsync(DbContextLease lease, IReadOnlyList<TModel> records, bool wrote)
    {
        if (wrote)
            await lease.WroteAsync(_changes, records);
        return records;
    }

    /// <summary><see cref="PersonEdits.AgainAsync{TRow, TResult}"/>, unless the write is part of a caller's unit, whose transaction the first try ended.</summary>
    private Task<T> AgainAfterAnEditAsync<T>(Func<Task<T>> write) =>
        _unit is null ? PersonEdits.AgainAsync<TEntity, T>(write) : write();

    protected abstract DbSet<TEntity> Set(NocturneDbContext db);

    protected abstract TModel ToDomain(TEntity entity);

    protected abstract TEntity ToEntity(TModel model);

    protected abstract void Apply(TEntity entity, TModel model);

    /// <summary>
    /// The record an update applies to <paramref name="stored"/>. A series whose v4 request cannot carry a stored field
    /// fills it in here, so an update that never names it does not clear it.
    /// </summary>
    protected virtual TModel ForUpdate(TEntity stored, TModel record) => record;

    /// <summary>The value of the column the history clamp reads for <paramref name="entity"/>, in Unix milliseconds.</summary>
    protected abstract long RecencyMillsOf(TEntity entity);

    protected abstract IOrderedQueryable<TEntity> NewestFirst(IQueryable<TEntity> query);

    protected abstract IQueryable<TEntity> ObservedIn(IQueryable<TEntity> query, DateTime from, DateTime to);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TModel>> GetNewestFirstAsync(int count, int skip, CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var entities = await NewestFirst(Set(db).AsNoTracking())
            .Skip(skip)
            .Take(count)
            .ToListAsync(ct);
        return entities.Select(ToDomain).ToList();
    }

    /// <inheritdoc />
    public async Task<TModel?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var entity = await FindByIdAsync(db, id, ct);
        return entity is null ? null : ToDomain(entity);
    }

    /// <inheritdoc />
    public async Task<bool> AnyObservedInAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        return await ObservedIn(Set(lease.Context).AsNoTracking(), from, to).AnyAsync(ct);
    }

    /// <inheritdoc />
    public async Task<int> CountObservedInAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        return await ObservedIn(Set(lease.Context).AsNoTracking(), from, to).CountAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TModel>> GetObservedInNewestFirstAsync(
        DateTime from, DateTime to, int count, CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var entities = await NewestFirst(ObservedIn(Set(lease.Context).AsNoTracking(), from, to))
            .Take(count)
            .ToListAsync(ct);
        return entities.Select(ToDomain).ToList();
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<TModel>> UpsertAsync(IReadOnlyCollection<TModel> records, CancellationToken ct = default) =>
        _unit is null
            ? OverlappingInsert.AgainAsync(() => AgainAfterAnEditAsync(() => UpsertOnceAsync(records, ct)))
            : UpsertOnceAsync(records, ct);

    private async Task<IReadOnlyList<TModel>> UpsertOnceAsync(IReadOnlyCollection<TModel> records, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;

        var plan = await HealthSeriesUpsertPlan.CreateAsync(db, records, ToEntity, Apply, RecencyMillsOf, ct);
        plan.ThrowIfOnlyRefused();
        var toInsert = plan.Inserted.ToList();
        var written = 0;
        if (toInsert.Count > 0 && ArrayInsertScope.IsOpen)
        {
            // One transaction, as the single save it replaces: the array insert sends a statement a chunk.
            await db.ExecuteInTransactionAsync(
                async token =>
                {
                    await db.InsertByArraysAsync(toInsert, token);
                    written = toInsert.Count + await db.WriteWithHistoryClampLiftedAsync(t => db.SaveChangesAsync(t), token);
                    return toInsert;
                },
                (inserted, token) => db.AnyLandedAsync(inserted, token),
                ct: ct);
        }
        else
        {
            if (toInsert.Count > 0)
                await Set(db).AddRangeAsync(toInsert, ct);
            written = await db.WriteWithHistoryClampLiftedAsync(token => db.SaveChangesAsync(token), ct);
        }

        return await NamedAsync(lease, plan.Writes.Select(w => ToDomain(w.Answer)).ToList(), written > 0);
    }

    /// <inheritdoc />
    public Task<TModel?> UpdateAsync(string id, TModel record, CancellationToken ct = default) =>
        AgainAfterAnEditAsync(() => UpdateOnceAsync(id, record, ct));

    private async Task<TModel?> UpdateOnceAsync(string id, TModel record, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var entity = await FindByIdAsync(db, id, ct);
        if (entity is null)
            return null;

        var update = ForUpdate(entity, record);
        PersonEdits.Write(entity, db.AuditContext, () => entity.EditKeepingSyncKey(() => Apply(entity, update)));
        // The new time may be before the caller's history clamp, which PostgreSQL checks the updated row against.
        var written = await db.WriteWithHistoryClampLiftedAsync(token => db.SaveChangesAsync(token), ct);
        return (await NamedAsync(lease, [ToDomain(entity)], written > 0))[0];
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string id, CancellationToken ct = default) =>
        AgainAfterAnEditAsync(() => DeleteOnceAsync(id, ct));

    private async Task<bool> DeleteOnceAsync(string id, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var entity = await FindByIdAsync(db, id, ct);
        if (entity is null)
            return false;

        entity.DeletedAt = _time.GetUtcNow().UtcDateTime;
        var written = await db.SaveChangesAsync(ct);
        return await AnnouncedAsync(lease, true, written > 0);
    }

    /// <inheritdoc />
    public async Task<int> PurgeSourceAsync(string source, CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var purged = await Set(lease.Context).PurgeAsync(e => e.DataSource == source, ct);
        return await AnnouncedAsync(lease, purged, purged > 0);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceRecordKey>> GetSyncKeysAsync(
        string source, DateTime from, DateTime to, int limit, CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        return await ObservedIn(Set(lease.Context).AsNoTracking(), from, to)
            .Where(e => e.DataSource == source && e.DeletedAt == null && e.SyncIdentifier != null)
            .Select(e => new SourceRecordKey(e.Id, e.SyncIdentifier!))
            .Take(limit)
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<int> RetireAsync(
        string source, IReadOnlyCollection<Guid> ids, DateTime? deletedAt, CancellationToken ct = default)
    {
        var at = deletedAt ?? _time.GetUtcNow().UtcDateTime;
        await using var lease = await OpenAsync(ct);
        var retired = await Set(lease.Context)
            .Where(e => e.DataSource == source && ids.Contains(e.Id) && e.EditedFields == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(e => e.DeletedAt, at)
                .SetProperty(e => EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty), false), ct);
        return await AnnouncedAsync(lease, retired, retired > 0);
    }

    private Task<TEntity?> FindByIdAsync(NocturneDbContext db, string id, CancellationToken ct) =>
        Set(db).FirstOrDefaultAsync(RecordIdKey.Matching<TEntity>(id), ct);
}
