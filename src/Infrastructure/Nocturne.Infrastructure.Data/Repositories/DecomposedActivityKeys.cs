using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="IDecomposedActivityKeys"/> over the activity state spans, heart rates, step counts and
/// sleep sessions, one context of the scope's reader per call. A span is an activity's only when an
/// activity wrote it (<see cref="StateSpanOrigin.WrittenFromActivity"/>): an exercise treatment is stored
/// in the same categories under the same source.
/// </summary>
public sealed class DecomposedActivityKeys(
    INocturneDbContextFactory contexts, ILegacyReadCacheInvalidation? legacyReads = null) : IDecomposedActivityKeys
{
    /// <inheritdoc />
    public async Task<HeldLegacyIds> GetHeldLegacyIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        HashSet<string> wanted = [.. ids];
        if (wanted.Count == 0)
            return new HeldLegacyIds(new HashSet<string>(), new HashSet<string>());

        await using var db = await contexts.CreateAsync(ct);
        var blocks = RecreationBlocks<string>.From(
        [
            .. (await db.GetBlockingLegacyIdsAsync<StateSpanEntity>(wanted, ct)).Rows(),
            .. (await db.GetBlockingOriginalIdsAsync<HeartRateEntity>(wanted, ct)).Rows(),
            .. (await db.GetBlockingOriginalIdsAsync<StepCountEntity>(wanted, ct)).Rows(),
            .. (await db.GetBlockingOriginalIdsAsync<SleepSessionEntity>(
                wanted, s => s.Source == ActivityStateSpanMapper.StoredSleepSessionSource, ct)).Rows(),
        ]);
        return new HeldLegacyIds(blocks.Held, blocks.DeletedByUser);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string?>>> GetFingerprintsFromSourceAsync(
        string source, IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        string[] keys = [.. ids];
        await using var db = await contexts.CreateAsync(ct);
        List<(string Id, string? Fingerprint)> stored =
        [
            .. await Spans(db).FingerprintsFromSourceAsync(SourcedLegacyRows.Spans, source, keys, ct),
            .. await db.HeartRates.FingerprintsFromSourceAsync(SourcedLegacyRows.Original<HeartRateEntity>(), source, keys, ct),
            .. await db.StepCounts.FingerprintsFromSourceAsync(SourcedLegacyRows.Original<StepCountEntity>(), source, keys, ct),
        ];

        return stored.GroupBy(r => r.Id, StringComparer.Ordinal).ToDictionary(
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
            await Spans(db).StampUnfingerprintedAsync(SourcedLegacyRows.Spans, source, ids, values, ct);
            await db.HeartRates.StampUnfingerprintedAsync(SourcedLegacyRows.Original<HeartRateEntity>(), source, ids, values, ct);
            await db.StepCounts.StampUnfingerprintedAsync(SourcedLegacyRows.Original<StepCountEntity>(), source, ids, values, ct);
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
            .. await Spans(db).AsNoTracking().Where(s => s.StartTimestamp >= from && s.StartTimestamp <= to)
                .StoredFromSource(SourcedLegacyRows.Spans, source).ToListAsync(ct),
            .. await db.HeartRates.AsNoTracking().Where(h => h.Timestamp >= from && h.Timestamp <= to)
                .StoredFromSource(SourcedLegacyRows.Original<HeartRateEntity>(), source).ToListAsync(ct),
            .. await db.StepCounts.AsNoTracking().Where(s => s.Timestamp >= from && s.Timestamp <= to)
                .StoredFromSource(SourcedLegacyRows.Original<StepCountEntity>(), source).ToListAsync(ct),
        ];

        var byId = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var row in stored)
            byId.TryAdd(row.LegacyId, row.At);
        return byId;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The three tables are swept in one transaction, so a failure on a later table leaves none of an
    /// activity's rows deleted.
    /// </remarks>
    public async Task<IReadOnlySet<string>> DeleteFromSourceAsync(
        string source, IReadOnlySet<string> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return new HashSet<string>();

        string[] keys = [.. ids];
        var scope = $"data_source={source};legacy_id={string.Join(",", keys)}";
        await using var db = await contexts.CreateAsync(ct);
        var (deleted, written) = await db.ExecuteInTransactionAsync(async token =>
        {
            var spans = Spans(db).FromSource(SourcedLegacyRows.Spans, source, keys);
            var heartRates = db.HeartRates.FromSource(SourcedLegacyRows.Original<HeartRateEntity>(), source, keys);
            var stepCounts = db.StepCounts.FromSource(SourcedLegacyRows.Original<StepCountEntity>(), source, keys);
            HashSet<string> removed =
            [
                .. await spans.Select(s => s.LegacyId!).ToListAsync(token),
                .. await heartRates.Select(h => h.OriginalId!).ToListAsync(token),
                .. await stepCounts.Select(s => s.OriginalId!).ToListAsync(token),
            ];

            List<Type> tables = [];
            if (await db.AuditedSoftDeleteAsync(spans, db.AuditContext, scope, ct: token) > 0)
                tables.Add(typeof(StateSpan));
            if (await db.AuditedSoftDeleteAsync(heartRates, db.AuditContext, scope, ct: token) > 0)
                tables.Add(typeof(HeartRate));
            if (await db.AuditedSoftDeleteAsync(stepCounts, db.AuditContext, scope, ct: token) > 0)
                tables.Add(typeof(StepCount));
            return (removed, tables);
        }, ct: ct);

        if (written.Count > 0 && legacyReads is not null)
            await legacyReads.WrittenAsync(written);

        return deleted;
    }

    private static IQueryable<StateSpanEntity> Spans(NocturneDbContext db) => StateSpanRepository.Activities(db.StateSpans);
}
