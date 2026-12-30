using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The unattributed-backlog read and the batch back-stamp write, shared by every repository whose
/// records carry a <c>patient_device_id</c>.
/// </summary>
public static class DeviceAttributionExtensions
{
    /// <summary>
    /// Unattributed rows within the time window, newest first, capped at <paramref name="limit"/>.
    /// </summary>
    public static Task<List<TEntity>> GetUnattributedAsync<TEntity>(
        this NocturneDbContext ctx,
        DateTime? from,
        DateTime? to,
        int limit,
        CancellationToken ct,
        Expression<Func<TEntity, bool>>? filter = null)
        where TEntity : class, IV4TimeSeriesEntity, IDeviceAttributedEntity
    {
        var query = ctx.Set<TEntity>().AsNoTracking().InWindow(from, to);
        if (filter is not null) query = query.Where(filter);
        return query.UnattributedNewestFirstAsync(e => e.Timestamp, limit, ct);
    }

    /// <summary>
    /// Narrows an already-windowed query to its unattributed rows and takes the newest
    /// <paramref name="limit"/> by <paramref name="orderBy"/>.
    /// </summary>
    public static Task<List<TEntity>> UnattributedNewestFirstAsync<TEntity>(
        this IQueryable<TEntity> windowed,
        Expression<Func<TEntity, DateTime>> orderBy,
        int limit,
        CancellationToken ct)
        where TEntity : class, IDeviceAttributedEntity
        => windowed
            .Where(e => e.PatientDeviceId == null)
            .OrderByDescending(orderBy)
            .Take(limit)
            .ToListAsync(ct);

    /// <summary>
    /// Sets <c>patient_device_id</c> on the given record ids in one batch, ignoring ids absent for
    /// this tenant. Returns the number of rows updated.
    /// </summary>
    /// <remarks>
    /// A basal dose that nothing changed since it was stored still counts as unchanged: once the audit log is purged, a
    /// change is all that is left to tell that a person may have edited it (<see cref="PersonEdits"/>). A reading is left
    /// out, as its stream's history reads that time.
    /// </remarks>
    public static async Task<int> SetPatientDeviceIdsAsync<TEntity>(
        this NocturneDbContext ctx,
        IReadOnlyDictionary<Guid, Guid> patientDeviceIdByRecordId,
        CancellationToken ct)
        where TEntity : class, IDeviceAttributedEntity
    {
        if (patientDeviceIdByRecordId.Count == 0) return 0;

        var ids = patientDeviceIdByRecordId.Keys.ToList();
        if (!typeof(IPartlyMarkedEdits).IsAssignableFrom(typeof(TEntity)) || typeof(IMovedRow).IsAssignableFrom(typeof(TEntity)))
            return await SaveAsync(ct);

        return await ctx.ExecuteInTransactionAsync(
            async token =>
            {
                await ctx.PlanForEachArrayAsync(ids.Count, token);
                var untouched = ctx.Set<TEntity>().Where(e => ids.Contains(e.Id)
                    && EF.Property<DateTime>(e, nameof(ISystemTimestamped.SysUpdatedAt)) == EF.Property<DateTime>(e, nameof(ISystemTimestamped.SysCreatedAt)));
                // An update to its own value is the lock, so no other write changes one of them before the save.
                await untouched.ExecuteUpdateAsync(s => s.SetProperty(e => e.PatientDeviceId, e => e.PatientDeviceId), token);
                Guid[] unchanged = [.. await untouched.Select(e => e.Id).ToListAsync(token)];
                var saved = await SaveAsync(token);
                await ctx.Set<TEntity>().Where(e => unchanged.Contains(e.Id)).ExecuteUpdateAsync(
                    s => s.SetProperty(
                        e => EF.Property<DateTime>(e, nameof(ISystemTimestamped.SysUpdatedAt)),
                        e => EF.Property<DateTime>(e, nameof(ISystemTimestamped.SysCreatedAt))),
                    token);
                return saved;
            }, ct: ct);

        async Task<int> SaveAsync(CancellationToken token)
        {
            var entities = await ctx.Set<TEntity>().Where(e => ids.Contains(e.Id)).ToListAsync(token);
            foreach (var entity in entities)
                entity.PatientDeviceId = patientDeviceIdByRecordId[entity.Id];

            return entities.Count > 0 ? await ctx.SaveChangesAsync(token) : 0;
        }
    }
}
