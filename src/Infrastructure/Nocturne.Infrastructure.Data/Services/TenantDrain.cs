using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// Empties the tables of a tenant that is being deleted, each batch in a transaction of its own, so that the
/// cascade of the tenant's own row has almost nothing left to delete.
/// </summary>
/// <remarks>
/// <para>
/// What a batch deleted stays deleted when the caller gives up, and the next call goes on from there. The caller
/// marks the tenant first (<see cref="TenantEntity.DeletionStartedAt"/>) and deletes its row afterwards, whose cascade
/// takes the rows a write under way still added.
/// </para>
/// <para>
/// Tables go children first, so no batch cascades into a large table. A batch locks only rows of this tenant and skips
/// those another transaction holds, so two calls for one tenant share the work and neither leaves the other's cascade
/// more than a batch of each table.
/// </para>
/// <para>
/// A deleted row stays in the table and its indexes until vacuum, and a scan steps over it: cheaply once an index scan
/// has marked it dead, and by reading it again each time while an older snapshot (a backup) is open. So a batch
/// starts where the one before it ended (<see cref="Walk"/>), and what must look at the whole tenant again runs
/// under <see cref="AllowDeadRowsAsync"/>.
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

    /// <summary>
    /// A running import can write for hours. After this many passes the tenant's row is deleted all the same, which
    /// ends the import: its next row names no tenant.
    /// </summary>
    private const int MostPasses = 3;

    /// <summary>How long a batch may take before the next one is halved; one under half of it doubles the next.</summary>
    private static readonly TimeSpan BatchTarget = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan DeadRowsTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Tables no entity maps any more, which an upgraded database can still hold a tenant's rows in; children first.
    /// </summary>
    private static readonly Walk[] UnmappedTables = [new("discrepancy_details", null, null), new("discrepancy_analyses", null, null)];

    /// <summary>
    /// The order a table's rows are deleted in: by <paramref name="Column"/>, which follows the tenant in an index over
    /// all rows and is never null. Null for a table with no such index, whose batches each start anew.
    /// </summary>
    internal sealed record Walk(string Table, string? Column, string? ColumnType);

    /// <summary>
    /// How many rows a batch locked, and the last of them. A row updated as the batch reached it is locked but not
    /// deleted, so a count of deleted rows could fall short of a full batch with more rows still to come.
    /// </summary>
    private sealed record Batch(int Chosen, string? Last);

    /// <summary>Deletes the tenant's rows from every tenant-scoped table. Providers other than PostgreSQL leave them to the cascade.</summary>
    public static async Task RunAsync(INocturneDbContextFactory contexts, Guid tenantId, CancellationToken ct)
    {
        await using var db = await contexts.CreateForTenantAsync(tenantId, ct);
        if (!db.Database.IsNpgsql())
            return;

        var walks = ChildrenFirst(db.Model);
        var rowsLeft = true;
        for (var pass = 0; rowsLeft && pass < MostPasses; pass++)
        {
            rowsLeft = false;
            foreach (var walk in walks)
            {
                await EmptyAsync(db, tenantId, walk, ct);
                rowsLeft |= await AnyLeftAsync(db, tenantId, walk.Table, ct);
            }
        }
    }

    /// <summary>
    /// Lets the rest of the transaction step over every row the drain deleted: plans that read an index, which skips a
    /// row already marked dead, and a longer statement timeout, for when an open snapshot keeps rows from being marked.
    /// The statistics still count the deleted rows, so the planner would choose a bitmap scan or read the whole table.
    /// The statements it is for lock nothing but this tenant's rows.
    /// </summary>
    private static async Task AllowDeadRowsAsync(NocturneDbContext db, CancellationToken ct)
    {
        db.Database.SetCommandTimeout(DeadRowsTimeout);
        await db.Database.ExecuteSqlRawAsync(
            $"""
            SET LOCAL statement_timeout = {(long)DeadRowsTimeout.TotalMilliseconds};
            SET LOCAL enable_seqscan = off;
            SET LOCAL enable_bitmapscan = off;
            SET LOCAL enable_indexonlyscan = off;
            SET LOCAL enable_sort = off
            """, ct);
    }

    /// <summary>
    /// <see cref="AllowDeadRowsAsync"/> for the delete of the tenant's own row. A cascade keeps its plan on the pooled
    /// connection, so it is planned anew here; a batch is not, since that would plan each row's foreign keys again.
    /// </summary>
    public static async Task PrepareCascadeAsync(NocturneDbContext db, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql())
            return;

        await AllowDeadRowsAsync(db, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL plan_cache_mode = force_custom_plan", ct);
    }

    internal static IReadOnlyList<Walk> ChildrenFirst(IModel model)
    {
        var walks = new List<Walk>(UnmappedTables);
        var visited = new HashSet<IEntityType>();
        foreach (var type in model.GetEntityTypes())
            Visit(type);
        return walks.DistinctBy(w => w.Table, StringComparer.Ordinal).ToList();

        void Visit(IEntityType type)
        {
            if (!typeof(ITenantScoped).IsAssignableFrom(type.ClrType) || !visited.Add(type))
                return;
            foreach (var reference in type.GetReferencingForeignKeys())
                Visit(reference.DeclaringEntityType);
            if (type.GetTableName() is { } table)
                walks.Add(WalkOf(type, SqlIdentifier.Require(table, nameof(model))));
        }
    }

    private static Walk WalkOf(IEntityType type, string table)
    {
        var column = type.GetIndexes().Where(i => i.GetFilter() is null).Select(i => i.Properties)
            .Concat(type.GetKeys().Select(k => k.Properties))
            .Where(p => p.Count > 1 && p[0].Name == nameof(ITenantScoped.TenantId) && !p[1].IsNullable)
            .Select(p => p[1])
            // A batch starts again at the first row with the value the last one ended on, so a column where few rows
            // share one comes first. One import or backfill stamps all its rows with the same system time.
            .OrderBy(p => p.ClrType == typeof(DateTime)
                ? p.Name.StartsWith("Sys", StringComparison.Ordinal) ? 2 : 0
                : p.ClrType == typeof(Guid) ? 1 : 3)
            .ThenBy(p => p.Name, StringComparer.Ordinal)
            .FirstOrDefault();
        return column is null
            ? new Walk(table, null, null)
            : new Walk(table, SqlIdentifier.Require(column.GetColumnName(), nameof(type)), column.GetColumnType());
    }

    private static async Task EmptyAsync(NocturneDbContext db, Guid tenantId, Walk walk, CancellationToken ct)
    {
        var size = FirstBatch;
        string? last = null;
        while (true)
        {
            var started = Stopwatch.GetTimestamp();
            var batch = await DeleteBatchAsync(db, tenantId, walk, last, size, ct);
            var took = Stopwatch.GetElapsedTime(started);
            if (batch.Chosen < size)
                return;

            last = batch.Last;
            if (took > BatchTarget)
                size = Math.Max(size / 2, SmallestBatch);
            else if (took < BatchTarget / 2)
                size = Math.Min(size * 2, LargestBatch);
        }
    }

    private static Task<Batch> DeleteBatchAsync(
        NocturneDbContext db, Guid tenantId, Walk walk, string? last, int size, CancellationToken ct)
    {
        var from = last is null ? "" : $"AND {walk.Column} >= CAST({{2}} AS {walk.ColumnType})";
        var order = walk.Column is null ? "" : $"ORDER BY {walk.Column}";
        var lastDeleted = walk.Column is null
            ? "NULL::text"
            : $"(SELECT {walk.Column}::text FROM doomed ORDER BY {walk.Column} DESC LIMIT 1)";
        var sql = $$"""
            WITH doomed AS MATERIALIZED (
                SELECT ctid AS row_at{{(walk.Column is null ? "" : $", {walk.Column}")}} FROM {{walk.Table}}
                WHERE tenant_id = {0} {{from}}
                {{order}} LIMIT {1} FOR UPDATE SKIP LOCKED),
            deleted AS (
                DELETE FROM {{walk.Table}}
                WHERE tenant_id = {0} AND ctid = ANY(ARRAY(SELECT row_at FROM doomed)))
            SELECT (SELECT count(*)::int FROM doomed) AS "Chosen", {{lastDeleted}} AS "Last"
            """;
        object[] parameters = last is null ? [tenantId, size] : [tenantId, size, last];

        return OverDeadRowsAsync(
            db, async token => (await db.Database.SqlQueryRaw<Batch>(sql, parameters).ToListAsync(token)).Single(), ct);
    }

    /// <summary>
    /// Asked in the cascade's own terms, so that this scan, and not the one that holds the site's locks, is the one
    /// that marks the deleted rows dead.
    /// </summary>
    private static Task<bool> AnyLeftAsync(NocturneDbContext db, Guid tenantId, string table, CancellationToken ct)
    {
        var sql = $$"""SELECT EXISTS (SELECT 1 FROM {{table}} WHERE tenant_id = {0}) AS "Value" """;
        return OverDeadRowsAsync(
            db, async token => (await db.Database.SqlQueryRaw<bool>(sql, tenantId).ToListAsync(token)).Single(), ct);
    }

    private static Task<T> OverDeadRowsAsync<T>(
        NocturneDbContext db, Func<CancellationToken, Task<T>> statement, CancellationToken ct) =>
        db.ExecuteInTransactionAsync(
            async token =>
            {
                await AllowDeadRowsAsync(db, token);
                return await db.WriteWithHistoryClampLiftedAsync(statement, token);
            },
            ct: ct);
}
