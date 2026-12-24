using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="DeviceEvent"/> records representing pump and CGM lifecycle events
/// (e.g., site changes, sensor inserts, reservoir fills, and low-reservoir alerts).
/// </summary>
/// <remarks>
/// Device events are used by statistics services to correlate site-change timing with glucose patterns.
/// The <c>GetLatestByEventTypeAsync</c> methods provide efficient lookups for the most recent
/// site change or sensor insertion without fetching the full event history.
/// </remarks>
/// <seealso cref="DeviceEvent"/>
/// <seealso cref="DeviceEventType"/>
/// <seealso cref="IV4Repository{T}"/>
public interface IDeviceEventRepository : ILegacyKeyedRepository<DeviceEvent>, IDeviceAttributionWriter, ISyncKeyedRepository<DeviceEvent>, IRepeatableCreateRepository<DeviceEvent>, IPersonEditedRepository
{
    /// <summary>
    /// Returns unattributed events (<c>PatientDeviceId == null</c>) of the given types within the time
    /// window, newest first, capped at <paramref name="limit"/>. Unlike the other device-attributed
    /// types, one table holds both sensor- and pump-originated events, so back-stamping must narrow to
    /// the types the registering device's category can own.
    /// </summary>
    Task<IReadOnlyList<DeviceEvent>> GetUnattributedAsync(
        DateTime? from,
        DateTime? to,
        IReadOnlyCollection<DeviceEventType> eventTypes,
        int limit,
        CancellationToken ct = default);

    /// <summary>
    /// Retrieve a page of <see cref="DeviceEvent"/> records filtered by time range, device, source, and origin.
    /// </summary>
    /// <param name="from">Inclusive start of the time window, or <c>null</c> for no lower bound.</param>
    /// <param name="to">Inclusive end of the time window, or <c>null</c> for no upper bound.</param>
    /// <param name="device">Optional device identifier filter.</param>
    /// <param name="source">Optional data source filter.</param>
    /// <param name="limit">Maximum number of records to return (default 100).</param>
    /// <param name="offset">Number of records to skip for pagination (default 0).</param>
    /// <param name="descending">When <c>true</c>, results are ordered newest-first (default).</param>
    /// <param name="patientDeviceId">Optional filter restricting results to events linked to a single
    /// registered <see cref="PatientDevice"/>.</param>
    /// <param name="eventTypes">Optional filter restricting results to events of any of these types.
    /// <c>null</c> or empty matches every type.</param>
    Task<IEnumerable<DeviceEvent>> GetAsync(
        DateTime? from,
        DateTime? to,
        string? device,
        string? source,
        int limit = 100,
        int offset = 0,
        bool descending = true,
        Guid? patientDeviceId = null,
        IReadOnlyCollection<DeviceEventType>? eventTypes = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Count the events the extended <see cref="GetAsync(DateTime?, DateTime?, string?, string?, int, int, bool, Guid?, IReadOnlyCollection{DeviceEventType}?, CancellationToken)"/>
    /// pages through for the same filters.
    /// </summary>
    Task<int> CountAsync(
        DateTime? from,
        DateTime? to,
        string? device,
        string? source,
        Guid? patientDeviceId,
        IReadOnlyCollection<DeviceEventType>? eventTypes,
        CancellationToken ct = default
    );

    // Explicit base-interface bridges, delegating to the extended overloads
    Task<IEnumerable<DeviceEvent>> IV4Repository<DeviceEvent>.GetAsync(
        DateTime? from, DateTime? to, string? device, string? source,
        int limit, int offset, bool descending, CancellationToken ct)
        => GetAsync(from, to, device, source, limit, offset, descending, patientDeviceId: null, eventTypes: null, ct: ct);

    Task<int> IV4Repository<DeviceEvent>.CountAsync(
        DateTime? from, DateTime? to, string? device, string? source, CancellationToken ct)
        => CountAsync(from, to, device, source, patientDeviceId: null, eventTypes: null, ct: ct);

    /// <summary>Delete <see cref="DeviceEvent"/> records matching the given data source and sync identifier.</summary>
    /// <param name="dataSource">The external data source name.</param>
    /// <param name="syncIdentifier">The external sync identifier (e.g., UUID from the uploading system).</param>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteBySyncIdentifierAsync(string dataSource, string syncIdentifier, WriteOrigin origin, CancellationToken ct = default);

    /// <inheritdoc cref="IBolusRepository.WithdrawBySyncIdentifierAsync"/>
    Task<int> WithdrawBySyncIdentifierAsync(string dataSource, string syncIdentifier, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Every live event of <paramref name="eventTypes"/> in [<paramref name="from"/>, <paramref name="to"/>),
    /// oldest first, including the copies deduplication hides behind another source's primary.
    /// </summary>
    Task<IReadOnlyList<DeviceEvent>> GetAllCopiesAsync(
        DateTime from, DateTime to, IReadOnlyCollection<DeviceEventType> eventTypes, CancellationToken ct = default);

    /// <summary>
    /// The sensor starts the sensor session inference wrote in [<paramref name="from"/>, <paramref name="to"/>),
    /// oldest first, including those hidden while the tenant has sensor change detection turned off.
    /// Only the inference reads these, to withdraw them.
    /// </summary>
    Task<IReadOnlyList<DeviceEvent>> GetInferredSessionStartsAsync(
        DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// Makes the hidden mark of the tenant's inferred session events agree with
    /// <paramref name="hidden"/>, which is whether sensor change detection is off. The settings write
    /// keeps it so; this repairs a tenant whose rows predate the mark.
    /// </summary>
    /// <returns>The number of rows whose mark changed.</returns>
    Task<int> SetInferredSessionStartsHiddenAsync(bool hidden, CancellationToken ct = default);

    /// <summary>
    /// <see cref="IPumpSnapshotRepository.GetArrivalsAsync"/> for the events of <paramref name="eventTypes"/> the
    /// pump-suspension fold may read (<see cref="PumpSuspensionEvents.Reads"/>), which carry a legacy id, the copies
    /// deduplication hides included.
    /// </summary>
    Task<IReadOnlyList<StoredArrival>> GetKeyedArrivalsAsync(
        DateTime from, DateTime? storedAfter, IReadOnlyCollection<DeviceEventType> eventTypes, int count,
        CancellationToken ct = default);

    /// <summary>
    /// The events <see cref="GetKeyedArrivalsAsync"/> reads dated from <paramref name="from"/> through
    /// <paramref name="through"/>, with those at the first date after <paramref name="through"/>, in one query:
    /// the events at the first date after any instant in the window are among them. Given
    /// <paramref name="storedBy"/>, only the events the server stored by then are read.
    /// </summary>
    /// <remarks>Reads past the caller's history clamp, as <see cref="GetByLegacyIdsPastClampAsync"/> does.</remarks>
    Task<IReadOnlyList<DeviceEvent>> GetKeyedTimelineAsync(
        DateTime from, DateTime through, IReadOnlyCollection<DeviceEventType> eventTypes, DateTime? storedBy = null,
        CancellationToken ct = default);

    /// <summary>
    /// The first event of <paramref name="eventType"/> that <see cref="GetKeyedArrivalsAsync"/> reads dated
    /// after each of <paramref name="after"/>, other than those of <paramref name="except"/>, in one query. Given
    /// <paramref name="storedBy"/>, only the events the server stored by then are read.
    /// </summary>
    /// <remarks>Reads past the caller's history clamp, as <see cref="GetByLegacyIdsPastClampAsync"/> does.</remarks>
    Task<IReadOnlyList<DeviceEvent>> GetFirstKeyedAfterAsync(
        DeviceEventType eventType, IReadOnlyCollection<DateTime> after, IReadOnlyCollection<Guid> except,
        DateTime? storedBy = null, CancellationToken ct = default);

    /// <summary>
    /// As <see cref="ILegacyKeyedRepository{TRecord}.GetByLegacyIdsAsync"/>, with those the caller's history clamp
    /// hides: a fold decides what it writes from them and answers none.
    /// </summary>
    Task<IReadOnlyList<DeviceEvent>> GetByLegacyIdsPastClampAsync(IEnumerable<string> legacyIds, CancellationToken ct = default);

    /// <summary>
    /// Runs the reactions a live delete through this repository runs, for one that went around it: the
    /// <paramref name="deleted"/> events, then the copies <paramref name="promoted"/> in their place.
    /// </summary>
    /// <param name="deleted">The ids of the events the delete took.</param>
    /// <param name="promoted">The ids of the live copies it made their group's primary.</param>
    /// <param name="ct">Cancels the operation.</param>
    Task ReactToDeleteAsync(
        IReadOnlyCollection<Guid> deleted, IReadOnlyCollection<Guid> promoted, CancellationToken ct = default);

    /// <summary>
    /// The first <paramref name="limit"/> events of <paramref name="eventTypes"/> in [<paramref name="from"/>,
    /// <paramref name="to"/>), oldest first, the copies deduplication hides left out as <see cref="GetAsync"/> leaves them.
    /// </summary>
    Task<IReadOnlyList<DeviceEvent>> GetOfTypesAsync(
        DateTime from, DateTime to, IReadOnlyCollection<DeviceEventType> eventTypes, int limit, CancellationToken ct = default);

    /// <summary>
    /// The events of <paramref name="eventTypes"/> in [<paramref name="from"/>, <paramref name="to"/>)
    /// that the user deleted, oldest first.
    /// </summary>
    Task<IReadOnlyList<DeviceEvent>> GetUserDeletedAsync(
        DateTime from, DateTime to, IReadOnlyCollection<DeviceEventType> eventTypes, CancellationToken ct = default);

    /// <summary>
    /// Retrieve the timestamp of the most recently stored <see cref="DeviceEvent"/> whose time no person changed, optionally
    /// scoped to a data source.
    /// </summary>
    /// <remarks>
    /// Used by connectors to resume per-source sync without re-fetching already-stored data. When a person moved
    /// every record of the source, <see cref="IPersonEditedRepository.GetMovedResumePointAsync"/> stands in.
    /// </remarks>
    /// <param name="source">Optional data source filter. Pass <c>null</c> to search across all sources.</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="ct">Cancels the read.</param>
    Task<DateTime?> GetLatestTimestampAsync(string? source, DateTime notAfter, CancellationToken ct = default);

    /// <summary>Retrieve all <see cref="DeviceEvent"/> records sharing the same correlation identifier.</summary>
    /// <param name="correlationId">Correlation ID linking related records.</param>
    Task<IEnumerable<DeviceEvent>> GetByCorrelationIdAsync(
        Guid correlationId,
        CancellationToken ct = default
    );

    /// <summary>
    /// Retrieve the most recent <see cref="DeviceEvent"/> of the specified <see cref="DeviceEventType"/>,
    /// optionally pinned to a historical instant.
    /// </summary>
    /// <param name="eventType">The <see cref="DeviceEventType"/> to search for (e.g., site change).</param>
    /// <param name="asOf">When non-null, restricts to events with <c>Timestamp &lt;= asOf</c>; powers
    /// replay's <c>site_age</c> / <c>sensor_age</c> reconstruction. <c>null</c> returns the
    /// absolute latest.</param>
    /// <returns>The most recent matching event, or <c>null</c> if none exists.</returns>
    Task<DeviceEvent?> GetLatestByEventTypeAsync(DeviceEventType eventType, DateTime? asOf, CancellationToken ct = default);

    /// <summary>Convenience overload returning the absolute latest event of the given type.</summary>
    Task<DeviceEvent?> GetLatestByEventTypeAsync(DeviceEventType eventType, CancellationToken ct = default)
        => GetLatestByEventTypeAsync(eventType, asOf: null, ct);

    /// <summary>
    /// As <see cref="GetLatestByEventTypeAsync(DeviceEventType, DateTime?, CancellationToken)"/>, for the
    /// most recent event of any of <paramref name="eventTypes"/>.
    /// </summary>
    Task<DeviceEvent?> GetLatestOfAnyTypeAsync(
        IReadOnlyCollection<DeviceEventType> eventTypes, DateTime? asOf, CancellationToken ct = default);

    /// <summary>
    /// Retrieve the most recent <see cref="DeviceEvent"/> matching any of the specified <see cref="DeviceEventType"/> values.
    /// Of a duplicate group only its survivor is read.
    /// </summary>
    /// <param name="eventTypes">Array of <see cref="DeviceEventType"/> values to search for.</param>
    /// <param name="patientDeviceId">Optional filter restricting the search to events linked to a single
    /// registered patient device. Pass <c>null</c> to search tenant-wide.</param>
    /// <returns>The most recent matching event, or <c>null</c> if none exists.</returns>
    Task<DeviceEvent?> GetLatestByEventTypesAsync(
        DeviceEventType[] eventTypes,
        Guid? patientDeviceId = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// As <see cref="GetLatestByEventTypesAsync(DeviceEventType[], Guid?, CancellationToken)"/>, of the events
    /// dated at or before <paramref name="asOf"/>.
    /// </summary>
    Task<DeviceEvent?> GetLatestByEventTypesAsync(
        DeviceEventType[] eventTypes,
        Guid? patientDeviceId,
        DateTime? asOf,
        CancellationToken ct = default
    );

    /// <summary>
    /// The number of <see cref="DeviceEvent"/> records of any of <paramref name="eventTypes"/> dated at or
    /// after <paramref name="since"/>, counted as
    /// <see cref="GetLatestByEventTypesAsync(DeviceEventType[], Guid?, CancellationToken)"/> reads them.
    /// </summary>
    Task<int> CountByEventTypesSinceAsync(
        DeviceEventType[] eventTypes,
        DateTime since,
        CancellationToken ct = default
    );

    /// <summary>
    /// <paramref name="ids"/> with the other copies of the same events deduplication linked them to, deleted ones
    /// included: those a delete or a restore of one takes with it.
    /// </summary>
    Task<IReadOnlyList<Guid>> WithCopiesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);
}
