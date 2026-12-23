using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// <see cref="IDecomposedDeviceStatusKeys"/> over the APS, pump and uploader snapshot tables, one context of
/// the scope's reader per call.
/// </summary>
public sealed class DecomposedDeviceStatusKeys(INocturneDbContextFactory contexts) : IDecomposedDeviceStatusKeys
{
    /// <inheritdoc />
    public async Task<HeldLegacyIds> GetHeldLegacyIdsAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        if (legacyIds.Count == 0)
            return HeldLegacyIds.None;

        await using var db = await contexts.CreateAsync(ct);
        List<WireLegacyId> uuids =
        [
            .. await LegacyWireIdLookups.ResolveUuidLegacyIdsAsync(db.ApsSnapshots.IncludingDeleted().AsNoTracking(), legacyIds, ct),
            .. await LegacyWireIdLookups.ResolveUuidLegacyIdsAsync(db.PumpSnapshots.IncludingDeleted().AsNoTracking(), legacyIds, ct),
            .. await LegacyWireIdLookups.ResolveUuidLegacyIdsAsync(db.UploaderSnapshots.IncludingDeleted().AsNoTracking(), legacyIds, ct),
        ];
        HashSet<string> ids = [.. legacyIds, .. uuids.Select(u => u.LegacyId)];
        var (held, deletedByUser) = RecreationBlocks<string>.From(
        [
            .. (await db.GetBlockingLegacyIdsAsync<ApsSnapshotEntity>(ids, ct)).Rows(),
            .. (await db.GetBlockingLegacyIdsAsync<PumpSnapshotEntity>(ids, ct)).Rows(),
            .. (await db.GetBlockingLegacyIdsAsync<UploaderSnapshotEntity>(ids, ct)).Rows(),
        ]).ToHeldLegacyIds();

        return new HeldLegacyIds(
            Named(held).ToHashSet(StringComparer.Ordinal), Named(deletedByUser).ToHashSet(StringComparer.Ordinal));

        IEnumerable<string> Named(IReadOnlySet<string> stored) =>
            stored.Concat(uuids.Where(u => stored.Contains(u.LegacyId)).Select(u => u.WireId));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string?>>> GetFingerprintsFromSourceAsync(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        string[] ids = [.. legacyIds];
        await using var db = await contexts.CreateAsync(ct);
        List<(string LegacyId, string? Fingerprint)> stored =
        [
            .. await db.ApsSnapshots.FingerprintsFromSourceAsync(source, ids, ct),
            .. await db.PumpSnapshots.FingerprintsFromSourceAsync(source, ids, ct),
            .. await db.UploaderSnapshots.FingerprintsFromSourceAsync(source, ids, ct),
        ];

        return stored.GroupBy(r => r.LegacyId, StringComparer.Ordinal).ToDictionary(
            g => g.Key, IReadOnlyList<string?> (g) => [.. g.Select(r => r.Fingerprint)], StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public Task StampUnfingerprintedAsync(
        string source, IReadOnlyDictionary<string, string> fingerprints, CancellationToken ct = default)
        => StampAsync(source, fingerprints, carrying: null, ct);

    /// <inheritdoc />
    public Task FinishRewriteAsync(string source, string legacyId, string fingerprint, CancellationToken ct = default)
        => StampAsync(
            source, new Dictionary<string, string> { [legacyId] = fingerprint }, IDecomposedDeviceStatusKeys.RewriteUnderWay, ct);

    private async Task StampAsync(
        string source, IReadOnlyDictionary<string, string> fingerprints, string? carrying, CancellationToken ct)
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
            await db.ApsSnapshots.StampUnfingerprintedAsync(source, ids, values, ct, carrying);
            await db.PumpSnapshots.StampUnfingerprintedAsync(source, ids, values, ct, carrying);
            await db.UploaderSnapshots.StampUnfingerprintedAsync(source, ids, values, ct, carrying);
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
            .. await db.ApsSnapshots.AsNoTracking().InWindow(from, to).StoredFromSource(source).ToListAsync(ct),
            .. await db.PumpSnapshots.AsNoTracking().InWindow(from, to).StoredFromSource(source).ToListAsync(ct),
            .. await db.UploaderSnapshots.AsNoTracking().InWindow(from, to).StoredFromSource(source).ToListAsync(ct),
        ];

        var byId = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var row in stored)
            byId.TryAdd(row.LegacyId, row.At);
        return byId;
    }
}
