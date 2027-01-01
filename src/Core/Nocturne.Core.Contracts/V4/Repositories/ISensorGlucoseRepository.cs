using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Projections;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="SensorGlucose"/> records representing continuous glucose monitor (CGM) readings.
/// </summary>
/// <remarks>
/// This is the V4 native store for CGM data. Legacy V1/V2/V3 SGV entries are projected into this
/// repository so that statistics and chart services have a single source of truth.
/// </remarks>
/// <seealso cref="SensorGlucose"/>
/// <seealso cref="IBGCheckRepository"/>
/// <seealso cref="ICalibrationRepository"/>
/// <seealso cref="IV4Repository{T}"/>
public interface ISensorGlucoseRepository
    : ILegacyKeyedRepository<SensorGlucose>, IDeviceAttributedRepository<SensorGlucose>,
      ISyncKeyedRepository<SensorGlucose>, IMovableRecordRepository<SensorGlucose>
{
    /// <summary>
    /// The page <see cref="IV4Repository{T}.GetAsync"/> describes, of readings attributed to the registered
    /// <see cref="PatientDevice"/> <paramref name="patientDeviceId"/> only when it is given, and of the concurrent
    /// streams <paramref name="streams"/> names. Read one device with <see cref="GlucoseStreams.All"/>, so its own
    /// series is whole. <paramref name="afterTimestamp"/> and <paramref name="afterId"/>, given together, are those
    /// of the last row of the page before, and the page starts after that row instead of at
    /// <paramref name="offset"/>.
    /// </summary>
    Task<IEnumerable<SensorGlucose>> GetAsync(
        DateTime? from,
        DateTime? to,
        string? device,
        string? source,
        int limit = 100,
        int offset = 0,
        bool descending = true,
        DateTime? afterTimestamp = null,
        Guid? afterId = null,
        CancellationToken ct = default,
        Guid? patientDeviceId = null,
        GlucoseStreams streams = GlucoseStreams.All
    );

    /// <summary>
    /// Count the readings <see cref="GetAsync"/> pages through for the same filters.
    /// </summary>
    Task<int> CountAsync(
        DateTime? from,
        DateTime? to,
        string? device,
        string? source,
        Guid? patientDeviceId,
        GlucoseStreams streams = GlucoseStreams.All,
        CancellationToken ct = default
    );

    /// <summary>
    /// <see cref="GetAsync"/> over the canonical stream (by default), with the untrusted readings
    /// (<see cref="SensorGlucoseQualityRules.IsTrusted"/>) left out before the limit: the readings a
    /// current value, a delta or a recent-readings list may show, as the live feed delivers them.
    /// </summary>
    Task<IEnumerable<SensorGlucose>> GetTrustedAsync(
        DateTime? from, DateTime? to, int limit, int offset, bool descending, CancellationToken ct = default,
        string? source = null, GlucoseStreams streams = GlucoseStreams.Canonical);

    /// <summary>
    /// The newest reading with a usable value (<see cref="SensorGlucoseQualityRules.HasUsableValue"/>)
    /// timestamped in [<paramref name="from"/>, <paramref name="to"/>], or null.
    /// </summary>
    Task<SensorGlucose?> GetLatestUsableAsync(
        DateTime from, DateTime to, string? source, GlucoseStreams streams, CancellationToken ct = default);

    /// <summary>
    /// The newest reading of one registered device with a usable value timestamped in [<paramref name="from"/>,
    /// <paramref name="to"/>], or null. A reading of a bucket its stream lost and a copy deduplication hides count, since
    /// both show that the device sends. With no <paramref name="source"/>, ephemeral sources
    /// (<see cref="Nocturne.Core.Constants.DataSources.IsEphemeral"/>) are left out.
    /// </summary>
    Task<SensorGlucose?> GetLatestUsableOfDeviceAsync(
        Guid patientDeviceId, DateTime from, DateTime to, string? source, CancellationToken ct = default);

    /// <summary>Every reading <see cref="GetLatestUsableOfDeviceAsync"/> chooses among, newest first.</summary>
    Task<IReadOnlyList<SensorGlucose>> GetUsableOfDeviceAsync(
        Guid patientDeviceId, DateTime from, DateTime to, string? source, CancellationToken ct = default);

    /// <summary>
    /// Counts the readings <see cref="GetTrustedAsync"/> pages through with its default source and
    /// streams: every source, the canonical stream.
    /// </summary>
    Task<int> CountTrustedAsync(DateTime? from, DateTime? to, CancellationToken ct = default);

    /// <summary>
    /// When each reading of the canonical stream with a usable value (<see cref="SensorGlucoseQualityRules.HasUsableValue"/>)
    /// was taken, in no order.
    /// </summary>
    Task<IReadOnlyList<DateTime>> GetUsableTimesAsync(DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>When the oldest reading <see cref="GetUsableTimesAsync"/> would give was taken, or null without one.</summary>
    Task<DateTime?> GetFirstUsableTimeAsync(CancellationToken ct = default);

    /// <summary>
    /// When each reading of <paramref name="source"/> in [<paramref name="from"/>, <paramref name="to"/>] was taken, in
    /// no order. Those a person deleted count, so that a copy of one is not stored in its place; those the system
    /// deleted do not.
    /// </summary>
    Task<IReadOnlyList<DateTime>> GetHeldTimesAsync(
        string source, DateTime from, DateTime to, CancellationToken ct = default);

    Task<int> IV4Repository<SensorGlucose>.CountAsync(
        DateTime? from, DateTime? to, string? device, string? source, CancellationToken ct)
        => CountAsync(from, to, device, source, patientDeviceId: null, ct: ct);

    /// <summary>
    /// How many readings <see cref="GetForEntriesAsync"/> pages through for the same window, source and
    /// <paramref name="streams"/>.
    /// </summary>
    Task<int> CountForEntriesAsync(
        DateTime? from, DateTime? to, string? source, GlucoseStreams streams, CancellationToken ct = default);

    /// <summary>
    /// Partial readings for statistics only; these must not be returned as raw records or projected
    /// into legacy entries. Includes the per-reading UTC offset. Leaves out, before the limit, the readings
    /// statistics do not use (<see cref="SensorGlucoseQualityRules.CountsInStatistics"/>) and those under a
    /// <see cref="StateSpanCategory.DataExclusion"/> span, for every <see cref="GlucoseStreams"/>, one
    /// device's own series included.
    /// </summary>
    Task<IEnumerable<SensorGlucose>> GetForAnalyticsAsync(
        DateTime? from, DateTime? to, string? device, string? source,
        int limit = 100, int offset = 0, bool descending = true,
        DateTime? afterTimestamp = null, Guid? afterId = null,
        CancellationToken ct = default, Guid? patientDeviceId = null,
        GlucoseStreams streams = GlucoseStreams.All);

    /// <summary>
    /// Partial readings for <see cref="EntryProjection.FromSensorGlucose"/> and the other readers that
    /// cannot show <see cref="SensorGlucose.Quality"/>; omitted V4 fields must not leak into raw record
    /// responses. Untrusted readings (<see cref="SensorGlucoseQualityRules.IsTrusted"/>) are left out
    /// before the limit. A duplicate group is served as <see cref="GetServedForEntriesAsync"/> serves it.
    /// </summary>
    Task<IEnumerable<SensorGlucose>> GetForEntriesAsync(
        DateTime? from, DateTime? to, string? device, string? source,
        int limit = 100, int offset = 0, bool descending = true,
        DateTime? afterTimestamp = null, Guid? afterId = null,
        CancellationToken ct = default, Guid? patientDeviceId = null,
        GlucoseStreams streams = GlucoseStreams.All);

    /// <summary>
    /// <see cref="GetForEntriesAsync"/> ordered by the reading's value, then by time in the same
    /// direction, so a page is the lowest or highest readings rather than the oldest or newest.
    /// </summary>
    Task<IEnumerable<SensorGlucose>> GetForEntriesByValueAsync(
        DateTime? from, DateTime? to, string? source, int limit, int offset, bool descending,
        CancellationToken ct = default, GlucoseStreams streams = GlucoseStreams.All);

    /// <summary>
    /// <see cref="GetForEntriesAsync"/>, or with <paramref name="orderByValue"/>
    /// <see cref="GetForEntriesByValueAsync"/>, over the rows stored deleted as well as the live ones, a
    /// deleted one flagged. A deleted reading is listed whichever stream it was, as
    /// <see cref="GetCanonicalModifiedSinceAsync"/> lists it; a deleted copy another copy stands in for
    /// is not. An untrusted reading is listed as deleted.
    /// </summary>
    Task<IReadOnlyList<HistoryRecord<SensorGlucose>>> GetForEntriesIncludingDeletedAsync(
        DateTime? from, DateTime? to, string? source, int limit, int offset, bool descending, bool orderByValue,
        GlucoseStreams streams, CancellationToken ct = default);

    /// <summary>
    /// The visible readings in [<paramref name="from"/>, <paramref name="to"/>] of every stream that
    /// statistics use (<see cref="GetForAnalyticsAsync"/>), counted per registered
    /// device, a null device counting the unattributed ones.
    /// </summary>
    Task<IReadOnlyList<(Guid? PatientDeviceId, int Count)>> CountByPatientDeviceAsync(
        DateTime from, DateTime to, Guid? patientDeviceId = null, CancellationToken ct = default);

    /// <summary>
    /// <see cref="ILegacyKeyedRepository{TRecord}.GetModifiedSinceAsync"/> over the canonical stream: a
    /// live reading another stream's reading outranks in its bucket is left out unless it is untrusted,
    /// and a deleted one is not.
    /// An untrusted reading (<see cref="SensorGlucoseQualityRules.IsTrusted"/>) is
    /// delivered as deleted: a sync client can't see the quality field, and it may hold the reading
    /// from before backfill marked it.
    /// </summary>
    Task<IReadOnlyList<HistoryRecord<SensorGlucose>>> GetCanonicalModifiedSinceAsync(
        long cursorMills, int limit, CancellationToken ct = default);

    /// <summary>
    /// The duplicate group <paramref name="reading"/> is the primary or the served identity of, as the
    /// legacy entries serve it: its primary, filled from its other live copies, with
    /// <see cref="IV4Record.LegacyId"/> the id the group is served under
    /// (<see cref="EntryProjection.ServedId"/> of its earliest-arrived live member). Null when the
    /// reading is in no such group. <paramref name="reading"/> is left as it is stored, since an edit is written onto it.
    /// </summary>
    Task<SensorGlucose?> GetServedForEntriesAsync(SensorGlucose reading, CancellationToken ct = default);

    /// <summary>
    /// The id of the reading a by-id read, update or delete naming the reading <paramref name="id"/>
    /// reaches when it is another: the primary of the duplicate group served under its identity.
    /// </summary>
    Task<Guid?> GetServedPrimaryIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Recomputes which stream every bucket of the tenant's history shows, writing only readings whose
    /// stored decision is out of date. A reading the walk makes canonical has its modified stamp moved
    /// when <paramref name="stampPromoted"/>, or when the tenant's <see cref="RecomputeStreamsRequestedJob"/>
    /// is due or held, so a modified-since reader is sent it.
    /// </summary>
    /// <returns>The number of readings whose decision changed.</returns>
    Task<int> RecomputeStreamsAsync(bool stampPromoted, CancellationToken ct = default);

    /// <summary>The <c>job_ledger</c> name of the per-tenant daily job that runs <see cref="RecomputeStreamsAsync"/> with stamping.</summary>
    const string RecomputeStreamsJob = "glucose-stream-recompute";

    /// <summary>The <c>job_ledger</c> name of the on-request job a person's change asks for, which runs <see cref="RecomputeStreamsAsync"/> with stamping.</summary>
    const string RecomputeStreamsRequestedJob = "glucose-stream-recompute-requested";

    /// <summary>The <c>job_ledger</c> name of the on-request job a repair asks for, which runs <see cref="RecomputeStreamsAsync"/> without stamping.</summary>
    const string RecomputeStreamsRepairJob = "glucose-stream-recompute-repair";

    /// <summary>Retrieve all <see cref="SensorGlucose"/> records sharing the same correlation identifier.</summary>
    Task<IEnumerable<SensorGlucose>> GetByCorrelationIdAsync(
        Guid correlationId,
        CancellationToken ct = default
    );

    /// <summary>
    /// Raw-storage duplicate probe for upload idempotency: returns the newest stored reading from
    /// <paramref name="device"/>, or from any device when it is null, in [<paramref name="from"/>,
    /// <paramref name="to"/>), or <c>null</c>.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="GetAsync(DateTime?, DateTime?, string?, string?, int, int, bool, DateTime?, Guid?, CancellationToken, Guid?, GlucoseStreams)"/>,
    /// this deliberately includes rows hidden from reads as non-primary cross-connector duplicates.
    /// A hidden copy still means "already stored" — when a second source re-uploads readings whose
    /// copies have all been linked non-primary, a visibility-filtered check finds nothing and the
    /// same readings are re-inserted on every upload cycle.
    /// </remarks>
    Task<SensorGlucose?> FindStoredDuplicateAsync(
        string? device, DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// Raw-storage duplicate probe for a whole upload batch: returns the stored readings in
    /// <paramref name="from"/>..<paramref name="to"/> for the given devices, newest first, so the
    /// caller can match every submitted entry in memory instead of querying per entry.
    /// </summary>
    /// <remarks>
    /// Same raw semantics as
    /// <see cref="FindStoredDuplicateAsync(string?, DateTime, DateTime, CancellationToken)"/>:
    /// non-primary duplicate copies are included, and the ordering (timestamp then id, both
    /// descending) is the one the single-entry probe resolves ties by, so scanning the returned
    /// list in order and taking the first match reproduces its result exactly.
    /// </remarks>
    /// <param name="devices">Device identifiers to include, or <c>null</c> for every device
    /// (required when any submitted entry has no device, since such an entry matches any).</param>
    /// <param name="from">Inclusive start of the time range.</param>
    /// <param name="to">Exclusive end of the time range.</param>
    /// <param name="limit">Maximum rows to return. A caller that needs to know whether the range
    /// held more than it can use should ask for one row more than that.</param>
    /// <param name="ct">Stops the read.</param>
    Task<IReadOnlyList<SensorGlucose>> FindStoredDuplicateCandidatesAsync(
        IReadOnlyCollection<string>? devices, DateTime from, DateTime to, int limit,
        CancellationToken ct = default);

    /// <summary>
    /// Retrieve the timestamp of the most recently stored <see cref="SensorGlucose"/> reading, optionally scoped to a data source.
    /// </summary>
    /// <remarks>Used by connectors to determine the last sync time and avoid re-fetching already-stored data.</remarks>
    /// <param name="source">Optional data source filter. Pass <c>null</c> to search across all sources.</param>
    /// <returns>The latest reading timestamp, or <c>null</c> if none is at or before <paramref name="notAfter"/>.</returns>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="ct">Cancels the read.</param>
    Task<DateTime?> GetLatestTimestampAsync(string? source, DateTime notAfter, CancellationToken ct = default);

    /// <summary>
    /// The timestamp of the oldest stored <see cref="SensorGlucose"/> of the data source <paramref name="source"/>,
    /// or of all sources when it is null.
    /// </summary>
    /// <returns>The oldest reading timestamp, or <c>null</c> if no records exist.</returns>
    Task<DateTime?> GetOldestTimestampAsync(string? source = null, CancellationToken ct = default);

    /// <summary>
    /// Soft-deletes every <see cref="SensorGlucose"/> record <paramref name="selector"/> names, under its
    /// <see cref="RecordSelector.Scope"/>.
    /// </summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteAsync(RecordSelector selector, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Lists distinct <c>(DataSource, Device)</c> combinations among unattributed readings
    /// (<c>PatientDeviceId == null</c>) newer than <paramref name="since"/>, with a reading count and
    /// last-seen timestamp per combination. Drives the "discovered sources" device-registration UI.
    /// </summary>
    Task<IReadOnlyList<DiscoveredSource>> GetDiscoveredSourcesAsync(DateTime since, CancellationToken ct = default);

    /// <summary>
    /// Soft-deletes every <see cref="SensorGlucose"/> in [<paramref name="from"/>, <paramref name="to"/>], where a
    /// null bound is open.
    /// </summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteByTimeRangeAsync(DateTime? from, DateTime? to, WriteOrigin origin, CancellationToken ct = default);

    Task<int> DeleteByClientIdOrTimestampAsync(string clientId, DateTime timestamp, Guid? onlyId, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>Soft-deletes every <see cref="SensorGlucose"/> record whose time is one of <paramref name="instants"/>, at least one.</summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteAtInstantsAsync(IReadOnlyCollection<DateTime> instants, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Every live reading with a usable value (<see cref="SensorGlucoseQualityRules.HasUsableValue"/>)
    /// attributed to <paramref name="patientDeviceId"/> in [<paramref name="from"/>, <paramref name="to"/>],
    /// oldest first, carrying only <see cref="V4RecordBase.Timestamp"/>, <see cref="V4RecordBase.UtcOffset"/>
    /// and <see cref="V4RecordBase.DataSource"/>. A sensor that uploads while it warms up so leaves the
    /// same gap as a silent one. Unlike the other reads it includes the copies
    /// deduplication hides behind another source's primary: the attributed copy of a reading need not
    /// be the one that is shown, and the device's own series must not lose it.
    /// </summary>
    Task<IReadOnlyList<SensorGlucose>> GetAttributedReadingTimesAsync(
        Guid patientDeviceId, DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// The newest live reading of <paramref name="reading"/>'s stream
    /// (<see cref="CanonicalGlucoseStream.StreamKey"/>) and data source (a null and an empty one
    /// being the same) with a glucose value, timestamped in
    /// [<paramref name="since"/>, the reading's timestamp]. Unlike the canonical reads it includes
    /// non-primary duplicate copies and readings of a stream that lost its bucket, but never a copy
    /// in the reading's own duplicate group, which is the same reading and not an earlier one.
    /// </summary>
    Task<SensorGlucose?> GetStreamPredecessorAsync(
        SensorGlucose reading, DateTime since, CancellationToken ct = default);

    /// <summary>
    /// Every live reading of <paramref name="newest"/>'s stream and data source with a glucose value,
    /// timestamped in [<paramref name="since"/>, the newest reading's timestamp], oldest first, chosen
    /// as <see cref="GetStreamPredecessorAsync"/> chooses: non-primary duplicate copies and readings of
    /// a stream that lost its bucket are in it, a copy in the newest reading's own duplicate group is
    /// not, and the newest reading itself is. Each comes with the primary of its duplicate group when
    /// it is a non-primary copy, so copies of one reading can be told apart from readings.
    /// </summary>
    Task<IReadOnlyList<(SensorGlucose Reading, Guid? DuplicateOf)>> GetStreamSeriesAsync(
        SensorGlucose newest, DateTime since, CancellationToken ct = default);

    /// <summary>
    /// The first arrival of every stream the tenant ever stored a reading from: the earliest
    /// <c>sys_created_at</c> per writer, data source and device, in one grouped read. It is read with
    /// the member history clamp lifted, since it feeds only the classification of readings as live
    /// arrivals or imported history (docs/alerts/engine-semantics.md §8) and no row of it reaches the
    /// caller, but for an instant inside the caller's own window.
    /// </summary>
    Task<IEnumerable<GlucoseStreamArrival>> GetStreamFirstArrivalsAsync(CancellationToken ct = default);

    /// <summary>
    /// The readings dated in [<paramref name="from"/>, <paramref name="to"/>], each with the writer,
    /// data source and device it came with.
    /// </summary>
    Task<IEnumerable<GlucoseStreamReading>> GetStreamReadingsAsync(
        DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// Every live reading with a glucose value dated in [<paramref name="from"/>, <paramref name="to"/>), in no
    /// order, the copies a canonical read hides included, each with its arrival.
    /// </summary>
    Task<IReadOnlyList<GlucoseArrival>> GetArrivalsAsync(DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// The live readings in [<paramref name="from"/>, <paramref name="to"/>] a
    /// <see cref="GlucoseStreams.Canonical"/> read leaves out (non-primary duplicate copies and
    /// readings of a stream that lost its bucket), oldest first, keyset-paged on (timestamp, id).
    /// <c>DuplicateOf</c> is the primary of the row's duplicate group when the row is a
    /// non-primary copy, else null.
    /// </summary>
    Task<IReadOnlyList<(SensorGlucose Reading, Guid? DuplicateOf)>> GetHiddenAsync(
        DateTime from, DateTime to, int limit, DateTime? afterTimestamp, Guid? afterId,
        CancellationToken ct = default);
}
