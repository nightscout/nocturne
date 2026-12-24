using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="ApsSnapshot"/> records produced by an APS (Automated Pump System) loop algorithm.
/// </summary>
/// <remarks>
/// APS snapshots capture the decision state of a closed-loop system at a point in time.
/// Extends <see cref="IV4Repository{T}"/> with legacy-id lookups used during MongoDB migration.
/// </remarks>
/// <seealso cref="ApsSnapshot"/>
/// <seealso cref="IV4Repository{T}"/>
public interface IApsSnapshotRepository : ILegacyKeyedRepository<ApsSnapshot>
{
    /// <summary>
    /// Retrieve a page of <see cref="ApsSnapshot"/> records filtered by time range, device, and source.
    /// </summary>
    /// <param name="from">Inclusive start of the time window, or <c>null</c> for no lower bound.</param>
    /// <param name="to">Inclusive end of the time window, or <c>null</c> for no upper bound.</param>
    /// <param name="device">Optional device identifier filter.</param>
    /// <param name="source">Optional data source filter.</param>
    /// <param name="limit">Maximum number of records to return (default 100).</param>
    /// <param name="offset">Number of records to skip for pagination (default 0).</param>
    /// <param name="descending">When <c>true</c>, results are ordered newest-first (default).</param>
    /// <returns>Matching <see cref="ApsSnapshot"/> records.</returns>
    new Task<IEnumerable<ApsSnapshot>> GetAsync(DateTime? from, DateTime? to, string? device, string? source, int limit = 100, int offset = 0, bool descending = true, CancellationToken ct = default);

    /// <summary>
    /// Retrieve <see cref="ApsIobCobPoint"/> projections within a time window, ordered oldest-first.
    /// </summary>
    /// <remarks>
    /// Unlimited within the window and projected server-side: the chart pipeline needs every
    /// snapshot's IOB/COB (uploaders post every 1-5 minutes, so any per-hour limit heuristic
    /// eventually truncates the newest rows) but none of the JSON blob columns.
    /// </remarks>
    /// <param name="from">Inclusive start of the time window.</param>
    /// <param name="to">Inclusive end of the time window.</param>
    Task<IReadOnlyList<ApsIobCobPoint>> GetIobCobPointsAsync(DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// The prediction curves of the snapshots whose <see cref="ApsSnapshot.PredictedStartTimestamp"/>
    /// is within a time window, thinned to at most one per device per five minutes of it, ordered by
    /// it.
    /// </summary>
    /// <remarks>
    /// Within a five-minute bucket an enacted snapshot wins over one that was not, then the newest:
    /// uploaders post every one to five minutes and some post a cycle twice, so thinning keeps each
    /// device's predictions evenly weighted, and the enacted one is the prediction the loop acted on.
    /// Snapshots with no curve are left out, and so is the default curve of one that carries oref's
    /// curves, which is a copy of its IOB curve.
    /// </remarks>
    /// <param name="from">Inclusive start of the window, on the prediction start.</param>
    /// <param name="to">Exclusive end of the window.</param>
    Task<IReadOnlyList<ApsPredictionPoint>> GetPredictionsAsync(DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// Every <see cref="ApsLoopCycle"/> within a time window, with the newest before it and the
    /// oldest after it so a gap that straddles either end is bounded, ordered oldest-first and read
    /// without the snapshots' JSON blob columns.
    /// </summary>
    /// <param name="from">Inclusive start of the time window.</param>
    /// <param name="to">Inclusive end of the time window.</param>
    Task<IReadOnlyList<ApsLoopCycle>> GetLoopCyclesAsync(DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// The cycles of <see cref="GetLoopCyclesAsync"/> with what each took from its stored suggestion. The
    /// database reads the suggestion of every cycle for it, which is most of the time of the read.
    /// </summary>
    /// <inheritdoc cref="GetLoopCyclesAsync" path="/param"/>
    Task<IReadOnlyList<ApsSuggestedLoopCycle>> GetSuggestedLoopCyclesAsync(DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// Sets <see cref="ApsSnapshot.ClosedLoop"/> on the Loop snapshots in a time window to the
    /// <c>dosingEnabled</c> of the newest Loop settings (therapy settings carrying it) starting at or
    /// before each one, or to null when none does.
    /// </summary>
    /// <param name="from">Inclusive start of the window.</param>
    /// <param name="to">
    /// Inclusive end of the window; null runs to the next Loop settings version after
    /// <paramref name="from"/>, or to the newest Loop snapshot when there is none.
    /// </param>
    /// <returns>The number of snapshots changed.</returns>
    Task<int> StampLoopClosedLoopAsync(DateTime from, DateTime? to, CancellationToken ct = default);

    /// <summary>Retrieve <see cref="ApsSnapshot"/> records matching any of the given correlation IDs.</summary>
    /// <param name="correlationIds">Correlation IDs to match.</param>
    Task<IEnumerable<ApsSnapshot>> GetByCorrelationIdsAsync(IEnumerable<Guid> correlationIds, CancellationToken ct = default);

    /// <summary>
    /// Returns the timestamp of the most recent <see cref="ApsSnapshot"/> for the current tenant
    /// as of an optional point in time, or <c>null</c> if none exist. When <paramref name="asOf"/>
    /// is non-null, restricts to snapshots with <c>Timestamp &lt;= asOf</c>.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="GetLatestTimestampAsync"/>, which scopes by connector data source
    /// for resume-watermark calculation rather than by an as-of upper bound.
    /// </remarks>
    /// <param name="asOf">Optional inclusive upper bound on Timestamp.</param>
    Task<DateTime?> GetLatestTimestampAsOfAsync(DateTime? asOf, CancellationToken ct = default);

    /// <summary>
    /// Returns the timestamp of the most recent <see cref="ApsSnapshot"/> for the current tenant,
    /// optionally scoped to a single connector data source, or <c>null</c> if none is at or before
    /// <paramref name="notAfter"/>. When <paramref name="source"/> is non-null, only snapshots with a matching
    /// <see cref="ApsSnapshot.DataSource"/> are considered.
    /// </summary>
    /// <remarks>
    /// Source-scoping is the resume watermark used by the connector device-status publisher: a
    /// tenant-global latest mis-classifies a newly enabled connector's first sync as incremental
    /// and skips its backfill.
    /// </remarks>
    /// <param name="source">Optional connector data source filter.</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="ct">Cancels the read.</param>
    Task<DateTime?> GetLatestTimestampAsync(string? source, DateTime notAfter, CancellationToken ct = default);

    /// <summary>
    /// Returns the timestamp of the most recent <see cref="ApsSnapshot"/> with <c>Enacted = true</c>
    /// for the current tenant, or <c>null</c> if none exist.
    /// </summary>
    /// <param name="asOf">When non-null, restricts to snapshots with <c>Timestamp &lt;= asOf</c>.</param>
    Task<DateTime?> GetLatestEnactedTimestampAsync(DateTime? asOf, CancellationToken ct = default);

    /// <summary>
    /// Returns the most recent non-null <see cref="ApsSnapshot.SensitivityRatio"/> for the current
    /// tenant, or <c>null</c> if no snapshot has recorded one.
    /// </summary>
    /// <param name="asOf">When non-null, restricts to snapshots with <c>Timestamp &lt;= asOf</c>.</param>
    Task<decimal?> GetLatestSensitivityRatioAsync(DateTime? asOf, CancellationToken ct = default);

    /// <summary>
    /// The marks of the snapshots of <paramref name="devices"/> after <paramref name="after"/> through
    /// <paramref name="through"/>, and of each device's first <paramref name="following"/> after that,
    /// leaving out <paramref name="excluded"/>, in one query. A null device matches every device and
    /// takes its own <paramref name="following"/>.
    /// </summary>
    Task<IReadOnlyList<ApsSnapshotMark>> GetMarksAsync(
        IReadOnlyCollection<string?> devices, DateTime after, DateTime through, int following,
        IReadOnlyCollection<Guid> excluded, CancellationToken ct = default);

    /// <summary>
    /// Up to <paramref name="limit"/> snapshots of <paramref name="device"/> that hold an override object, after the
    /// first <paramref name="offset"/>: with <paramref name="forward"/> those at <paramref name="from"/> or later,
    /// earliest first, and without it those before <paramref name="from"/>, latest first. A null device is the
    /// snapshots with no device.
    /// </summary>
    /// <remarks>Reads past the caller's history clamp: a fold decides what it writes from them and answers none.</remarks>
    Task<IReadOnlyList<SentOverride>> GetSentOverridesAsync(
        string? device, DateTime from, bool forward, int offset, int limit, CancellationToken ct = default);

    /// <summary>
    /// The mark of the first snapshot after <paramref name="after"/> and before <paramref name="before"/> whose
    /// device a span keeps as <paramref name="spanSource"/> (<see cref="StateSpan.StoredSource"/>), leaving out those
    /// <paramref name="leaving"/> names and <paramref name="excluded"/>, or null when there is none. A null source is
    /// the snapshots with no device, and a null <paramref name="before"/> no bound.
    /// </summary>
    Task<ApsSnapshotMark?> GetNextMarkAsync(
        string? spanSource, DateTime after, DateTime? before, RecordSelector? leaving,
        IReadOnlyCollection<Guid> excluded, CancellationToken ct = default);
}
