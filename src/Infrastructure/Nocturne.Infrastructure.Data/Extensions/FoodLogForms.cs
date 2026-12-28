using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Keeps the two forms a food log is stored in (<see cref="FoodLogCarbs.FormsOf"/>) one record. No index spans their
/// keys, so whatever brings a form to life checks for the other under <see cref="LockFoodLogsAsync"/>.
/// </summary>
internal static class FoodLogForms
{
    private const int LockClass = 0x4E46_4C47;

    /// <summary>Whether <paramref name="syncIdentifier"/> is a food log's, which has another form.</summary>
    internal static bool Has(string? syncIdentifier) => syncIdentifier is not null && FoodLogCarbs.FormsOf(syncIdentifier).Count > 1;

    /// <summary>Makes the restores, creates and batch writes of the tenant's food logs run one at a time, to the commit.</summary>
    internal static Task LockFoodLogsAsync(this NocturneDbContext ctx, CancellationToken ct) =>
        ctx.LockForTransactionAsync(LockClass, ctx.TenantId, ct);

    /// <summary>
    /// Of the food logs of <paramref name="syncIdentifiers"/>, the keys of either form a live row holds. The history clamp is
    /// lifted, as an index would refuse a key the clamp hides.
    /// </summary>
    internal static async Task<IReadOnlySet<(string DataSource, string SyncIdentifier)>> LiveFoodLogKeysAsync(
        this NocturneDbContext ctx, IEnumerable<string> syncIdentifiers, CancellationToken ct)
    {
        var forms = syncIdentifiers.SelectMany(FoodLogCarbs.FormsOf).Distinct().ToList();
        var live = await ctx.WriteWithHistoryClampLiftedAsync(
            token => ctx.Set<CarbIntakeEntity>().AsNoTracking()
                .Where(e => e.DataSource != null && forms.Contains(e.SyncIdentifier!))
                .Select(e => new { e.DataSource, e.SyncIdentifier })
                .ToListAsync(token),
            ct);
        return live.Select(e => (e.DataSource!, e.SyncIdentifier!)).ToHashSet();
    }

    /// <summary>
    /// Counts the deletes a person made of the food logs of <paramref name="keys"/>, in either form, as the system's:
    /// each log is live again, and the old delete would refuse it as a record the person does not want.
    /// </summary>
    internal static async Task ReleaseFoodLogKeysAsync(
        this NocturneDbContext ctx, IReadOnlyCollection<(string DataSource, string SyncIdentifier)> keys, CancellationToken ct)
    {
        foreach (var source in keys.Where(key => Has(key.SyncIdentifier)).GroupBy(key => key.DataSource))
        {
            var forms = source.SelectMany(key => FoodLogCarbs.FormsOf(key.SyncIdentifier)).Distinct().ToList();
            await ctx.WriteWithHistoryClampLiftedAsync(
                token => ctx.Set<CarbIntakeEntity>().IncludingDeleted()
                    .Where(e => e.DataSource == source.Key && forms.Contains(e.SyncIdentifier!) && e.DeletedAt != null)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty), false), token),
                ct);
        }
    }
}
