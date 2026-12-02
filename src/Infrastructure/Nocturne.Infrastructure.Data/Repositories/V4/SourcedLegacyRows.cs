using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Queries over the rows one data source stored under legacy ids, for the tables a legacy treatment
/// (<see cref="DecomposedTreatmentTables"/>) or entry (<see cref="DecomposedEntryKeys"/>) decomposes into.
/// </summary>
internal static class SourcedLegacyRows
{
    public static IQueryable<T> FromSource<T>(this IQueryable<T> rows, string source, string[] legacyIds)
        where T : class, IV4TimeSeriesEntity
        => rows.Where(e => e.DataSource == source && e.LegacyId != null && legacyIds.Contains(e.LegacyId));

    public static IQueryable<StoredLegacyId> StoredAt<T>(this IQueryable<T> rows)
        where T : class, IV4TimeSeriesEntity
        => rows.Select(e => new StoredLegacyId(e.LegacyId!, e.Timestamp));

    /// <summary>The legacy ids <paramref name="source"/>'s live rows among <paramref name="rows"/> carry, each with its row's time.</summary>
    public static IQueryable<StoredLegacyId> StoredFromSource<T>(this IQueryable<T> rows, string source)
        where T : class, IV4TimeSeriesEntity
        => rows.Where(e => e.DataSource == source && e.LegacyId != null).StoredAt();

    public static async Task<List<(string LegacyId, string? Fingerprint)>> FingerprintsFromSourceAsync<T>(
        this IQueryable<T> rows, string source, string[] legacyIds, CancellationToken ct)
        where T : class, IV4TimeSeriesEntity, IUpstreamFingerprinted
        => (await rows.AsNoTracking().FromSource(source, legacyIds)
                .Select(e => new { LegacyId = e.LegacyId!, e.UpstreamFingerprint })
                .ToListAsync(ct))
            .Select(e => (e.LegacyId, e.UpstreamFingerprint))
            .ToList();

    /// <summary>
    /// Stamps <paramref name="source"/>'s rows under <paramref name="legacyIds"/> that carry no fingerprint
    /// yet, each with the fingerprint at its id's index in <paramref name="fingerprints"/>, in one statement.
    /// </summary>
    public static Task StampUnfingerprintedAsync<T>(
        this IQueryable<T> rows, string source, string[] legacyIds, string[] fingerprints, CancellationToken ct)
        where T : class, IV4TimeSeriesEntity, IUpstreamFingerprinted
        => rows.FromSource(source, legacyIds)
            .Where(e => e.UpstreamFingerprint == null)
            .ExecuteUpdateAsync(u => u.SetProperty(
                e => e.UpstreamFingerprint, e => fingerprints[Array.IndexOf(legacyIds, e.LegacyId!)]), ct);
}
