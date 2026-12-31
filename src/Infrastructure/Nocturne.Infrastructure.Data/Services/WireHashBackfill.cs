using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// <see cref="IWireHashBackfill"/> over <see cref="NocturneDbContext.WireHashedEntities"/>, in table name order, along
/// <see cref="TenantHistoryKeyset"/>, live and deleted rows alike.
/// </summary>
/// <remarks>
/// It writes the hash columns alone: no <c>sys_updated_at</c>, audit row or change event, since what a row serves does
/// not change. The ids are hashed here rather than in SQL, so <see cref="MongoObjectId.HashOf"/> is the one rule of
/// what is hashed. The blocks erased treatments left are named last. A row that got another legacy id since it was read is left to the write that gave it. A hash an older
/// version left behind when it changed the id is corrected too.
/// </remarks>
public sealed class WireHashBackfill : IWireHashBackfill
{
    internal const int DefaultRowsPerStep = 5_000;

    private readonly INocturneDbContextFactory contexts;

    private readonly int rowsPerStep;

    public WireHashBackfill(INocturneDbContextFactory contexts)
        : this(contexts, DefaultRowsPerStep)
    {
    }

    internal WireHashBackfill(INocturneDbContextFactory contexts, int rowsPerStep)
    {
        this.contexts = contexts;
        this.rowsPerStep = rowsPerStep;
    }

    /// <summary>
    /// Whether each row of <paramref name="db"/>'s tenant has its hash, but for those an older version wrote behind the
    /// first walk during an update, which the second walk reaches a day later.
    /// </summary>
    internal static Task<bool> HasWalkedAsync(NocturneDbContext db, CancellationToken ct) =>
        JobLedgerRepository.HasReachedAsync(db, IWireHashBackfill.JobName, cursor => cursor.Page < 0, ct);

    /// <inheritdoc />
    public async Task<WireHashBackfillStep> RunAsync(WireHashBackfillPosition position, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var tables = Tables(db);
        if (position.Table >= tables.Count)
            return new WireHashBackfillStep(null, await NameBlocksAsync(db, tables, ct));

        var (_, name, key) = tables[position.Table];
        var rows = await db.Database.SqlQueryRaw<KeyedRow>(
                "SELECT id AS \"Id\", sys_updated_at AS \"At\", " + key + " AS \"LegacyId\" FROM " + name
                + " WHERE tenant_id = {0} AND " + TenantHistoryKeyset.After(1, 2) + " ORDER BY " + TenantHistoryKeyset.Order + " LIMIT {3}",
                db.TenantId, position.At, position.After, rowsPerStep)
            .ToListAsync(ct);
        if (rows.Count == 0)
            return new WireHashBackfillStep(WireHashBackfillPosition.Start with { Table = position.Table + 1 }, 0);

        var hashed = await WriteAsync(nameof(IWireHashedKey.LegacyIdHash), MongoObjectId.HashOf);
        if (tables[position.Table].Entity == typeof(CarbIntakeEntity))
            hashed += await WriteAsync(nameof(CarbIntakeEntity.SplitCarbsHash), PreBolusSplit.WriteBackCarbsHash);
        var last = rows[^1];
        return new WireHashBackfillStep(position with { At = last.At, After = last.Id }, hashed);

        async Task<int> WriteAsync(string property, Func<string?, string?> hashOf)
        {
            var hashes = rows.Where(r => r.LegacyId is not null).Select(r => (r.Id, r.LegacyId, Hash: hashOf(r.LegacyId))).ToList();
            if (hashes.Count == 0)
                return 0;

            var column = db.Model.FindEntityType(tables[position.Table].Entity)!.FindProperty(property)!.GetColumnName();
            return await db.ExecuteInTransactionAsync(
                async token =>
                {
                    await db.PlanForEachArrayAsync(hashes.Count, token);
                    return await db.Database.ExecuteSqlRawAsync(
                        "UPDATE " + name + " t SET " + column + " = v.hash "
                        + "FROM unnest({1}::uuid[], {2}::text[], {3}::text[]) AS v(id, legacy_id, hash) "
                        + "WHERE t.tenant_id = {0} AND t.id = v.id AND t." + key + " = v.legacy_id AND t." + column + " IS DISTINCT FROM v.hash",
                        [db.TenantId, hashes.Select(h => h.Id).ToArray(), hashes.Select(h => h.LegacyId!).ToArray(), hashes.Select(h => h.Hash).ToArray()],
                        token);
                },
                ct: ct);
        }
    }

    /// <summary>
    /// Gives the blocks of treatments erased before a block was kept for each id Nightscout may hold one under
    /// (<see cref="RecreationBlockStore"/>) those ids. They hold no hash and no longer have a row, and only a person's
    /// erasing leaves one, so a tenant has few enough to read at once.
    /// </summary>
    private static async Task<int> NameBlocksAsync(NocturneDbContext db, List<Table> tables, CancellationToken ct)
    {
        string[] names = [.. tables.Select(t => t.Name)];
        var carbs = tables.Single(t => t.Entity == typeof(CarbIntakeEntity)).Name;
        var blocks = await db.RecreationBlocks.AsNoTracking()
            .Where(b => names.Contains(b.RecordTable) && (b.KeyKind == RecreationBlockKind.LegacyId || b.KeyKind == RecreationBlockKind.Id))
            .ToListAsync(ct);
        var held = blocks.Where(b => b.KeyKind == RecreationBlockKind.LegacyId).Select(b => (b.RecordTable, b.Key)).ToHashSet();
        // What another block gives is no id of a record itself, and has no names of its own.
        var derived = blocks.SelectMany(b => NamesOf(b).Where(name => b.KeyKind == RecreationBlockKind.Id || name != b.Key).Select(name => (b.RecordTable, Key: name))).ToHashSet();
        List<RecreationBlockEntity> missing =
        [
            .. blocks
                .Where(b => b.KeyKind == RecreationBlockKind.Id || !derived.Contains((b.RecordTable, b.Key)))
                .SelectMany(b => NamesOf(b).Where(name => !held.Contains((b.RecordTable, name))).Select(name => new RecreationBlockEntity
                {
                    TenantId = b.TenantId,
                    RecordTable = b.RecordTable,
                    KeyKind = RecreationBlockKind.LegacyId,
                    Key = name,
                    DataSource = b.DataSource,
                    Device = b.Device,
                    WriterGrantId = b.WriterGrantId,
                    DeletedAt = b.DeletedAt,
                }))
                .DistinctBy(b => (b.RecordTable, b.Key)),
        ];
        if (missing.Count == 0)
            return 0;

        db.RecreationBlocks.AddRange(missing);
        return await db.SaveChangesAsync(ct);

        IEnumerable<string> NamesOf(RecreationBlockEntity block)
        {
            if (block.KeyKind == RecreationBlockKind.Id)
                yield return block.Key;
            yield return MongoObjectId.Coerce(block.Key)!;
            if (block.KeyKind == RecreationBlockKind.LegacyId && block.RecordTable == carbs)
                yield return PreBolusSplit.WriteBackCarbsHash(block.Key)!;
        }
    }

    internal sealed record Table(Type Entity, string Name, string Key);

    internal static List<Table> Tables(NocturneDbContext db) =>
    [
        .. NocturneDbContext.WireHashedEntities
            .Select(type => db.Model.FindEntityType(type)!)
            .Select(entity => new Table(
                entity.ClrType, entity.GetTableName()!, entity.FindProperty(nameof(ILegacyIdentified.LegacyId))!.GetColumnName()))
            .OrderBy(t => t.Name, StringComparer.Ordinal),
    ];

    private sealed record KeyedRow(Guid Id, DateTime At, string? LegacyId);
}
