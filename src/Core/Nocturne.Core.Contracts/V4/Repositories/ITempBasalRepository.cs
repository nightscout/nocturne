using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="TempBasal"/> records representing temporary basal rate overrides
/// issued by a pump or AID algorithm.
/// </summary>
/// <remarks>
/// <see cref="TempBasal"/> records are also used as the underlying store for the legacy V1/V3
/// temp basal treatment projection. Creates upsert on the sync key like the other
/// <see cref="ISyncKeyedRepository{T}"/> types; on top of that surface it carries the
/// source-window reconcile used during connector re-sync and the active-at lookup.
/// </remarks>
/// <seealso cref="TempBasal"/>
/// <seealso cref="Treatments.IIobCalculator"/>
/// <seealso cref="IStateSpanService"/>
public interface ITempBasalRepository
    : ILegacyKeyedRepository<TempBasal>, IDeviceAttributedRepository<TempBasal>, ISyncKeyedRepository<TempBasal>,
      IPersonEditedRepository
{
    /// <inheritdoc cref="IV4Repository{T}.GetAsync"/>
    /// <remarks>Filters and orders on the span start.</remarks>
    new Task<IEnumerable<TempBasal>> GetAsync(
        DateTime? from,
        DateTime? to,
        string? device,
        string? source,
        int limit = 100,
        int offset = 0,
        bool descending = true,
        CancellationToken ct = default
    );

    /// <summary>
    /// The temp basals starting in [<paramref name="from"/>, <paramref name="to"/>], oldest first, with only what a
    /// total of basal delivery reads: the span, the rates, the origin and its evidence, the data source, and what tells
    /// one stream from another. Every other property is unset. For windows of a year, where whole records are too wide.
    /// </summary>
    /// <param name="from">Inclusive start of the window.</param>
    /// <param name="to">Inclusive end of the window.</param>
    /// <param name="dataSources">The data sources to read, or null for all.</param>
    /// <param name="ct">Cancels the read.</param>
    Task<IEnumerable<TempBasal>> GetDeliveriesAsync(
        DateTime from, DateTime to, IReadOnlyCollection<string>? dataSources, CancellationToken ct = default);

    /// <summary>
    /// The live temp basals of <paramref name="ids"/>, each with whether it can be served as part of a duplicate
    /// group: it is a copy reads hide, or such a copy starts close enough to it to be its duplicate. One statement.
    /// </summary>
    Task<IReadOnlyList<(TempBasal Record, bool BesideCopy)>> GetByIdsBesideCopiesAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    /// <summary>
    /// Retrieve the start timestamp of the most recently stored <see cref="TempBasal"/>, optionally scoped to a data source.
    /// </summary>
    /// <remarks>Used by connectors to resume per-source sync without re-fetching already-stored data.</remarks>
    /// <param name="source">Optional data source filter. Pass <c>null</c> to search across all sources.</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="ct">Cancels the read.</param>
    Task<DateTime?> GetLatestTimestampAsync(string? source, DateTime notAfter, CancellationToken ct = default);

    /// <summary>
    /// The extended boluses given beside the basal (<see cref="TempBasal.ExtendedBolusRate"/>) that carry one of
    /// <paramref name="correlationIds"/>. Any other temp basal is no part of a dose and is not read.
    /// </summary>
    Task<IEnumerable<TempBasal>> GetExtendedBolusesByCorrelationIdsAsync(
        IReadOnlyCollection<Guid> correlationIds, CancellationToken ct = default);

    /// <summary><see cref="GetExtendedBolusesByCorrelationIdsAsync"/> with the hidden copies, and which of them are.</summary>
    Task<IEnumerable<CorrelatedRecord<TempBasal>>> GetCorrelatedExtendedBolusesAsync(
        IReadOnlyCollection<Guid> correlationIds, CancellationToken ct = default);

    /// <summary>
    /// Temp basals set by <see cref="TempBasal.Percent"/>, and extended boluses given beside the basal
    /// (<see cref="TempBasal.ExtendedBolusRate"/>), whose rate follows the schedule (resolved
    /// from it, or still unknown), starting in [<paramref name="from"/>, <paramref name="to"/>) with a
    /// null bound open, oldest
    /// first and after <paramref name="after"/> (start, id) when given. Uploaded rates are not read.
    /// </summary>
    Task<IReadOnlyList<TempBasal>> GetScheduleDerivedAsync(
        DateTime? from, DateTime? to, (DateTime Start, Guid Id)? after, int limit, CancellationToken ct = default);

    /// <summary>Whether any live temp basal has a schedule-derived or unknown rate.</summary>
    Task<bool> HasScheduleDerivedAsync(CancellationToken ct = default);

    /// <summary>
    /// Sets the schedule-derived rate of one temp basal, only while it is live, still has
    /// <paramref name="percent"/>, still has the <paramref name="readRate"/> it was read with and
    /// still has a schedule-derived or unknown rate, so a concurrent edit, upload, delete or
    /// re-resolution is never overwritten. A null <paramref name="rate"/> leaves it unknown.
    /// </summary>
    /// <returns>Whether the row was updated.</returns>
    Task<bool> SetScheduleDerivedRateAsync(
        Guid id, double? percent, double? readRate, double? rate, double? scheduledRate, CancellationToken ct = default);

    /// <summary>
    /// Writes what each of <paramref name="completed"/> was stored without onto its live row, by id, and announces
    /// the rows written as updates. A <see cref="TempBasalOrigin.Suspended"/> one gives its
    /// <see cref="TempBasal.EndTimestamp"/>, to a suspended row that has no end and does not start after it. Any
    /// other gives its <see cref="TempBasal.Rate"/> and <see cref="TempBasal.ScheduledRate"/>, to a row that is not
    /// suspended and has no rate, scheduled rate or percent. The conditions are part of the write, so an end, a rate
    /// or a delete that landed since the row was read stands.
    /// </summary>
    /// <returns>
    /// The rows written, all of them <see cref="BulkWrite{TRecord}.Updated"/>. An exception thrown after the commit carries
    /// them (<see cref="CommittedWrite"/>).
    /// </returns>
    Task<BulkWrite<TempBasal>> CompleteAsync(
        IReadOnlyCollection<TempBasal> completed, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// The live temp basal of <paramref name="source"/> that starts last, or null when none starts at
    /// <paramref name="from"/> or later. A copy that reads hide counts: the question is what the source reported, not
    /// what is served.
    /// </summary>
    Task<TempBasal?> GetNewestFromSourceAsync(string source, DateTime from, CancellationToken ct = default);

    /// <summary>
    /// Sets <see cref="TempBasal.ScheduledRate"/>, from <paramref name="scheduledRateAt"/> at the span
    /// start, on each live temp basal of <paramref name="source"/> that has none and is not of origin
    /// <see cref="TempBasalOrigin.Scheduled"/>, in one save. For the sample-data seeder only.
    /// </summary>
    /// <returns>The temp basals stamped.</returns>
    Task<int> StampScheduledRatesAsync(
        string source, Func<DateTime, double> scheduledRateAt, CancellationToken ct = default);

    /// <summary>
    /// Idempotently reconciles a source's temp basals within a date range: soft-deletes only the
    /// rows this source no longer reports (their legacy id is absent from
    /// <paramref name="keepLegacyIds"/>), leaving still-reported rows untouched.
    /// </summary>
    /// <remarks>
    /// Used by connector re-sync. Pair with <see cref="IBulkCreateRepository{TRecord}.BulkCreateAsync"/> — which skips legacy ids
    /// that are already active — so re-importing an unchanged window is a no-op rather than a
    /// delete-the-whole-window-then-reinsert sweep. The old sweep re-created every record as a new
    /// row each cycle (system-scope deletes don't block re-insertion), accumulating millions of
    /// soft-deleted tombstones for high-volume connectors.
    /// </remarks>
    /// <param name="source">Data source identifier (e.g., connector name).</param>
    /// <param name="from">Inclusive start of the reconcile range.</param>
    /// <param name="to">Inclusive end of the reconcile range.</param>
    /// <param name="keepLegacyIds">Legacy ids still reported by the source in this window; rows with
    /// these ids are kept, all other active rows of this source in range are soft-deleted.</param>
    /// <param name="nameFrom">The start of the time clients are told of: each row that starts or ends in it is named, however many are deleted.</param>
    /// <param name="origin">Whether the reconcile is of a live sync.</param>
    /// <param name="ct">Stops the write.</param>
    /// <returns>Number of records soft-deleted.</returns>
    Task<int> SoftDeleteAbsentBySourceAndDateRangeAsync(
        string source,
        DateTime from,
        DateTime to,
        IReadOnlySet<string> keepLegacyIds,
        DateTime nameFrom,
        WriteOrigin origin,
        CancellationToken ct = default
    );

    /// <summary>
    /// The legacy ids of the rows <see cref="SoftDeleteAbsentBySourceAndDateRangeAsync"/> would soft-delete
    /// with the same arguments. A row without one is left out.
    /// </summary>
    Task<IReadOnlyList<string>> GetAbsentLegacyIdsAsync(
        string source,
        DateTime from,
        DateTime to,
        IReadOnlySet<string> keepLegacyIds,
        CancellationToken ct = default
    );
}
