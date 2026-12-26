using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// <see cref="IWireHashBackfill"/> over <see cref="NocturneDbContext.WireHashedEntities"/>, in table name order, along
/// <see cref="TenantHistoryKeyset"/>, live and deleted rows alike.
/// </summary>
/// <remarks>
/// It writes the hash columns alone: no <c>sys_updated_at</c>, audit row or change event, since what a row serves does
/// not change. The ids are hashed here rather than in SQL, so <see cref="MongoObjectId.HashOf"/> is the one rule of
/// what is hashed. A row that got another legacy id since it was read is left to the write that gave it. A hash an older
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

    /// <inheritdoc />
    public async Task<WireHashBackfillStep> RunAsync(WireHashBackfillPosition position, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var tables = Tables(db);
        if (position.Table >= tables.Count)
            return new WireHashBackfillStep(null, 0);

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
