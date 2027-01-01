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
/// name order, then over the <c>recreation_blocks</c> of <see cref="RecreationBlockKind.LegacyId"/>. A
/// <see cref="LegacyIdCaseScope"/> walks the profile tables or all the others, so a pass over the profile tables
/// runs alone on an instance that finished the others. A position's table is an index into that one list for both
/// scopes, which steps over the tables of the other scope, so a cursor saved before the scopes existed resumes at the
/// table it was saved in. A table the walk steps to starts at its first row: a saved keyset belongs to the table it was saved in.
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
/// stamped for v3 history, and its duplicate group moved onto a live copy. Each such delete writes its
/// one summary row, as every system soft delete does.
/// </para>
/// <para>
/// A profile table's key is <c>"{documentId}:{store}"</c>, and only its document id is lower-cased. Two live
/// documents of one id in two cases are decided whole: the one with the row written newest stays, and every live row
/// of the other, in all five tables, is soft-deleted as above, so no document is ever made of rows of two.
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
    public async Task<LegacyIdCaseBackfillStep> RunAsync(
        LegacyIdCaseScope scope, TableWalkPosition position, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var tables = Tables(db);
        var table = FirstTableOf(tables, position.Table, scope);

        // Stryker disable once Conditional,Equality : the walk of a table is the Postgres SQL, which only the integration tests of the job run
        return table < tables.Count
            // Stryker disable once Statement : the walk of a table is the Postgres SQL, which only the integration tests of the job run
            ? await LowerRowsAsync(db, ResumeAt(position, table), tables[table], ct)
            // Stryker disable once Statement : the walk of the blocks is the Postgres SQL, which only the integration tests of the job run
            : await LowerBlocksAsync(db, scope, position with { Table = tables.Count }, ct);
    }

    /// <summary>
    /// <paramref name="position"/> as the walk of <paramref name="table"/> takes it: the keyset a position saved belongs to
    /// the table it names, so any other table starts at its first row. A position that names no row is a time, which holds
    /// for each table.
    /// </summary>
    internal static TableWalkPosition ResumeAt(TableWalkPosition position, int table) =>
        table == position.Table || position.After == Guid.Empty ? position with { Table = table } : TableWalkPosition.Start with { Table = table };

    /// <summary>
    /// The index, from <paramref name="from"/> on, of the first of <paramref name="tables"/> that <paramref name="scope"/>
    /// walks, or the count when none is left. A position indexes the one list for both scopes, so a cursor a run saved
    /// before the scopes existed resumes at the table it was saved in.
    /// </summary>
    internal static int FirstTableOf(IReadOnlyList<Table> tables, int from, LegacyIdCaseScope scope)
    {
        var table = from;
        while (table < tables.Count && tables[table].Documents != (scope == LegacyIdCaseScope.ProfileDocuments))
            table++;

        return table;
    }

    /// <summary>
    /// One table the backfill lower-cases: its legacy id column, its arrival column, and the keys it lower-cases.
    /// A <paramref name="Documents"/> table keys its rows <c>"{documentId}:{store}"</c>.
    /// </summary>
    internal sealed record Table(Type Entity, string Name, string Column, string Arrival, string Pattern, bool Documents);

    internal static List<Table> Tables(NocturneDbContext db, LegacyIdCaseScope scope) =>
        [.. Tables(db).Where(t => t.Documents == (scope == LegacyIdCaseScope.ProfileDocuments))];

    /// <summary>The <c>lower</c> of <paramref name="table"/>'s column the backfill writes, which keeps a document key's store name.</summary>
    internal static string LoweredIn(Table table) =>
        table.Documents ? DocumentKeyLowered(table.Column) : "lower(" + table.Column + ")";

    /// <summary><see cref="LegacyIdCase.StoredDocumentKey"/> as SQL over <paramref name="column"/>.</summary>
    // Stryker disable once String : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
    internal static string DocumentKeyLowered(string column) =>
        "(lower(split_part(" + column + ", ':', 1)) || substr(" + column + ", length(split_part(" + column + ", ':', 1)) + 1))";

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
                    ? LegacyIdCase.UuidShapedPatternAfter(PumpSuspensionSpanKeys.DeviceEventPrefix)
                    : LegacyKeyCase.IsProfileTable(entity.ClrType)
                        ? LegacyIdCase.DocumentKeyPattern
                        : LegacyIdCase.UuidShapedPattern,
                LegacyKeyCase.IsProfileTable(entity.ClrType)))
            .OrderBy(t => t.Name, StringComparer.Ordinal),
    ];

    private async Task<LegacyIdCaseBackfillStep> LowerRowsAsync(
        NocturneDbContext db, TableWalkPosition position, Table table, CancellationToken ct)
    {
        var (_, name, column, arrival, pattern, documents) = table;
        var tenant = db.TenantId;
        var through = await db.Database.SqlQueryRaw<KeysetRow>(
                "SELECT sys_updated_at AS \"At\", id AS \"Id\" FROM (SELECT sys_updated_at, id FROM " + name
                + " WHERE tenant_id = {0} AND " + TenantHistoryKeyset.After(1, 2) + " ORDER BY " + TenantHistoryKeyset.Order
                + " LIMIT {3}) w ORDER BY sys_updated_at DESC, id DESC LIMIT 1",
                tenant, position.At, position.After, rowsPerStep)
            .SingleOrDefaultAsync(ct);
        if (through is null)
            return new LegacyIdCaseBackfillStep(TableWalkPosition.Start with { Table = position.Table + 1 }, 0, 0, 0);

        // Stryker disable once String : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
        var window = " tenant_id = {0} AND " + TenantHistoryKeyset.After(1, 2) + " AND " + TenantHistoryKeyset.Through(3, 4)
            // Stryker disable once String : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
            + " AND " + column + " ~ {5} AND " + column + " <> " + LoweredIn(table);
        object[] arguments = [tenant, position.At, position.After, through.At, through.Id, pattern];
        var (retired, lowered) = await db.ExecuteInTransactionAsync(
            async token =>
            {
                // Stryker disable once Boolean,Conditional,Block : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
                if (documents)
                {
                    var ids = await db.Database.SqlQueryRaw<string>(
                            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                            "SELECT DISTINCT split_part(" + column + ", ':', 1) AS \"Value\" FROM " + name + " WHERE" + window, arguments)
                        .ToListAsync(token);
                    // Stryker disable once Statement : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
                    await db.PlanForEachArrayAsync(ids.Count, token);
                    object[] withIds = [.. arguments, ids.ToArray()];
                    return (await RetireLosingDocumentsAsync(db, withIds, token), await LowerDocumentsAsync(db, withIds, token));
                }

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

    /// <summary>
    /// Lower-cases the keys of every row, live or deleted and in all five profile tables, of the documents
    /// <c>{6}</c> names. A document is lower-cased whole, in the transaction that decided it against the other
    /// spellings of its id: lower-cased a table at a time, its two spellings would read as the two documents they are not.
    /// </summary>
    // Stryker disable once Block : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
    private static async Task<int> LowerDocumentsAsync(NocturneDbContext db, object[] arguments, CancellationToken ct)
    {
        var lowered = 0;
        // Stryker disable once Block : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
        foreach (var table in Tables(db, LegacyIdCaseScope.ProfileDocuments))
        {
            // Stryker disable once Assignment : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
            lowered += await db.Database.ExecuteSqlRawAsync(
                // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                "UPDATE " + table.Name + " SET " + table.Column + " = " + LoweredIn(table) + " WHERE tenant_id = {0} AND "
                // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                + table.Column + " ~ {5} AND " + table.Column + " <> " + LoweredIn(table)
                // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                + " AND split_part(" + table.Column + ", ':', 1) = ANY({6})",
                arguments, ct);
        }

        return lowered;
    }

    /// <summary>
    /// Soft-deletes every live row, in all five profile tables, of the documents that lose to another document of the
    /// same id in another case, among the documents <c>{6}</c> names. A document is as new as its newest live row
    /// (<c>sys_updated_at</c>, then id), and the newest stays.
    /// </summary>
    // Stryker disable once Block : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
    private async Task<int> RetireLosingDocumentsAsync(NocturneDbContext db, object[] arguments, CancellationToken ct)
    {
        var profileTables = Tables(db, LegacyIdCaseScope.ProfileDocuments);
        // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
        var live = string.Join(" UNION ALL ", profileTables.Select(t =>
            "SELECT split_part(r." + t.Column + ", ':', 1) AS doc, r.sys_updated_at AS written, r.id FROM " + t.Name
            + " r WHERE LIVE_ROWS(r) AND split_part(r." + t.Column + ", ':', 1) IN (SELECT doc FROM forms)"));
        // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
        var newest = "WITH page AS (SELECT unnest({6}::text[]) AS doc), "
            + "forms AS (SELECT doc FROM page UNION SELECT lower(doc) FROM page), live AS (" + live + "), "
            + "newest AS (SELECT DISTINCT ON (lower(doc)) lower(doc) AS stored, doc FROM live ORDER BY lower(doc), written DESC, id DESC) ";
        var retired = 0;
        // Stryker disable once Block : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
        foreach (var table in profileTables)
        {
            var losers = await db.Database.SqlQueryRaw<Guid>(
                    LiveRows.Expand(
                        // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                        newest + "SELECT r.id AS \"Value\" FROM " + table.Name + " r JOIN newest n ON n.stored = lower(split_part(r." + table.Column
                        // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                        + ", ':', 1)) WHERE LIVE_ROWS(r) AND split_part(r." + table.Column + ", ':', 1) IN (SELECT doc FROM forms) "
                        // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                        + "AND split_part(r." + table.Column + ", ':', 1) <> n.doc",
                        // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                        "{0}",
                        // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                        "r"),
                    arguments)
                .ToListAsync(ct);
            // Stryker disable once Equality,Boolean,Conditional : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
            if (losers.Count > 0)
                // Stryker disable once Assignment : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
                retired += await (Task<int>)RetireMethod.MakeGenericMethod(table.Entity).Invoke(null, [db, losers, ct])!;
        }

        return retired;
    }

    private static Task<int> RetireAsync<TEntity>(NocturneDbContext db, List<Guid> ids, CancellationToken ct)
        where TEntity : class, ILegacyIdentified =>
        db.AuditedSoftDeleteAsync(db.Set<TEntity>().Where(e => ids.Contains(e.Id)), auditContext: null, RetiredScope, ct: ct);

    private async Task<LegacyIdCaseBackfillStep> LowerBlocksAsync(
        NocturneDbContext db, LegacyIdCaseScope scope, TableWalkPosition position, CancellationToken ct)
    {
        var tenant = db.TenantId;
        // Stryker disable once Equality : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
        var documents = scope == LegacyIdCaseScope.ProfileDocuments;
        // Stryker disable once Conditional,String : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
        var lowered = documents ? DocumentKeyLowered("key") : "lower(key)";
        var profileTables = Tables(db, LegacyIdCaseScope.ProfileDocuments).Select(t => t.Name).ToArray();
        // Stryker disable once Conditional,String : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
        var inScope = documents ? "record_table = ANY({4})" : "NOT (record_table = ANY({4}))";
        // Stryker disable once Conditional,String : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
        var groups = await db.Database.SqlQueryRaw<BlockGroup>(
                // Stryker disable once String : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
                "SELECT DISTINCT record_table AS \"RecordTable\", " + lowered + " AS \"Key\" FROM recreation_blocks "
                // Stryker disable once String : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
                + "WHERE tenant_id = {0} AND key_kind = {1} AND key ~ {2} AND key <> " + lowered + " AND " + inScope + " LIMIT {3}",
                tenant, RecreationBlockKind.LegacyId, documents ? LegacyIdCase.DocumentKeyPattern : LegacyIdCase.UuidShapedPattern,
                rowsPerStep, profileTables)
            .ToListAsync(ct);
        if (groups.Count == 0)
            return new LegacyIdCaseBackfillStep(null, 0, 0, 0);

        object[] arguments =
        [
            tenant, RecreationBlockKind.LegacyId, groups.Select(g => g.RecordTable).ToArray(), groups.Select(g => g.Key).ToArray(),
        ];
        // Stryker disable once String : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
        var inGroups = " tenant_id = {0} AND key_kind = {1} AND (record_table, " + lowered + ") IN (SELECT * FROM unnest({2}::text[], {3}::text[]))";
        var (merged, changed) = await db.ExecuteInTransactionAsync(
            async token =>
            {
                await db.PlanForEachArrayAsync(groups.Count, token);
                return (
                    await db.Database.ExecuteSqlRawAsync(
                        // Stryker disable once String : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
                        "DELETE FROM recreation_blocks b USING ("
                        // Stryker disable once String : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
                        + "SELECT record_table, key, row_number() OVER (PARTITION BY record_table, " + lowered + " "
                        // Stryker disable once String : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
                        + "ORDER BY deleted_at, key) AS rank FROM recreation_blocks WHERE" + inGroups + ") ranked "
                        // Stryker disable once String : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
                        + "WHERE b.tenant_id = {0} AND b.key_kind = {1} AND b.record_table = ranked.record_table AND b.key = ranked.key AND ranked.rank > 1",
                        arguments, token),
                    await db.Database.ExecuteSqlRawAsync(
                        // Stryker disable once String : the profile pass and its SQL are exercised only by the Postgres integration tests, which Stryker.NET does not run
                        "UPDATE recreation_blocks SET key = " + lowered + " WHERE key <> " + lowered + " AND" + inGroups,
                        arguments, token));
            },
            ct: ct);
        return new LegacyIdCaseBackfillStep(position, changed, 0, merged);
    }

    private sealed record KeysetRow(DateTime At, Guid Id);

    private sealed record BlockGroup(string RecordTable, string Key);
}
