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

    /// <summary>
    /// The label of the token that last sent sensor glucose from <paramref name="windowStart"/> on, for each of
    /// <paramref name="devices"/> that a labelled token sent any of.
    /// </summary>
    Task<IReadOnlyList<DeviceTokenLabel>> GlucoseTokenLabelsAsync(
        IReadOnlyCollection<string> devices, DateTime windowStart, CancellationToken ct);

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
    /// canonical stream's readings. Steps and heart rate that another source's day hides
    /// (<see cref="Health.HealthSourceOrder"/>) still count.
    /// </summary>
    Task<IReadOnlyList<WriterBucket>> WriterBucketsAsync(
        DateTime windowStart, DateTime last24Hours, bool shownOnly, CancellationToken ct);

    /// <summary>
    /// The last <paramref name="limit"/> records of each type from <paramref name="origin"/>, by when they were stored
    /// and not by when they happened. It covers those stored from <paramref name="arrivedSince"/> on, with the
    /// ones the app hides, and leaves out a type that has none.
    /// </summary>
    Task<IReadOnlyList<ArrivedRecords>> LatestArrivalsAsync(
        RecordOrigin origin, ReadableRecords readable, DateTime arrivedSince, int limit, CancellationToken ct);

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

    /// <summary>What persons did to the records <paramref name="selector"/> names.</summary>
    /// <remarks>
    /// Less than there was: an edit from before edited fields were kept is not known, and a deleted record is erased after
    /// its retention time.
    /// </remarks>
    Task<PersonChanges> PersonChangesAsync(RecordSelector selector, CancellationToken ct);

    /// <summary>
    /// How many carb intakes that the part <paramref name="part"/> of <paramref name="source"/> holds have food that is
    /// not in the part itself: of its food log entries only when it holds those.
    /// </summary>
    /// <param name="source">The source.</param>
    /// <param name="part">The part.</param>
    /// <param name="withDeleted">
    /// Whether to count the intakes of the part that are deleted already and not by a person, for a delete that stopped.
    /// </param>
    /// <param name="ct">Cancels the read.</param>
    Task<int> MealsWithOtherFoodAsync(string source, SourcePart part, bool withDeleted, CancellationToken ct);

    /// <summary>Whether <paramref name="selector"/> names any live record of <paramref name="model"/>.</summary>
    Task<bool> HoldsAsync(RecordSelector selector, Type model, CancellationToken ct);

    /// <summary>
    /// The live records <paramref name="selector"/> names that write-back sent to Nightscout or began to, as they are
    /// served: those a person edited, and of the others those from <paramref name="since"/> on.
    /// </summary>
    Task<IReadOnlyList<object>> WrittenBackAsync(RecordSelector selector, DateTime since, CancellationToken ct);

    /// <summary>
    /// The UTC days on which <paramref name="source"/> has a record of <paramref name="model"/> stored under an id that starts with
    /// <paramref name="idPrefix"/>.
    /// </summary>
    Task<IReadOnlySet<DateTime>> DaysOfIdsAsync(string source, Type model, string idPrefix, CancellationToken ct);

    /// <summary>
    /// The records <paramref name="source"/> owns, counted by data type, non-zero only. A record that
    /// several tables hold parts of (a profile store) counts once; every other table counts by its rows.
    /// The state spans include the override spans its device statuses opened, which a purge of the source
    /// removes, so the counts are what <see cref="ISourceOwnedDataPurge.SoftDeleteAsync"/> deletes, plus the glucose.
    /// </summary>
    Task<IReadOnlyDictionary<string, long>> CountsBySourceAsync(string source, CancellationToken ct);

    /// <summary>
    /// Every data type a source stores with its latest time, also a type it holds nothing of. The counts are
    /// those of <see cref="CountsBySourceAsync"/> and of the food log entries, which are not a record table and
    /// no source purge deletes. An override span that a status of another source carries too is in these counts
    /// alone. Sensor glucose, state spans and food have their oldest time too.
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

/// <param name="Edited">How many records hold a person's edit.</param>
/// <param name="Deleted">How many records a person deleted.</param>
public sealed record PersonChanges(long Edited, long Deleted);
