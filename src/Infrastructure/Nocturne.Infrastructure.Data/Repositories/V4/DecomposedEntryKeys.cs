using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// <see cref="IDecomposedEntryKeys"/> over the sensor glucose, meter glucose and calibration tables, one
/// context of the scope's reader per call.
/// </summary>
public sealed class DecomposedEntryKeys(INocturneDbContextFactory contexts) : IDecomposedEntryKeys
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
        return new HeldLegacyIds(blocks.Held, blocks.DeletedByUser);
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
}
