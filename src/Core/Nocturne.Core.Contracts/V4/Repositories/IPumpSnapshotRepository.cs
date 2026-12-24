using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="PumpSnapshot"/> records that capture the complete state of an insulin pump
/// at a moment in time (reservoir level, active insulin, cartridge info, etc.).
/// </summary>
/// <remarks>
/// Pump snapshots are typically produced by the uploader or connector on each sync cycle.
/// They differ from <see cref="ApsSnapshot"/> records, which capture loop algorithm decision state.
/// </remarks>
/// <seealso cref="PumpSnapshot"/>
/// <seealso cref="IApsSnapshotRepository"/>
/// <seealso cref="IUploaderSnapshotRepository"/>
/// <seealso cref="IV4Repository{T}"/>
public interface IPumpSnapshotRepository : ILegacyKeyedRepository<PumpSnapshot>, IRepeatableCreateRepository<PumpSnapshot>
{
    /// <summary>Retrieve a page of <see cref="PumpSnapshot"/> records filtered by time range, device, and source.</summary>
    /// <param name="from">Inclusive start of the time window, or <c>null</c> for no lower bound.</param>
    /// <param name="to">Inclusive end of the time window, or <c>null</c> for no upper bound.</param>
    /// <param name="device">Optional device identifier filter.</param>
    /// <param name="source">Optional data source filter.</param>
    /// <param name="limit">Maximum number of records to return (default 100).</param>
    /// <param name="offset">Number of records to skip for pagination (default 0).</param>
    /// <param name="descending">When <c>true</c>, results are ordered newest-first (default).</param>
    new Task<IEnumerable<PumpSnapshot>> GetAsync(DateTime? from, DateTime? to, string? device, string? source, int limit = 100, int offset = 0, bool descending = true, CancellationToken ct = default);

    /// <summary>Retrieve <see cref="PumpSnapshot"/> records matching any of the given correlation IDs.</summary>
    /// <param name="correlationIds">Correlation IDs to match.</param>
    Task<IEnumerable<PumpSnapshot>> GetByCorrelationIdsAsync(IEnumerable<Guid> correlationIds, CancellationToken ct = default);

    /// <summary>
    /// <see cref="PumpIobPoint"/> projections within a time window, ordered oldest-first, as
    /// <see cref="IApsSnapshotRepository.GetIobCobPointsAsync"/> reads APS snapshots.
    /// </summary>
    /// <param name="from">Inclusive start of the time window.</param>
    /// <param name="to">Inclusive end of the time window.</param>
    Task<IReadOnlyList<PumpIobPoint>> GetIobPointsAsync(DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// The snapshots from <paramref name="from"/> through <paramref name="through"/>, with those at the latest
    /// date before <paramref name="from"/> and at the first date after <paramref name="through"/>, in one query:
    /// the snapshots at the latest date strictly before any instant in the window, and at the first date after
    /// any, are among them. Given <paramref name="storedBy"/>, only the snapshots the server stored by then are
    /// read.
    /// </summary>
    /// <remarks>Reads past the caller's history clamp, as <see cref="GetByIdsPastClampAsync"/> does.</remarks>
    Task<IReadOnlyList<PumpSnapshot>> GetTimelineAsync(
        DateTime from, DateTime through, DateTime? storedBy = null, CancellationToken ct = default);

    /// <summary>
    /// The first snapshot that says the pump is not suspended dated after each of <paramref name="after"/>,
    /// other than those of <paramref name="except"/>, in one query. Given <paramref name="storedBy"/>, only the
    /// snapshots the server stored by then are read.
    /// </summary>
    /// <remarks>Reads past the caller's history clamp, as <see cref="GetByIdsPastClampAsync"/> does.</remarks>
    Task<IReadOnlyList<PumpSnapshot>> GetFirstDeliveringAfterAsync(
        IReadOnlyCollection<DateTime> after, IReadOnlyCollection<Guid> except, DateTime? storedBy = null,
        CancellationToken ct = default);

    /// <summary>
    /// The snapshots that say whether the pump is suspended (<see cref="PumpSnapshot.Suspended"/> is set) at the
    /// latest such date before <paramref name="before"/> and at the first such date after <paramref name="after"/>,
    /// each read only when given. Given <paramref name="storedBy"/>, only the snapshots the server stored by then
    /// are read.
    /// </summary>
    /// <remarks>Reads past the caller's history clamp, as <see cref="GetByIdsPastClampAsync"/> does.</remarks>
    Task<IReadOnlyList<PumpSnapshot>> GetNearestReportingAsync(
        DateTime? before, DateTime? after, DateTime? storedBy = null, CancellationToken ct = default);

    /// <summary>
    /// The first snapshot dated after <paramref name="reportedAt"/>, when a snapshot was dated and stored after
    /// <paramref name="expiresAt"/> and none between <paramref name="reportedAt"/> and that one says whether the
    /// pump is suspended; null otherwise. That one may say so itself. Given <paramref name="storedBy"/>, only the
    /// snapshots the server stored by then are read.
    /// </summary>
    /// <remarks>
    /// Stored too, so a snapshot its source dated ahead does not count before that time has passed.
    /// Reads past the caller's history clamp, as <see cref="GetByIdsPastClampAsync"/> does.
    /// </remarks>
    Task<PumpSnapshot?> GetFirstOfSilenceAsync(
        DateTime reportedAt, DateTime expiresAt, DateTime? storedBy = null, CancellationToken ct = default);

    /// <summary>
    /// The first snapshot that says the pump is suspended dated from <paramref name="from"/> on and, when given, before
    /// <paramref name="before"/>.
    /// </summary>
    /// <remarks>Reads past the caller's history clamp, as <see cref="GetByIdsPastClampAsync"/> does.</remarks>
    Task<PumpSnapshot?> GetFirstSuspendedAsync(DateTime from, DateTime? before, CancellationToken ct = default);

    /// <summary>
    /// The dates and ids of the snapshots that say the pump is suspended dated through <paramref name="through"/> and after the
    /// newest before it that says the pump delivers. Given <paramref name="storedBy"/>, only the snapshots the server
    /// stored by then are read.
    /// </summary>
    /// <remarks>Reads past the caller's history clamp, as <see cref="GetByIdsPastClampAsync"/> does.</remarks>
    Task<IReadOnlyList<(DateTime At, Guid Id)>> GetSuspendedRunAsync(
        DateTime through, DateTime? storedBy = null, CancellationToken ct = default);

    /// <summary>
    /// As <see cref="IV4Repository{T}.GetByIdsAsync"/>, with those the caller's history clamp hides: a fold decides
    /// what it writes from them and answers none.
    /// </summary>
    Task<IReadOnlyList<PumpSnapshot>> GetByIdsPastClampAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    /// <summary>
    /// The first <paramref name="count"/> snapshots after <paramref name="after"/>, a date and a row id, dated through
    /// <paramref name="through"/>, by date then id. Given <paramref name="storedBy"/>, only the snapshots the server
    /// stored by then are read.
    /// </summary>
    /// <remarks>Reads past the caller's history clamp, as <see cref="GetByIdsPastClampAsync"/> does.</remarks>
    Task<IReadOnlyList<PumpSnapshot>> GetPageAfterAsync(
        (DateTime At, Guid Id) after, DateTime through, int count, DateTime? storedBy = null, CancellationToken ct = default);

    /// <summary>
    /// What the snapshots dated from <paramref name="from"/> through <paramref name="through"/> say of a suspension, by date
    /// then id: their id, date, arrival, pump clock and <see cref="PumpSnapshot.Suspended"/>, and nothing else. Given
    /// <paramref name="storedBy"/>, only the snapshots the server stored by then are read.
    /// </summary>
    /// <remarks>Reads past the caller's history clamp, as <see cref="GetByIdsPastClampAsync"/> does.</remarks>
    Task<IReadOnlyList<PumpSnapshot>> GetReportsAsync(
        DateTime from, DateTime through, DateTime? storedBy = null, CancellationToken ct = default);

    /// <summary>
    /// The snapshots dated from <paramref name="from"/> on that were stored after <paramref name="storedAfter"/>,
    /// in the order the server stored them, then by date and id: the first <paramref name="count"/>, and every
    /// other stored at the instant the last of them was, which one save stored with it.
    /// </summary>
    Task<IReadOnlyList<StoredArrival>> GetArrivalsAsync(
        DateTime from, DateTime? storedAfter, int count, CancellationToken ct = default);

    /// <summary>
    /// The ids of the snapshots dated from <paramref name="from"/> on and stored after
    /// <paramref name="storedAfter"/> and by <paramref name="storedThrough"/> that may change the pump's
    /// suspension or pump mode: those with no snapshot dated before them, and those with a snapshot at the latest
    /// date before theirs that was stored after them or whose pump mode, where theirs is set, is not theirs. For
    /// the suspension each is compared with the snapshots at the latest date before it that say whether the pump
    /// is suspended, whichever device sent them: it is among these when one of those was stored after it, when it
    /// says something else, and when they say suspended and it says suspended after they expired, as the one that
    /// expires them, after one that does not say, or stored after a snapshot dated later: a suspension that expired can
    /// then open again, or a delivering one stored before it can end what it reports. One that does not say is among
    /// these when they say suspended and it is the first after them, or the first dated and stored more than
    /// <paramref name="expiry"/> after them, which expires them.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetStateChangesAsync(
        DateTime from, DateTime? storedAfter, DateTime storedThrough, TimeSpan expiry, CancellationToken ct = default);

    /// <summary>
    /// The earliest date of the snapshots from <paramref name="dataSource"/> with a pump clock that
    /// <paramref name="matches"/> holds true for, given the snapshot's date and its clock; null when none does.
    /// </summary>
    Task<DateTime?> FindFirstByClockAsync(
        string dataSource, Func<DateTime, string, bool> matches, CancellationToken ct = default);

    /// <summary>
    /// Reads the first <paramref name="count"/> snapshots from <paramref name="dataSource"/> with a pump clock
    /// and a row id after <paramref name="afterId"/>, by row id, and writes back the pump clock and the
    /// additional properties of each that <paramref name="correct"/> returns a snapshot for. Nothing else of a
    /// snapshot is written. The writes are the system's, and stamp each row as updated.
    /// </summary>
    /// <returns>The row id of the last snapshot read, null when there were fewer than <paramref name="count"/>,
    /// and how many were written.</returns>
    Task<(Guid? LastId, int Written)> CorrectClocksAsync(
        string dataSource, Guid afterId, int count, Func<PumpSnapshot, PumpSnapshot?> correct,
        CancellationToken ct = default);

    /// <summary>
    /// Returns the latest <see cref="PumpSnapshot"/> for the current tenant, or <c>null</c>
    /// if none exists.
    /// </summary>
    /// <remarks>
    /// Uses inclusive <c>&lt;=</c> comparison so callers can pin replay to a specific timestamp.
    /// Use <see cref="GetTimelineAsync"/> for strict-prior transition detection.
    /// </remarks>
    /// <param name="asOf">When non-null, restricts to snapshots with <c>Timestamp &lt;= asOf</c>;
    /// when <c>null</c>, returns the absolute latest.</param>
    Task<PumpSnapshot?> GetLatestAsync(DateTime? asOf, CancellationToken ct = default);

    /// <summary>
    /// The latest <see cref="PumpSnapshot"/> that is not a reservoir level a person typed in, or
    /// <c>null</c> if none exists.
    /// </summary>
    /// <param name="asOf"><inheritdoc cref="GetLatestAsync" path="/param[@name='asOf']"/></param>
    Task<PumpSnapshot?> GetLatestFromPumpAsync(DateTime? asOf, CancellationToken ct = default);

    /// <summary>
    /// Returns the timestamp of the most recent <see cref="PumpSnapshot"/> for the current tenant,
    /// optionally scoped to a single connector data source, or <c>null</c> if none is at or before
    /// <paramref name="notAfter"/>. When <paramref name="source"/> is non-null, only snapshots with a matching
    /// <see cref="PumpSnapshot.DataSource"/> are considered.
    /// </summary>
    /// <param name="source">Optional connector data source filter.</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="ct">Cancels the read.</param>
    Task<DateTime?> GetLatestTimestampAsync(string? source, DateTime notAfter, CancellationToken ct = default);
}
