using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.DeviceStatuses;

/// <summary>
/// Domain service for legacy <see cref="DeviceStatus"/> documents, which are stored as V4 snapshots
/// and read back as the documents they were decomposed from.
/// </summary>
public interface IDeviceStatusService
{
    /// <summary>
    /// A page of the statuses <paramref name="find"/> matches, newest first or, when
    /// <paramref name="descending"/> is <c>false</c>, the oldest first, evaluated as legacy
    /// Nightscout evaluates it.
    /// </summary>
    /// <param name="find">Parsed with <see cref="FindQuery.ParseDeviceStatus"/>.</param>
    /// <param name="count">The most statuses to return.</param>
    /// <param name="skip">How many matches to pass over first.</param>
    /// <param name="cancellationToken">Stops the read.</param>
    /// <param name="descending">Whether the newest come first.</param>
    /// <param name="sort">
    /// <see cref="ReadSortField.SrvModified"/> orders by modification stamp when the find is empty or
    /// only bounds <c>srvModified</c> from below; any other field orders by time.
    /// </param>
    Task<IReadOnlyList<DeviceStatus>> GetDeviceStatusesAsync(
        FindQuery find, int count, int skip, CancellationToken cancellationToken,
        bool descending = true, ReadSortField sort = ReadSortField.Time);

    /// <summary>The number of statuses <see cref="GetDeviceStatusesAsync"/> pages through.</summary>
    Task<long> CountDeviceStatusesAsync(FindQuery find, CancellationToken cancellationToken);

    /// <summary>The status <paramref name="id"/> names: its stored id, or the ObjectId its wire form carries.</summary>
    Task<DeviceStatus?> GetDeviceStatusByIdAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="GetDeviceStatusByIdAsync"/> for the id of an upload, which mostly names no status yet. It does not
    /// find a status by the ObjectId a text id is served as, since that lookup hashes every stored id
    /// (<see cref="SettleServedIdsAsync"/>).
    /// </summary>
    Task<DeviceStatus?> GetDeviceStatusByUploadedIdAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Gives each of the uploaded <paramref name="statuses"/> whose id is the ObjectId a stored text id is served as
    /// that stored id. <see cref="CreateDeviceStatusesAsync"/> does so itself for an upload; a caller that looks the
    /// upload up before the create settles it first.
    /// </summary>
    Task SettleServedIdsAsync(IReadOnlyList<DeviceStatus> statuses, CancellationToken cancellationToken);

    /// <summary>
    /// Statuses modified after <paramref name="lastModified"/> (Unix milliseconds), for the v3
    /// history endpoint. A deleted status reads with <c>isValid: false</c>.
    /// </summary>
    Task<IEnumerable<DeviceStatus>> GetDeviceStatusesModifiedSinceAsync(
        long lastModified, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Whether storing <paramref name="status"/> writes an APS, pump or uploader snapshot, the rows
    /// that hold a device status under its legacy id. A status carrying none of them leaves nothing a
    /// later lookup by id can find.
    /// </summary>
    bool HasLegacyKeyedSnapshot(DeviceStatus status);

    /// <summary>
    /// Stores each status in turn and announces each one that wrote a record, as reads serve it. A batch
    /// that ends early, cancelled or failed, still announces the statuses it wrote.
    /// </summary>
    /// <remarks>
    /// Every <see cref="WriteOrigin.Live"/> write is announced: to clients as created, and to the event sinks
    /// as created or, for a status already stored, as updated.
    /// </remarks>
    /// <param name="statuses">The statuses to store, in the order given.</param>
    /// <param name="source">The connector the statuses came from, or <c>null</c> for an upload.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="cancellationToken">
    /// Stops the writes; the statuses already written stay, and are announced.
    /// </param>
    /// <returns>
    /// The statuses as reads serve them, or as given when not announced, carrying how many of their
    /// records were not written because the user had deleted them.
    /// </returns>
    Task<BulkWrite<DeviceStatus>> CreateDeviceStatusesAsync(
        IReadOnlyList<DeviceStatus> statuses,
        string? source = null,
        WriteOrigin origin = WriteOrigin.Live,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a batch of statuses imported from another Nightscout, or generated as sample data, as a
    /// backfill that announces nothing. The stored snapshots are stamped with <paramref name="source"/>,
    /// which may be null.
    /// </summary>
    Task<DecompositionResult> ImportDeviceStatusesAsync(
        IReadOnlyList<DeviceStatus> statuses, string? source, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a batch of statuses generated as seeded sample history, none of them stored yet, as a
    /// backfill that announces nothing: each is decomposed as <see cref="ImportDeviceStatusesAsync"/>
    /// decomposes it and its rows inserted with one bulk create a table, with no lookup of a stored record
    /// to update. The APS snapshots are stamped closed-loop as an import stamps them, but the
    /// <see cref="StateSpanCategory.PumpMode"/> spans are left unfolded: once every batch is in, the caller
    /// replays the returned pump snapshots oldest first (<see cref="ReplayPumpModesAsync"/>), so batches
    /// written out of time order fold as uploads in order would. Uploads and imports do not use it. The
    /// stored snapshots are stamped with <paramref name="source"/>, which may be null.
    /// </summary>
    /// <returns>The time and id of each pump snapshot written.</returns>
    /// <exception cref="ArgumentException">
    /// A status carries an override or was sent with <c>isValid: false</c>, which settle against stored records.
    /// </exception>
    Task<IReadOnlyList<(DateTime At, Guid Id)>> ImportSeededDeviceStatusesAsync(
        IReadOnlyList<DeviceStatus> statuses, string? source, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the stored status <paramref name="id"/> names with <paramref name="status"/>, as a
    /// legacy v3 PUT replaces the whole document: a section it omits is removed.
    /// </summary>
    /// <returns>The replaced status as reads serve it, or <c>null</c> when none is stored under the id.</returns>
    Task<DeviceStatus?> ReplaceDeviceStatusAsync(
        string id, DeviceStatus status, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the stored status each of <paramref name="statuses"/> names, as
    /// <see cref="ReplaceDeviceStatusAsync"/> does, with the document its source serves now. One that names no
    /// stored status is not written. <paramref name="origin"/> says whether the write is live, and so announced, or a
    /// backfill import.
    /// </summary>
    Task RewriteFromUpstreamAsync(
        IReadOnlyList<DeviceStatus> statuses, WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// The earliest of <paramref name="from"/> and the dates of the stored pump snapshots that opened a
    /// <see cref="StateSpanCategory.PumpMode"/> span starting from <paramref name="from"/> through
    /// <paramref name="through"/>: where the snapshots the pump-mode fold read for those spans start.
    /// </summary>
    Task<DateTime> PumpSuspensionWindowStartAsync(
        DateTime from, DateTime through, CancellationToken cancellationToken = default);

    /// <summary>
    /// The stored pump snapshots dated from <paramref name="from"/> on, those dated ahead of now included,
    /// as <see cref="IPumpSnapshotRepository.GetArrivalsAsync"/> pages them.
    /// </summary>
    Task<IReadOnlyList<StoredArrival>> GetPumpSuspensionInputsAsync(
        DateTime from, DateTime? storedAfter, int count, CancellationToken cancellationToken = default);

    /// <summary>
    /// Folds the stored pump snapshots <paramref name="snapshotIds"/> names into the
    /// <see cref="StateSpanCategory.PumpMode"/> spans again as one upload, as their decomposition folded
    /// them, each against a prior stored by the time the upload was, and writes what changed.
    /// </summary>
    /// <param name="snapshotIds">The ids of the snapshots.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="moveEndsWithStarts">
    /// Whether the end a replaced row had moves by as much as the span's start moved from that row's, as
    /// <see cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.KeepPumpModeSpanEndsAsync"/> moves it.
    /// </param>
    /// <param name="rebuilt">
    /// Given by a rebuild, the spans it reset: what the fold makes is written in one transaction, with what the rows
    /// replaced held (<see cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.WriteRefoldedPumpModeSpansAsync"/>).
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The keys of the spans the fold opened.</returns>
    Task<IReadOnlySet<string>> ReplayPumpModesAsync(
        IReadOnlyCollection<Guid> snapshotIds, WriteOrigin origin, bool moveEndsWithStarts = false,
        Nocturne.Core.Contracts.Repositories.PumpFoldSpans? rebuilt = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The stored pump snapshots dated from <paramref name="from"/> on and stored after
    /// <paramref name="storedAfter"/> and by <paramref name="storedThrough"/> that
    /// <see cref="ReplayPumpModesAsync"/> may open or end a span for. It writes nothing for the others, but for a
    /// <see cref="StoredArrival.Delivering"/> one while a suspension a snapshot opened is open.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetPumpModeTransitionsAsync(
        DateTime from, DateTime? storedAfter, DateTime storedThrough, CancellationToken cancellationToken = default);

    /// <summary>
    /// The date of the first pump snapshot from the CareLink connector whose pump clock is stored as CareLink
    /// sends it, the pump's wall clock without the pump's offset, with that offset; null when none is.
    /// </summary>
    Task<(DateTime At, TimeSpan Offset)?> FindFirstMisdatedCareLinkClockAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the pump clock and pump IOB time of each misdated snapshot among the first <paramref name="count"/>
    /// pump snapshots from the CareLink connector after <paramref name="after"/> (the first when null), by date, as the connector writes them now: the instant they name, in the pump's offset.
    /// </summary>
    /// <returns>The last snapshot read, null when there were fewer than <paramref name="count"/>,
    /// and how many were written.</returns>
    Task<((DateTime At, Guid Id)? Last, int Written)> CorrectCareLinkClocksAsync(
        (DateTime At, Guid Id)? after, int count, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the stored status <paramref name="id"/> names, for a person or a client, and the copy of it that
    /// write-back sent upstream.
    /// </summary>
    /// <returns>Whether a status was deleted.</returns>
    Task<bool> DeleteDeviceStatusAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="DeleteDeviceStatusAsync"/>, for a delete that no person asked for, such as a cleanup or a sweep of
    /// what a source no longer has: it stays here, and upstream keeps its copy. The pump suspensions stay as they are, or a
    /// cleanup of old statuses would change the basal totals of their time.
    /// </summary>
    Task<bool> DeleteDeviceStatusHereAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>The deleted snapshots and extras <paramref name="id"/> names, under any key a read by id resolves.</summary>
    Task<IReadOnlyList<StoredTombstone>> GetDeviceStatusTombstonesAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// What an erasure of the deleted status <paramref name="id"/> takes: its
    /// <see cref="GetDeviceStatusTombstonesAsync"/>, and the deleted override spans stored under its key that hold
    /// only what the status sent.
    /// </summary>
    Task<IReadOnlyList<StoredTombstone>> GetErasableRowsAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the statuses <paramref name="find"/> matches, at most
    /// <see cref="GetDeviceStatusesAsync"/>'s first 10,000, as legacy Nightscout caps a bulk delete.
    /// </summary>
    /// <returns>The number of statuses deleted.</returns>
    Task<long> DeleteDeviceStatusesAsync(FindQuery find, CancellationToken cancellationToken = default);
}
