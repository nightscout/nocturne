using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// <see cref="IDecomposedEntryKeys"/> over the sensor glucose, meter glucose and calibration tables, one
/// context of the scope's reader per call.
/// </summary>
public sealed class DecomposedEntryKeys(INocturneDbContextFactory contexts, TimeProvider time) : IDecomposedEntryKeys
{
    /// <inheritdoc />
    public async Task<HeldLegacyIds> GetHeldLegacyIdsAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        HashSet<string> ids = [.. legacyIds];
        var blocks = RecreationBlocks<string>.From(
        [
            .. (await db.GetBlockingLegacyIdsAsync<SensorGlucoseEntity>(ids, ct)).Rows(),
            .. (await db.GetBlockingLegacyIdsAsync<MeterGlucoseEntity>(ids, ct)).Rows(),
            .. (await db.GetBlockingLegacyIdsAsync<CalibrationEntity>(ids, ct)).Rows(),
        ]);
        return blocks.ToHeldLegacyIds();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string?>>> GetFingerprintsFromSourceAsync(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        string[] ids = [.. legacyIds];
        List<(string LegacyId, string? Fingerprint)> stored =
        [
            .. await db.SensorGlucose.FingerprintsFromSourceAsync(source, ids, ct),
            .. await db.MeterGlucose.FingerprintsFromSourceAsync(source, ids, ct),
            .. await db.Calibrations.FingerprintsFromSourceAsync(source, ids, ct),
        ];

        return stored.GroupBy(r => r.LegacyId, StringComparer.Ordinal).ToDictionary(
            g => g.Key, IReadOnlyList<string?> (g) => [.. g.Select(r => r.Fingerprint)], StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task StampUnfingerprintedAsync(
        string source, IReadOnlyDictionary<string, string> fingerprints, CancellationToken ct = default)
    {
        if (fingerprints.Count == 0)
            return;

        string[] ids = [.. fingerprints.Keys];
        string[] values = [.. ids.Select(id => fingerprints[id])];
        await using var db = await contexts.CreateAsync(ct);
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.PlanForEachArrayAsync(ids.Length, ct);
            await db.SensorGlucose.StampUnfingerprintedAsync(source, ids, values, ct);
            await db.MeterGlucose.StampUnfingerprintedAsync(source, ids, values, ct);
            await db.Calibrations.StampUnfingerprintedAsync(source, ids, values, ct);
            await transaction.CommitAsync(ct);
        });
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, DateTime>> GetStoredFromSourceAsync(
        string source, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        List<StoredLegacyId> stored =
        [
            .. await db.SensorGlucose.AsNoTracking().InWindow(from, to).StoredFromSource(source).ToListAsync(ct),
            .. await db.MeterGlucose.AsNoTracking().InWindow(from, to).StoredFromSource(source).ToListAsync(ct),
            .. await db.Calibrations.AsNoTracking().InWindow(from, to).StoredFromSource(source).ToListAsync(ct),
        ];

        var byId = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var row in stored)
            byId.TryAdd(row.LegacyId, row.At);
        return byId;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EntryDeleteMatch>> GetDeleteMatchesAsync(
        string clientId, DateTime timestamp, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.EntryDeleteMatches(clientId, timestamp).ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> GetRetypedAsync(
        IReadOnlyCollection<Entry> entries, CancellationToken ct = default)
    {
        var typeOf = entries.Where(e => e.Id is { Length: > 0 }).GroupBy(e => e.Id!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last().Type.ToLowerInvariant(), StringComparer.Ordinal);
        if (typeOf.Count == 0)
            return new HashSet<string>();

        string[] ids = [.. typeOf.Keys];
        await using var db = await contexts.CreateAsync(ct);
        return new HashSet<string>(
        [
            .. await OtherThan("sgv", db.SensorGlucose),
            .. await OtherThan("mbg", db.MeterGlucose),
            .. await OtherThan("cal", db.Calibrations),
        ], StringComparer.Ordinal);

        async Task<IEnumerable<string>> OtherThan<T>(string type, IQueryable<T> rows)
            where T : class, IWriteBackSent, ISoftDeletable =>
            (await rows.IncludingDeleted()
                .Where(r => r.DeletedAt == null || !EF.Property<bool>(r, NocturneDbContext.DeletedByUserProperty))
                .Where(r => r.LegacyId != null && ids.Contains(r.LegacyId)).Select(r => r.LegacyId!).ToListAsync(ct))
            .Where(id => typeOf[id] != type);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SentDocument>> GetDocumentsOfOvertakenAsync(string key, CancellationToken ct = default)
    {
        var forms = LegacyIdCase.LookupForms(key);
        var rowIds = WriteBackSendAcceptedQuery.RowIds([key]);
        await using var db = await contexts.CreateAsync(ct);
        return await this.DocumentsOfOvertakenAsync(db, key, [Named(db.SensorGlucose), Named(db.MeterGlucose), Named(db.Calibrations)], ct);

        IQueryable<NamedRow> Named<T>(IQueryable<T> rows) where T : V4TimeSeriesEntityBase =>
            rows.IncludingDeleted().Where(e => (e.LegacyId != null && forms.Contains(e.LegacyId)) || rowIds.Contains(e.Id))
                .Select(e => new NamedRow(e.Id, e.DataSource, e.DeletedAt));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RowOfDelete>> GetRowsOfDeleteAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var forms = LegacyIdCase.LookupForms(ids);
        var rowIds = WriteBackSendAcceptedQuery.RowIds(ids);
        return [.. await FromAsync(db.SensorGlucose), .. await FromAsync(db.MeterGlucose), .. await FromAsync(db.Calibrations)];

        Task<IEnumerable<RowOfDelete>> FromAsync<T>(IQueryable<T> live) where T : V4TimeSeriesEntityBase, IWriteBackSent =>
            db.RowsOfDeleteAsync(
                live, e => (e.LegacyId != null && forms.Contains(e.LegacyId)) || rowIds.Contains(e.Id),
                e => new KeyValuePair<Guid, string?>(e.Id, e.LegacyId), ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SentDocument>> GetSentDocumentsOfDeletedAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        List<SentDocument> documents =
        [
            .. await FromAsync(db.SensorGlucose), .. await FromAsync(db.MeterGlucose), .. await FromAsync(db.Calibrations),
        ];
        return [.. documents.Distinct()];

        Task<IEnumerable<SentDocument>> FromAsync<T>(IQueryable<T> rows) where T : V4TimeSeriesEntityBase, IWriteBackSent =>
            db.SentDocumentsOfDeletedAsync(
                rows, rowIds,
                e => new KeptSend(e.Id, e.LegacyId, e.DataSource, e.WriteBackSentFingerprint!)
                { DeletedByPerson = EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty) },
                ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<string>> GetSentIdsOfDeletedAsync(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var forms = LegacyIdCase.LookupForms(legacyIds);
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        var live = new HashSet<string>(StringComparer.Ordinal);
        await ReadAsync(db.SensorGlucose);
        await ReadAsync(db.MeterGlucose);
        await ReadAsync(db.Calibrations);
        deleted.ExceptWith(live);
        return deleted;

        async Task ReadAsync<T>(IQueryable<T> rows) where T : V4TimeSeriesEntityBase, IWriteBackSent
        {
            var named = rows.Where(e => e.LegacyId != null && forms.Contains(e.LegacyId));
            var sent = await db.LookUpPlannedForAsync(
                forms.Length,
                token => named.IncludingDeleted().Where(e => e.DeletedAt != null && e.DataSource == source)
                    .KeptSendsAsync(e => new KeptSend(e.Id, e.LegacyId, e.DataSource, e.WriteBackSentFingerprint!), token),
                ct);
            deleted.UnionWith(sent.Where(send => !send.HeldBefore).Select(send => send.Key));
            live.UnionWith(await db.LookUpPlannedForAsync(
                forms.Length, token => named.Select(e => e.LegacyId!).ToListAsync(token), ct));
        }
    }

    /// <inheritdoc />
    public Task RecordSentAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        => StampAsync(records, WriteBackSentStamp.Accepted, ct, deletedToo: true);

    /// <inheritdoc />
    public Task RecordAppliedAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        => StampAsync(records, WriteBackSentStamp.Applied, ct);

    /// <inheritdoc />
    public Task RecordSendingAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        => StampAsync(records, WriteBackSentStamp.Sending, ct);

    /// <inheritdoc />
    public Task<bool> RecordRemovalAsync(string key, Func<Task<bool>> remove, CancellationToken ct = default)
    {
        var forms = LegacyIdCase.LookupForms(key);
        var rowIds = WriteBackSendAcceptedQuery.RowIds([key]);
        return WriteBackSentStamp.RemovingAsync(contexts, remove, async (db, token) =>
        [
            await ReadAsync(db.SensorGlucose, token), await ReadAsync(db.MeterGlucose, token), await ReadAsync(db.Calibrations, token),
        ], ct);

        Task<Func<CancellationToken, Task>> ReadAsync<T>(IQueryable<T> rows, CancellationToken token) where T : class, IWriteBackSent =>
            WriteBackSentStamp.RemovalAsync(
                rows.Where(e => (e.LegacyId != null && forms.Contains(e.LegacyId)) || rowIds.Contains(e.Id)), time, token);
    }

    private Task StampAsync(
        IReadOnlyList<WriteBackSentRecord> records,
        Func<string?, WriteBackSentRecord, DateTimeOffset, string?> next,
        CancellationToken ct,
        bool deletedToo = false)
        => WriteBackSentStamp.RunAsync(contexts, time, records, next, async (db, stamp, token) =>
        {
            await WriteAsync(deleted: null);
            if (deletedToo && stamp.Unwritten() is { Any: true } deleted)
                await WriteAsync(deleted);

            async Task WriteAsync(WriteBackSentStamp.RowNames? deleted)
            {
                await stamp.WriteAsync(db.SensorGlucose, token, deleted);
                await stamp.WriteAsync(db.MeterGlucose, token, deleted);
                await stamp.WriteAsync(db.Calibrations, token, deleted);
            }
        }, ct);
}
