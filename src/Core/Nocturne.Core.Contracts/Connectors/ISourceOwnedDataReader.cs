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
    /// For every table deduplication links, the live groups whose primary is from <paramref name="windowStart"/> on, is a
    /// row a read shows (<see cref="WriterBucketsAsync"/> with <c>shownOnly</c>) and is a stream named in
    /// <paramref name="relayStreams"/> (<see cref="StreamKey.Of"/>), and that hold a live copy
    /// from a stream that is not: one credit per pair of streams, moving the primaries' count to the group's first
    /// linked such copy. It does not change what <see cref="WriterBucketsAsync"/> counts.
    /// </summary>
    Task<IReadOnlyList<DuplicateCredit>> DuplicateCreditsAsync(
        DateTime windowStart, DateTime last24Hours, IReadOnlyCollection<string> relayStreams, CancellationToken ct);

    /// <summary>
    /// Whether any table holds a row whose <c>DataSource</c> is <paramref name="dataSource"/> exactly.
    /// Unlike the source filters it does not match <c>Device</c>, so an index serves it.
    /// </summary>
    Task<bool> HoldsRowsByDataSourceAsync(string dataSource, CancellationToken ct);

    /// <summary>Every row <paramref name="source"/> owns, counted by data type, non-zero only.</summary>
    Task<IReadOnlyDictionary<string, long>> CountsBySourceAsync(string source, CancellationToken ct);

    /// <summary>
    /// The per-type breakdown of a source's statistics: sensor glucose and state spans with their
    /// latest and oldest times, then meter glucose, the treatment types and APS snapshots.
    /// </summary>
    Task<IReadOnlyList<SourceTypeStats>> StatsBySourceAsync(
        string source, DateTime last24Hours, CancellationToken ct);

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
