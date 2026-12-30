using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.Health;

/// <summary>
/// <see cref="HealthSeriesRepository{TModel,TEntity}"/> for a series keyed on its observation timestamp.
/// </summary>
/// <typeparam name="TModel">The domain record type.</typeparam>
/// <typeparam name="TEntity">The entity backing <typeparamref name="TModel"/>.</typeparam>
public abstract class ObservedHealthSeriesRepository<TModel, TEntity>
    : HealthSeriesRepository<TModel, TEntity>, IObservedHealthSeriesRepository<TModel>
    where TModel : class, IProcessableDocument
    where TEntity : class, IOriginalIdentified, ITenantScoped, ISoftDeletable, ISyncDedupable, ISystemTimestamped, IObservationTimestamped, IPersonEditedEntity
{
    protected ObservedHealthSeriesRepository(
        INocturneDbContextFactory contexts, TimeProvider time, IRecordChangePublisher? changes = null)
        : base(contexts, time, changes)
    {
    }

    protected ObservedHealthSeriesRepository(DbUnitOfWork unit, TimeProvider time)
        : base(unit, time)
    {
    }

    protected sealed override long RecencyMillsOf(TEntity entity) => entity.Timestamp.ToMills();

    protected sealed override IOrderedQueryable<TEntity> NewestFirst(IQueryable<TEntity> query) =>
        query.OrderByDescending(e => e.Timestamp).ThenByDescending(e => e.Id);

    protected sealed override IQueryable<TEntity> ObservedIn(IQueryable<TEntity> query, DateTime from, DateTime to) =>
        query.Where(e => e.Timestamp >= from && e.Timestamp < to);

    /// <summary>The rows whose source owns their day. A series that no day rule covers hides nothing.</summary>
    protected virtual IQueryable<TEntity> WithoutHidden(IQueryable<TEntity> query, HiddenSourceSpans hidden) =>
        hidden.Sources.Count == 0
            ? query
            : throw new NotSupportedException($"No day of {typeof(TModel).Name} belongs to one source.");

    /// <inheritdoc />
    public async Task<bool> AnyObservedInAsync(
        DateTime from, DateTime to, HiddenSourceSpans hidden, CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        return await WithoutHidden(ObservedIn(Set(lease.Context).AsNoTracking(), from, to), hidden).AnyAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TModel>> GetNewestFirstAsync(
        int count, int skip, DateTime? from, DateTime? to, HiddenSourceSpans hidden, CancellationToken ct = default)
    {
        var asked = new HistoryReadWindow.TimePage(from, to, count, skip, Descending: true);
        // The held rows are those of every source.
        var held = hidden.Sources.Count > 0
            ? null
            : await HistoryReadWindow.PageAsync(this, "all", asked, e => e.Timestamp, ReadAsync);
        var entities = held ?? await ReadAsync(asked);
        return entities.Select(ToDomain).ToList();

        async Task<List<TEntity>> ReadAsync(HistoryReadWindow.TimePage page)
        {
            await using var lease = await OpenAsync(ct);
            var rows = WithoutHidden(Set(lease.Context).AsNoTracking().InWindow(page.From, page.To), hidden);
            return await (page.Descending ? NewestFirst(rows) : rows.OrderBy(e => e.Timestamp).ThenBy(e => e.Id))
                .Skip(page.Offset)
                .Take(page.Limit)
                .ToListAsync(ct);
        }
    }

    /// <inheritdoc />
    public async Task<int> CountInWindowAsync(
        DateTime? from, DateTime? to, HiddenSourceSpans hidden, CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        return await WithoutHidden(Set(lease.Context).AsNoTracking().InWindow(from, to), hidden).CountAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TModel>> GetByDateRangeAsync(
        DateTime from, DateTime to, int? count, int skip, HiddenSourceSpans hidden, CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var query = WithoutHidden(ObservedIn(Set(db).AsNoTracking(), from, to), hidden)
            .OrderBy(e => e.Timestamp)
            .Skip(skip);

        if (count is { } take)
            query = query.Take(take);

        var entities = await query.ToListAsync(ct);
        return entities.Select(ToDomain).ToList();
    }

    /// <inheritdoc />
    public async Task<DateTime?> GetLatestTimestampAsync(string source, DateTime notAfter, CancellationToken ct = default)
    {
        await using var lease = await OpenAsync(ct);
        var rows = Set(lease.Context).AsNoTracking().Where(e => e.DataSource == source);
        return await rows
                .Where(e => e.Timestamp <= notAfter)
                .Where(PersonEdits.IsMoved<TEntity>(false))
                .MaxAsync(e => (DateTime?)e.Timestamp, ct)
            // A person moved every record of the source, which had each at the latest when it was stored.
            ?? await rows
                .Where(PersonEdits.IsMoved<TEntity>(true))
                .MinAsync(e => (DateTime?)(e.Timestamp < e.SysCreatedAt ? e.Timestamp : e.SysCreatedAt), ct);
    }
}
