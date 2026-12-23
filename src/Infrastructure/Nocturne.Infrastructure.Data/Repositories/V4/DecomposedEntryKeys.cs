using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Entries;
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
    public async Task<IReadOnlyDictionary<Guid, IReadOnlySet<string>>> GetLiveTypesByCorrelationIdAsync(
        IReadOnlyCollection<Guid> correlationIds, CancellationToken ct = default)
    {
        if (correlationIds.Count == 0)
            return new Dictionary<Guid, IReadOnlySet<string>>();

        Guid[] ids = [.. correlationIds];
        await using var db = await contexts.CreateAsync(ct);
        List<(Guid CorrelationId, string Type)> held =
        [
            .. await Holding("sgv", db.SensorGlucose),
            .. await Holding("mbg", db.MeterGlucose),
            .. await Holding("cal", db.Calibrations),
        ];
        return held.GroupBy(h => h.CorrelationId).ToDictionary(
            g => g.Key, IReadOnlySet<string> (g) => g.Select(h => h.Type).ToHashSet(StringComparer.Ordinal));

        async Task<IEnumerable<(Guid, string)>> Holding<T>(string type, IQueryable<T> rows) where T : V4TimeSeriesEntityBase =>
            (await rows.AsNoTracking().Where(r => r.CorrelationId != null && ids.Contains(r.CorrelationId.Value))
                .Select(r => r.CorrelationId!.Value).Distinct().ToListAsync(ct))
            .Select(id => (id, type));
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> GetSentKeysAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return new HashSet<string>(
        [
            .. await db.SensorGlucose.Where(e => e.DataSource != DataSources.NightscoutConnector).SentKeysAsync(ids, ct),
            .. await db.MeterGlucose.Where(e => e.DataSource != DataSources.NightscoutConnector).SentKeysAsync(ids, ct),
            .. await db.Calibrations.Where(e => e.DataSource != DataSources.NightscoutConnector).SentKeysAsync(ids, ct),
        ], StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public Task RecordSentAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        => StampAsync(records, WriteBackSentStamp.Accepted, ct);

    /// <inheritdoc />
    public Task RecordAppliedAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        => StampAsync(records, WriteBackSentStamp.Applied, ct);

    /// <inheritdoc />
    public Task RecordSendingAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default)
        => StampAsync(records, WriteBackSentStamp.Sending, ct);

    private Task StampAsync(
        IReadOnlyList<WriteBackSentRecord> records,
        Func<string?, WriteBackSentRecord, DateTimeOffset, string?> next,
        CancellationToken ct)
        => WriteBackSentStamp.RunAsync(contexts, time, records, next, async (db, stamp, token) =>
        {
            await stamp.WriteAsync(db.SensorGlucose, token);
            await stamp.WriteAsync(db.MeterGlucose, token);
            await stamp.WriteAsync(db.Calibrations, token);
        }, ct);
}
