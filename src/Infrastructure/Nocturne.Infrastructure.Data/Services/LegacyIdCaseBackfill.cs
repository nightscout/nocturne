using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// <see cref="ILegacyIdCaseBackfill"/> over <see cref="NocturneDbContext.LegacyIdKeyedEntities"/>, in table
/// name order, then over the <c>recreation_blocks</c> of <see cref="RecreationBlockKind.LegacyId"/>.
/// </summary>
/// <remarks>
/// <para>
/// A window is the next <see cref="DefaultRowsPerStep"/> of the tenant's rows, live or deleted, along
/// <see cref="TenantHistoryKeyset"/>, so a stopped run resumes at the window it reached. The lower-casing
/// writes the column alone: no <c>sys_updated_at</c>, audit row or change event, since what a row serves
/// does not change with the case of its legacy id.
/// </para>
/// <para>
/// A live row retired because another holds its id in another case goes through
/// <see cref="AuditedBulkDeleteExtensions.AuditedSoftDeleteAsync{T}"/> as the system's delete: re-creatable,
/// stamped for v3 history, and its duplicate group moved onto a live copy. The system writes no audit row,
/// as every system sweep does.
/// </para>
/// <para>
/// Two recreation blocks of one key in two cases become one, which keeps the source, device and writer of
/// the block deleted first. A resync from the other block's source is then no longer refused by a block of
/// its own source.
/// </para>
/// </remarks>
public sealed class LegacyIdCaseBackfill : ILegacyIdCaseBackfill
{
    internal const int DefaultRowsPerStep = 5_000;

    private const string RetiredScope = "legacy_id_case_collision";

    private static readonly MethodInfo RetireMethod =
        typeof(LegacyIdCaseBackfill).GetMethod(nameof(RetireAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    private readonly INocturneDbContextFactory contexts;

    private readonly int rowsPerStep;

    public LegacyIdCaseBackfill(INocturneDbContextFactory contexts)
        : this(contexts, DefaultRowsPerStep)
    {
    }

    internal LegacyIdCaseBackfill(INocturneDbContextFactory contexts, int rowsPerStep)
    {
        this.contexts = contexts;
        this.rowsPerStep = rowsPerStep;
    }

    /// <inheritdoc />
    public async Task<LegacyIdCaseBackfillStep> RunAsync(LegacyIdCaseBackfillPosition position, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var tables = Tables(db);
        return position.Table < tables.Count
            ? await LowerRowsAsync(db, position, tables[position.Table], ct)
            : await LowerBlocksAsync(db, position, ct);
    }

    /// <summary>One table the backfill lower-cases: its legacy id column, its arrival column, and the keys it lower-cases.</summary>
    internal sealed record Table(Type Entity, string Name, string Column, string Arrival, string Pattern);

    internal static List<Table> Tables(NocturneDbContext db) =>
    [
        .. NocturneDbContext.LegacyIdKeyedEntities
            .Select(type => db.Model.FindEntityType(type)!)
            .DistinctBy(entity => entity.GetTableName())
            .Select(entity => new Table(
                entity.ClrType,
                entity.GetTableName()!,
                entity.FindProperty(nameof(ILegacyIdentified.LegacyId))!.GetColumnName(),
                entity.FindProperty(nameof(ISystemCreated.SysCreatedAt))!.GetColumnName(),
                entity.ClrType == typeof(StateSpanEntity)
                    ? LegacyIdCase.UuidShapedPatternAfter(PumpSuspensionSpanKeys.TreatmentPrefix)
                    : LegacyIdCase.UuidShapedPattern))
            .OrderBy(t => t.Name, StringComparer.Ordinal),
    ];

    private async Task<LegacyIdCaseBackfillStep> LowerRowsAsync(
        NocturneDbContext db, LegacyIdCaseBackfillPosition position, Table table, CancellationToken ct)
    {
        var (_, name, column, arrival, pattern) = table;
        var tenant = db.TenantId;
        var through = await db.Database.SqlQueryRaw<KeysetRow>(
                "SELECT sys_updated_at AS \"At\", id AS \"Id\" FROM (SELECT sys_updated_at, id FROM " + name
                + " WHERE tenant_id = {0} AND " + TenantHistoryKeyset.After(1, 2) + " ORDER BY " + TenantHistoryKeyset.Order
                + " LIMIT {3}) w ORDER BY sys_updated_at DESC, id DESC LIMIT 1",
                tenant, position.At, position.After, rowsPerStep)
            .SingleOrDefaultAsync(ct);
        if (through is null)
            return new LegacyIdCaseBackfillStep(LegacyIdCaseBackfillPosition.Start with { Table = position.Table + 1 }, 0, 0, 0);

        var window = " tenant_id = {0} AND " + TenantHistoryKeyset.After(1, 2) + " AND " + TenantHistoryKeyset.Through(3, 4)
            + " AND " + column + " ~ {5} AND " + column + " <> lower(" + column + ")";
        object[] arguments = [tenant, position.At, position.After, through.At, through.Id, pattern];
        var (retired, lowered) = await db.ExecuteInTransactionAsync(
            async token =>
            {
                var losers = await db.Database.SqlQueryRaw<Guid>(
                        LiveRows.Expand(
                            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                            "WITH page AS (SELECT " + column + " AS legacy_id FROM " + name + " WHERE" + window + ") "
                            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                            + "SELECT id AS \"Value\" FROM ("
                            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                            + "SELECT r.id, row_number() OVER (PARTITION BY lower(r." + column + ") ORDER BY r." + arrival + ", r.id) AS rank "
                            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                            + "FROM " + name + " r WHERE LIVE_ROWS(r) AND r." + column
                            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                            + " IN (SELECT legacy_id FROM page UNION SELECT lower(legacy_id) FROM page)) ranked WHERE ranked.rank > 1",
                            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                            "{0}",
                            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                            "r"),
                        arguments)
                    .ToListAsync(token);
                var retiredRows = losers.Count == 0
                    ? 0
                    : await (Task<int>)RetireMethod.MakeGenericMethod(table.Entity).Invoke(null, [db, losers, token])!;
                return (retiredRows, await db.Database.ExecuteSqlRawAsync(
                    "UPDATE " + name + " SET " + column + " = lower(" + column + ") WHERE" + window, arguments, token));
            },
            ct: ct);
        return new LegacyIdCaseBackfillStep(position with { At = through.At, After = through.Id }, lowered, retired, 0);
    }

    private static Task<int> RetireAsync<TEntity>(NocturneDbContext db, List<Guid> ids, CancellationToken ct)
        where TEntity : class, ILegacyIdentified =>
        db.AuditedSoftDeleteAsync(db.Set<TEntity>().Where(e => ids.Contains(e.Id)), auditContext: null, RetiredScope, ct: ct);

    private async Task<LegacyIdCaseBackfillStep> LowerBlocksAsync(
        NocturneDbContext db, LegacyIdCaseBackfillPosition position, CancellationToken ct)
    {
        var tenant = db.TenantId;
        var groups = await db.Database.SqlQueryRaw<BlockGroup>(
                "SELECT DISTINCT record_table AS \"RecordTable\", lower(key) AS \"Key\" FROM recreation_blocks "
                + "WHERE tenant_id = {0} AND key_kind = {1} AND key ~ {2} AND key <> lower(key) LIMIT {3}",
                tenant, RecreationBlockKind.LegacyId, LegacyIdCase.UuidShapedPattern, rowsPerStep)
            .ToListAsync(ct);
        if (groups.Count == 0)
            return new LegacyIdCaseBackfillStep(null, 0, 0, 0);

        object[] arguments =
        [
            tenant, RecreationBlockKind.LegacyId, groups.Select(g => g.RecordTable).ToArray(), groups.Select(g => g.Key).ToArray(),
        ];
        const string inGroups = " tenant_id = {0} AND key_kind = {1} AND (record_table, lower(key)) IN (SELECT * FROM unnest({2}::text[], {3}::text[]))";
        var (merged, lowered) = await db.ExecuteInTransactionAsync(
            async token =>
            {
                await db.PlanForEachArrayAsync(groups.Count, token);
                return (
                    await db.Database.ExecuteSqlRawAsync(
                        "DELETE FROM recreation_blocks b USING ("
                        + "SELECT record_table, key, row_number() OVER (PARTITION BY record_table, lower(key) "
                        + "ORDER BY deleted_at, key) AS rank FROM recreation_blocks WHERE" + inGroups + ") ranked "
                        + "WHERE b.tenant_id = {0} AND b.key_kind = {1} AND b.record_table = ranked.record_table AND b.key = ranked.key AND ranked.rank > 1",
                        arguments, token),
                    await db.Database.ExecuteSqlRawAsync(
                        "UPDATE recreation_blocks SET key = lower(key) WHERE key <> lower(key) AND" + inGroups,
                        arguments, token));
            },
            ct: ct);
        return new LegacyIdCaseBackfillStep(position, lowered, 0, merged);
    }

    private sealed record KeysetRow(DateTime At, Guid Id);

    private sealed record BlockGroup(string RecordTable, string Key);
}
