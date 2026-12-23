using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Core.Contracts.Connectors;

/// <summary>
/// Reads what each data source has stored in the tenant's data tables, as the scope's reader.
/// </summary>
/// <remarks>
/// A source is matched on either origin handle, <c>DataSource</c> or <c>Device</c>, and a state span
/// on its <c>Source</c>.
/// </remarks>
public interface ISourceOwnedDataReader
{
    /// <summary>Sensor glucose from <paramref name="windowStart"/> on, by non-empty <c>Device</c>, in device order.</summary>
    Task<IReadOnlyList<GlucoseDeviceStats>> GlucoseDevicesAsync(
        DateTime windowStart, DateTime last24Hours, CancellationToken ct);

    /// <summary>APS snapshots from <paramref name="windowStart"/> on, by non-empty <c>Device</c>.</summary>
    Task<IReadOnlyList<ApsDeviceLastSeen>> ApsSnapshotDevicesAsync(DateTime windowStart, CancellationToken ct);

    /// <summary>
    /// The buckets of meter glucose and of every non-glucose table discovery lists, from
    /// <paramref name="windowStart"/> on, one per table and key.
    /// </summary>
    Task<IReadOnlyList<SourceBucket>> BucketsAsync(
        DateTime windowStart, DateTime last24Hours, CancellationToken ct);

    /// <summary>
    /// The rows of every table a connection is listed by, from <paramref name="windowStart"/> on,
    /// one bucket per table, writer and pair of origin handles. With <paramref name="shownOnly"/>, only
    /// the rows a read shows: none that deduplication marked a copy of another, and of sensor glucose only the
    /// canonical stream's readings.
    /// </summary>
    Task<IReadOnlyList<WriterBucket>> WriterBucketsAsync(
        DateTime windowStart, DateTime last24Hours, bool shownOnly, CancellationToken ct);

    /// <summary>
    /// Both origin handles of every row a connection is listed by, and the source of every food log entry,
    /// timed from <paramref name="since"/> on.
    /// </summary>
    Task<IReadOnlySet<string>> SourcesSinceAsync(DateTime since, CancellationToken ct);

    /// <summary>
    /// Whether any table holds a row whose <c>DataSource</c> is <paramref name="dataSource"/> exactly.
    /// Unlike the source filters it does not match <c>Device</c>, so an index serves it.
    /// </summary>
    Task<bool> HoldsRowsByDataSourceAsync(string dataSource, CancellationToken ct);

    /// <summary>Whether any table holds a live row <paramref name="source"/> owns, by either of its handles.</summary>
    Task<bool> HoldsRowsAsync(string source, CancellationToken ct);

    /// <summary>
    /// The records <paramref name="source"/> owns, counted by data type, non-zero only. A record that
    /// several tables hold parts of (a profile store) counts once; every other table counts by its rows.
    /// The state spans include the override spans its device statuses opened, which a purge of the source
    /// removes, so the counts are what <see cref="ISourceOwnedDataPurge.SoftDeleteAsync"/> deletes, plus the glucose.
    /// </summary>
    Task<IReadOnlyDictionary<string, long>> CountsBySourceAsync(string source, CancellationToken ct);

    /// <summary>
    /// The per-type breakdown of a source's statistics: sensor glucose and state spans with their
    /// latest and oldest times, then meter glucose, the treatment types and APS snapshots.
    /// </summary>
    Task<IReadOnlyList<SourceTypeStats>> StatsBySourceAsync(
        string source, DateTime last24Hours, CancellationToken ct);

    /// <summary>
    /// Those of <paramref name="sources"/> for which <see cref="StatsBySourceAsync"/> counts any row, read in one query.
    /// </summary>
    /// <remarks>For names no longer than a state span stores (<see cref="StateSpan.StoredSource"/>), as every connector's is.</remarks>
    Task<IReadOnlySet<string>> SourcesWithStatsAsync(IReadOnlyCollection<string> sources, CancellationToken ct);

    /// <summary>
    /// The <see cref="SourceDataTypes"/> names of the treatment types, whose rows a source's treatment
    /// totals and its first and last treatment times span.
    /// </summary>
    IReadOnlyList<string> TreatmentDataTypes { get; }

    /// <summary>The latest time among the source's treatment rows, or null when it has none.</summary>
    Task<DateTime?> LatestTreatmentTimestampAsync(string source, CancellationToken ct);

    /// <summary>The oldest time among the source's treatment rows, or null when it has none.</summary>
    Task<DateTime?> OldestTreatmentTimestampAsync(string source, CancellationToken ct);
}
