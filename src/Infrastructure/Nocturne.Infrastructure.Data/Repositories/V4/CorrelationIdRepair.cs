using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// <see cref="ICorrelationIdRepair"/> over the snapshot, treatment-derived and entry-derived tables, one
/// context of the scope's reader per page. The profile tables are not in it: a profile's rows share
/// <c>{profileId}:{storeName}</c> across legacy ids by design.
/// </summary>
/// <remarks>
/// A correlation id is shared when its rows, in all the tables together, hold more than one legacy id.
/// Rows without a legacy id cannot be told apart and keep their id. The sensor state reports carry no
/// legacy id and follow the extras row of their batch.
/// </remarks>
public sealed class CorrelationIdRepair(INocturneDbContextFactory contexts) : ICorrelationIdRepair
{
    private const int BatchesPerPage = 50;

    private static readonly Type[] Snapshots =
    [
        typeof(ApsSnapshotEntity), typeof(PumpSnapshotEntity), typeof(UploaderSnapshotEntity),
    ];

    private static readonly Type[] Keyed =
    [
        .. Snapshots,
        typeof(SensorGlucoseEntity), typeof(MeterGlucoseEntity), typeof(CalibrationEntity),
        typeof(BolusEntity), typeof(CarbIntakeEntity), typeof(BolusCalculationEntity),
        typeof(DeviceEventEntity), typeof(BGCheckEntity), typeof(NoteEntity), typeof(TempBasalEntity),
        typeof(ProfileActivationEntity),
    ];

    private const string ExtrasTable = "device_status_extras";

    private const string SensorStateTable = "sensor_state_reports";

    /// <inheritdoc />
    public async Task<CorrelationIdRepairResult> RepairAsync(CancellationToken ct = default)
    {
        Guid[] shared;
        await using (var db = await contexts.CreateAsync(ct))
        {
            var tenantId = db.TenantId;
            var sharedSql = $$"""
                SELECT correlation_id AS "Value" FROM ({{Union(db, Keyed, "correlation_id, legacy_id", "TRUE")}}) u
                GROUP BY correlation_id HAVING min(legacy_id) <> max(legacy_id)
                """;
            shared = await db.Database.SqlQueryRaw<Guid>(sharedSql, tenantId).ToArrayAsync(ct);
        }

        var total = new CorrelationIdRepairResult(0, 0, 0, 0, 0);
        foreach (var page in shared.Chunk(BatchesPerPage))
        {
            await using var db = await contexts.CreateAsync(ct);
            total += await db.ExecuteInTransactionAsync(token => RepairPageAsync(db, page, token), ct: ct);
        }

        return total;
    }

    private static async Task<CorrelationIdRepairResult> RepairPageAsync(
        NocturneDbContext db, Guid[] batches, CancellationToken ct)
    {
        var tenantId = db.TenantId;
        var pairsSql = $$"""
            SELECT DISTINCT correlation_id AS "CorrelationId", legacy_id AS "LegacyId"
            FROM ({{Union(db, Keyed, "correlation_id, legacy_id", "correlation_id = ANY({1})")}}) u
            """;
        var pairs = await db.Database.SqlQueryRaw<Pair>(pairsSql, tenantId, batches).ToListAsync(ct);
        var ownersSql = $$"""
            SELECT e.id AS "ExtrasId", e.correlation_id AS "CorrelationId", o.legacy_id AS "LegacyId"
            FROM {{ExtrasTable}} e
            LEFT JOIN ({{Union(db, Snapshots, "correlation_id, \"timestamp\", legacy_id", "correlation_id = ANY({1})", "UNION")}}) o
              ON o.correlation_id = e.correlation_id AND o."timestamp" = e."timestamp"
            WHERE e.tenant_id = {0} AND e.correlation_id = ANY({1})
            """;
        var owners = await db.Database.SqlQueryRaw<ExtrasOwner>(ownersSql, tenantId, batches).ToListAsync(ct);

        await db.PlanForEachArrayAsync(Math.Max(batches.Length, pairs.Count), ct);

        var minted = pairs.ToDictionary(p => (p.CorrelationId, p.LegacyId), _ => Guid.CreateVersion7());
        Guid[] olds = [.. minted.Keys.Select(k => k.CorrelationId)];
        string[] legacyIds = [.. minted.Keys.Select(k => k.LegacyId)];
        Guid[] news = [.. minted.Values];
        foreach (var type in Keyed)
        {
            var table = TableOf(db, type);
            var update = $$"""
                UPDATE {{table}} x SET correlation_id = m.new_id
                FROM unnest({1}::uuid[], {2}::text[], {3}::uuid[]) AS m(old_id, legacy_id, new_id)
                WHERE x.tenant_id = {0} AND x.correlation_id = m.old_id AND x.legacy_id = m.legacy_id
                """;
            await db.Database.ExecuteSqlRawAsync(update, [tenantId, olds, legacyIds, news], ct);
        }

        var moves = new List<(Guid ExtrasId, Guid NewId)>();
        var withoutOwner = 0;
        var withSeveralOwners = 0;
        foreach (var extras in owners.GroupBy(o => o.ExtrasId))
        {
            var legacy = extras.Where(o => o.LegacyId is not null).Select(o => o.LegacyId!).Distinct().ToList();
            if (legacy.Count == 0)
                withoutOwner++;
            else if (legacy.Count > 1)
                withSeveralOwners++;
            else if (minted.TryGetValue((extras.First().CorrelationId, legacy[0]), out var moved))
                moves.Add((extras.Key, moved));
        }

        if (moves.Count > 0)
        {
            Guid[] extrasIds = [.. moves.Select(m => m.ExtrasId)];
            Guid[] extrasNews = [.. moves.Select(m => m.NewId)];
            var sensorStates = $$"""
                UPDATE {{SensorStateTable}} s SET correlation_id = m.new_id
                FROM unnest({1}::uuid[], {2}::uuid[]) AS m(id, new_id)
                JOIN {{ExtrasTable}} e ON e.id = m.id
                WHERE s.tenant_id = {0} AND s.correlation_id = e.correlation_id AND s."timestamp" = e."timestamp"
                """;
            var extrasUpdate = $$"""
                UPDATE {{ExtrasTable}} e SET correlation_id = m.new_id
                FROM unnest({1}::uuid[], {2}::uuid[]) AS m(id, new_id)
                WHERE e.tenant_id = {0} AND e.id = m.id
                """;
            await db.Database.ExecuteSqlRawAsync(sensorStates, [tenantId, extrasIds, extrasNews], ct);
            await db.Database.ExecuteSqlRawAsync(extrasUpdate, [tenantId, extrasIds, extrasNews], ct);
        }

        return new CorrelationIdRepairResult(batches.Length, minted.Count, moves.Count, withoutOwner, withSeveralOwners);
    }

    private static string TableOf(NocturneDbContext db, Type entity) =>
        SqlIdentifier.Require(db.Model.FindEntityType(entity)!.GetTableName()!, nameof(entity));

    private static string Union(NocturneDbContext db, Type[] entities, string columns, string where, string union = "UNION ALL") =>
        string.Join($"\n{union}\n", entities.Select(type =>
            $"SELECT {columns} FROM {TableOf(db, type)} WHERE tenant_id = {{0}} AND correlation_id IS NOT NULL AND legacy_id IS NOT NULL AND {where}"));

    private sealed record Pair(Guid CorrelationId, string LegacyId);

    private sealed record ExtrasOwner(Guid ExtrasId, Guid CorrelationId, string? LegacyId);
}
