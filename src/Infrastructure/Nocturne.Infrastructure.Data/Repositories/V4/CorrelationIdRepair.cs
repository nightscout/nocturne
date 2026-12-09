using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// <see cref="ICorrelationIdRepair"/> over the snapshot, treatment-derived and entry-derived tables, one
/// context of the scope's reader per statement. The profile tables are not in it: a profile's rows share
/// <c>{profileId}:{storeName}</c> across legacy ids by design.
/// </summary>
/// <remarks>
/// <para>
/// A correlation id is shared when its rows, in all the tables together, hold more than one legacy id, and
/// it is batch damage when no row under it is <see cref="ConnectorWrittenRows"/>: a connector links the halves
/// of one meal under one id on purpose. Rows without a legacy id cannot be told apart and keep their id. The
/// sensor state reports carry no legacy id and follow the extras row of their batch.
/// </para>
/// <para>
/// Every read walks one table by <c>(sys_updated_at, id)</c> under <c>ix_&lt;table&gt;_tenant_history</c>,
/// <see cref="DefaultRowsPerRead"/> rows a statement. A first walk finds the shared ids and a second collects their
/// rows, so no statement reads a tenant's history at once. Each repair covers whole batches, in one
/// transaction, and updates rows by primary key: the rows of a batch in different tables get the same new id
/// or none do. Memory is about 40 bytes for each distinct correlation id of the tenant, and the rows of the
/// shared ones.
/// </para>
/// </remarks>
public sealed class CorrelationIdRepair : ICorrelationIdRepair
{
    private const int DefaultRowsPerRead = 20_000;

    private const int DefaultRowsPerRepair = 5_000;

    private readonly INocturneDbContextFactory contexts;

    private readonly int rowsPerRead;

    private readonly int rowsPerRepair;

    public CorrelationIdRepair(INocturneDbContextFactory contexts)
        : this(contexts, DefaultRowsPerRead, DefaultRowsPerRepair)
    {
    }

    internal CorrelationIdRepair(INocturneDbContextFactory contexts, int rowsPerRead, int rowsPerRepair)
    {
        this.contexts = contexts;
        this.rowsPerRead = rowsPerRead;
        this.rowsPerRepair = rowsPerRepair;
    }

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
        string[] tables;
        await using (var db = await contexts.CreateAsync(ct))
            tables = [.. Keyed.Select(type => TableOf(db, type))];

        var batches = await FindBatchesAsync(tables, ct);
        if (batches.Count == 0)
            return new CorrelationIdRepairResult(0, 0, 0, 0, 0, 0);

        List<StoredRow> rows = [];
        for (var i = 0; i < tables.Length; i++)
        {
            var index = i;
            await ReadAsync(tables[i], index < Snapshots.Length ? "\"timestamp\"" : "sys_updated_at", row =>
            {
                if (batches.Contains(row.CorrelationId))
                    rows.Add(new StoredRow(index, row.Id, row.CorrelationId, row.LegacyId, row.Timestamp));
            }, ct);
        }

        var sensorStates = await ReadSensorStatesAsync(batches, ct);
        var total = new CorrelationIdRepairResult(0, 0, 0, 0, 0, 0);
        foreach (var page in PagesOf(rows))
        {
            await using var db = await contexts.CreateAsync(ct);
            total += await db.ExecuteInTransactionAsync(token => RepairPageAsync(db, tables, page, sensorStates, token), ct: ct);
        }

        return total;
    }

    private async Task<HashSet<Guid>> FindBatchesAsync(string[] tables, CancellationToken ct)
    {
        var seen = new Dictionary<Guid, Seen>();
        foreach (var table in tables)
            await ReadAsync(table, "sys_updated_at", row => Note(seen, row), ct);
        return [.. seen.Where(s => s.Value.IsBatchDamage).Select(s => s.Key)];
    }

    private static void Note(Dictionary<Guid, Seen> seen, PageRow row)
    {
        var hash = HashOf(row.LegacyId);
        ref var entry = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(seen, row.CorrelationId, out var exists);
        entry = exists ? entry.With(hash, row.Connector) : new Seen(hash, row.Connector, false);
    }

    private static ulong HashOf(string legacyId) =>
        BinaryPrimitives.ReadUInt64LittleEndian(SHA1.HashData(Encoding.UTF8.GetBytes(legacyId)));

    /// <summary>Whole batches, in the order read, until a page holds <see cref="DefaultRowsPerRepair"/> rows; a batch larger than that is a page of its own.</summary>
    private IEnumerable<List<StoredRow>> PagesOf(List<StoredRow> rows)
    {
        var page = new List<StoredRow>();
        foreach (var batch in rows.GroupBy(r => r.CorrelationId))
        {
            page.AddRange(batch);
            if (page.Count < rowsPerRepair)
                continue;
            yield return page;
            page = [];
        }

        if (page.Count > 0)
            yield return page;
    }

    /// <summary>
    /// Reads every row of <paramref name="table"/> with both keys, a page at a time. <paramref name="timestamp"/>
    /// is the column read as the row's time: only a snapshot's owns an extras row, and the other tables name theirs apart.
    /// </summary>
    private async Task ReadAsync(string table, string timestamp, Action<PageRow> each, CancellationToken ct)
    {
        var after = (At: DateTime.MinValue.ToUniversalTime(), Id: Guid.Empty);
        while (true)
        {
            await using var db = await contexts.CreateAsync(ct);
            var sql = $$"""
                SELECT id AS "Id", sys_updated_at AS "StampedAt", correlation_id AS "CorrelationId", legacy_id AS "LegacyId",
                       {{timestamp}} AS "Timestamp", {{ConnectorWrittenRows.SqlPredicate()}} AS "Connector"
                FROM {{table}}
                WHERE tenant_id = {0} AND correlation_id IS NOT NULL AND legacy_id IS NOT NULL
                  AND (sys_updated_at, id) > ({1}, {2})
                ORDER BY sys_updated_at, id
                LIMIT {{rowsPerRead}}
                """;
            var page = await db.Database.SqlQueryRaw<PageRow>(sql, db.TenantId, after.At, after.Id).ToListAsync(ct);
            foreach (var row in page)
                each(row);
            if (page.Count < rowsPerRead)
                return;
            after = (page[^1].StampedAt, page[^1].Id);
        }
    }

    private async Task<List<TimedRow>> ReadSensorStatesAsync(HashSet<Guid> batches, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var sql = $$"""
            SELECT id AS "Id", correlation_id AS "CorrelationId", "timestamp" AS "Timestamp"
            FROM {{SensorStateTable}} WHERE tenant_id = {0} AND correlation_id IS NOT NULL
            """;
        return [.. (await db.Database.SqlQueryRaw<TimedRow>(sql, db.TenantId).ToListAsync(ct)).Where(r => batches.Contains(r.CorrelationId))];
    }

    private static async Task<CorrelationIdRepairResult> RepairPageAsync(
        NocturneDbContext db, string[] tables, List<StoredRow> page, List<TimedRow> sensorStates, CancellationToken ct)
    {
        var tenantId = db.TenantId;
        Guid[] olds = [.. page.Select(r => r.CorrelationId).Distinct()];
        await db.PlanForEachArrayAsync(page.Count, ct);

        var extrasSql = $$"""
            SELECT id AS "Id", correlation_id AS "CorrelationId", "timestamp" AS "Timestamp"
            FROM {{ExtrasTable}} WHERE tenant_id = {0} AND correlation_id = ANY({1})
            """;
        var extras = await db.Database.SqlQueryRaw<TimedRow>(extrasSql, tenantId, olds).ToListAsync(ct);

        var minted = page.Select(r => (r.CorrelationId, r.LegacyId)).Distinct().ToDictionary(p => p, _ => Guid.CreateVersion7());
        for (var i = 0; i < tables.Length; i++)
        {
            var inTable = page.Where(r => r.Table == i).ToList();
            if (inTable.Count == 0)
                continue;
            await RewriteAsync(db, tables[i], tenantId,
                [.. inTable.Select(r => r.Id)], [.. inTable.Select(r => r.CorrelationId)],
                [.. inTable.Select(r => minted[(r.CorrelationId, r.LegacyId)])], ct);
        }

        var snapshotOwners = page.Where(r => r.Table < Snapshots.Length).ToLookup(r => (r.CorrelationId, r.Timestamp));
        var moves = new List<(TimedRow Extras, Guid NewId)>();
        var withoutOwner = 0;
        var withSeveralOwners = 0;
        foreach (var row in extras)
        {
            var owners = snapshotOwners[(row.CorrelationId, row.Timestamp)].Select(o => o.LegacyId).Distinct().ToList();
            if (owners.Count == 0)
                withoutOwner++;
            else if (owners.Count > 1)
                withSeveralOwners++;
            else
                moves.Add((row, minted[(row.CorrelationId, owners[0])]));
        }

        var movedReports = new List<(Guid Id, Guid OldId, Guid NewId)>();
        foreach (var (moved, newId) in moves)
            movedReports.AddRange(sensorStates
                .Where(s => s.CorrelationId == moved.CorrelationId && s.Timestamp == moved.Timestamp)
                .Select(s => (s.Id, s.CorrelationId, newId)));

        if (movedReports.Count > 0)
            await RewriteAsync(db, SensorStateTable, tenantId,
                [.. movedReports.Select(r => r.Id)], [.. movedReports.Select(r => r.OldId)], [.. movedReports.Select(r => r.NewId)], ct);
        if (moves.Count > 0)
            await RewriteAsync(db, ExtrasTable, tenantId,
                [.. moves.Select(m => m.Extras.Id)], [.. moves.Select(m => m.Extras.CorrelationId)], [.. moves.Select(m => m.NewId)], ct);

        return new CorrelationIdRepairResult(
            olds.Length, minted.Count, moves.Count, withoutOwner, withSeveralOwners, movedReports.Count);
    }

    private static async Task RewriteAsync(
        NocturneDbContext db, string table, Guid tenantId, Guid[] ids, Guid[] olds, Guid[] news, CancellationToken ct)
    {
        var sql = $$"""
            UPDATE {{table}} x SET correlation_id = m.new_id
            FROM unnest({1}::uuid[], {2}::uuid[], {3}::uuid[]) AS m(id, old_id, new_id)
            WHERE x.tenant_id = {0} AND x.id = m.id AND x.correlation_id = m.old_id
            """;
        await db.Database.ExecuteSqlRawAsync(sql, [tenantId, ids, olds, news], ct);
    }

    private static string TableOf(NocturneDbContext db, Type entity) =>
        SqlIdentifier.Require(db.Model.FindEntityType(entity)!.GetTableName()!, nameof(entity));

    private readonly record struct Seen(ulong First, bool Connector, bool Shared)
    {
        public bool IsBatchDamage => Shared && !Connector;

        public Seen With(ulong hash, bool connector) =>
            new(First, Connector || connector, Shared || hash != First);
    }

    private sealed record PageRow(Guid Id, DateTime StampedAt, Guid CorrelationId, string LegacyId, DateTime Timestamp, bool Connector);

    private sealed record StoredRow(int Table, Guid Id, Guid CorrelationId, string LegacyId, DateTime Timestamp);

    private sealed record TimedRow(Guid Id, Guid CorrelationId, DateTime Timestamp);
}
