using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// Empties the tables of a tenant that is being deleted, each batch in a transaction of its own, so that the
/// cascade of the tenant's own row has almost nothing left to delete and stays far below the statement timeout.
/// </summary>
/// <remarks>
/// <para>
/// What a batch deleted stays deleted when the caller gives up, and the next call goes on from there. The caller
/// marks the tenant first (<c>TenantEntity.DeletionStartedAt</c>), so nothing serves a tenant half of whose rows
/// are gone, and deletes its row afterwards, whose cascade takes the rows a write under way still added.
/// </para>
/// <para>
/// Tables go children first, so no batch cascades into a large table or sets a reference to null on rows that are
/// about to go. A batch locks only rows of this tenant. It skips those another transaction holds, so two calls for one
/// tenant share the work, and a table counts as empty only once no row is left, held or not.
/// </para>
/// <para>
/// The tables that say who may reach the tenant (its members, roles and team access) are not tenant-scoped and stay for
/// the cascade, which holds the locks their writers take.
/// </para>
/// </remarks>
public static class TenantDrain
{
    private const int FirstBatch = 500;
    private const int SmallestBatch = 50;
    private const int LargestBatch = 10_000;

    /// <summary>How long a batch may take before the next one is halved; one under half of it doubles the next.</summary>
    private static readonly TimeSpan BatchTarget = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan HeldRowsWait = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Tables no entity maps any more, which an upgraded database can still hold a tenant's rows in; children first.
    /// </summary>
    private static readonly string[] UnmappedTables = ["discrepancy_details", "discrepancy_analyses"];

    /// <summary>Deletes the tenant's rows from every tenant-scoped table. Providers other than PostgreSQL leave them to the cascade.</summary>
    public static async Task RunAsync(INocturneDbContextFactory contexts, Guid tenantId, CancellationToken ct)
    {
        await using var db = await contexts.CreateForTenantAsync(tenantId, ct);
        if (!db.Database.IsNpgsql())
            return;

        var tables = TablesChildrenFirst(db.Model);
        int deleted;
        do
        {
            deleted = 0;
            foreach (var table in tables)
                deleted += await EmptyAsync(db, tenantId, table, ct);
        }
        // A sync that was running when the tenant was marked can fill a table this pass had emptied.
        while (deleted >= FirstBatch);
    }

    internal static IReadOnlyList<string> TablesChildrenFirst(IModel model)
    {
        var tables = new List<string>(UnmappedTables);
        var visited = new HashSet<IEntityType>();
        foreach (var type in model.GetEntityTypes())
            Visit(type);
        return tables.Distinct(StringComparer.Ordinal).ToList();

        void Visit(IEntityType type)
        {
            if (!typeof(ITenantScoped).IsAssignableFrom(type.ClrType) || !visited.Add(type))
                return;
            foreach (var reference in type.GetReferencingForeignKeys())
                Visit(reference.DeclaringEntityType);
            if (type.GetTableName() is { } table)
                tables.Add(SqlIdentifier.Require(table, nameof(model)));
        }
    }

    private static async Task<int> EmptyAsync(NocturneDbContext db, Guid tenantId, string table, CancellationToken ct)
    {
        var total = 0;
        var size = FirstBatch;
        while (true)
        {
            var started = Stopwatch.GetTimestamp();
            var (deleted, rowsLeft) = await DeleteBatchAsync(db, tenantId, table, size, ct);
            var took = Stopwatch.GetElapsedTime(started);

            total += deleted;
            if (!rowsLeft)
                return total;

            if (deleted == 0)
                await Task.Delay(HeldRowsWait, ct);
            else if (took > BatchTarget)
                size = Math.Max(size / 2, SmallestBatch);
            else if (took < BatchTarget / 2)
                size = Math.Min(size * 2, LargestBatch);
        }
    }

    private static Task<(int Deleted, bool RowsLeft)> DeleteBatchAsync(
        NocturneDbContext db, Guid tenantId, string table, int size, CancellationToken ct)
    {
        var delete = $$"""
            DELETE FROM {{table}}
            WHERE tenant_id = {0}
              AND ctid = ANY(ARRAY(
                SELECT ctid FROM {{table}} WHERE tenant_id = {0} LIMIT {1} FOR UPDATE SKIP LOCKED))
            """;
        var anyLeft = $$"""SELECT EXISTS (SELECT 1 FROM {{table}} WHERE tenant_id = {0}) AS "Value" """;

        return db.ExecuteInTransactionAsync(
            token => db.WriteWithHistoryClampLiftedAsync(
                async lifted =>
                {
                    // For a tenant that holds much of a table the planner expects a scan to meet its rows soon, but
                    // they lie together, so each batch could read every other tenant's rows first.
                    await db.Database.ExecuteSqlRawAsync("SET LOCAL enable_seqscan = off", lifted);
                    var deleted = await db.Database.ExecuteSqlRawAsync(delete, [tenantId, size], lifted);
                    // A full batch says there may be more without a second look.
                    var rowsLeft = deleted == size
                        || await db.Database.SqlQueryRaw<bool>(anyLeft, tenantId).SingleAsync(lifted);
                    return (deleted, rowsLeft);
                },
                token),
            ct: ct);
    }
}
