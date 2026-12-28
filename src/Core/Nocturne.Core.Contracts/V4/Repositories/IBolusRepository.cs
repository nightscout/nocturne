using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="Bolus"/> records representing delivered insulin doses.
/// </summary>
/// <remarks>
/// Extends <see cref="IV4Repository{T}"/> with bolus-specific filtering by <see cref="BolusKind"/>.
/// </remarks>
/// <seealso cref="Bolus"/>
/// <seealso cref="BolusKind"/>
/// <seealso cref="IBolusCalculationRepository"/>
/// <seealso cref="IV4Repository{T}"/>
public interface IBolusRepository
    : ILegacyKeyedRepository<Bolus>, IDeviceAttributedRepository<Bolus>, ISyncKeyedRepository<Bolus>, IRepeatableCreateRepository<Bolus>, IPersonEditedRepository
{
    /// <summary>
    /// The page <see cref="IV4Repository{T}.GetAsync"/> describes, of boluses of <paramref name="kind"/> only when
    /// it is given. <paramref name="afterTimestamp"/> and <paramref name="afterId"/>, given together, are those of
    /// the last row of the page before, and the page starts after that row instead of at <paramref name="offset"/>.
    /// </summary>
    Task<IEnumerable<Bolus>> GetAsync(
        DateTime? from,
        DateTime? to,
        string? device,
        string? source,
        int limit = 100,
        int offset = 0,
        bool descending = true,
        BolusKind? kind = null,
        DateTime? afterTimestamp = null,
        Guid? afterId = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// When each <see cref="BolusKind.Algorithm"/> bolus in [<paramref name="from"/>, <paramref name="to"/>] was given,
    /// oldest first, of <paramref name="dataSources"/> or of all when null.
    /// </summary>
    Task<IEnumerable<DateTime>> GetAlgorithmTimesAsync(
        DateTime from, DateTime to, IReadOnlyCollection<string>? dataSources, CancellationToken ct = default);

    /// <summary>
    /// Each <see cref="Nocturne.Core.Models.V4.BolusType.Square"/> or <see cref="Nocturne.Core.Models.V4.BolusType.Dual"/> bolus that started before
    /// <paramref name="at"/> and still ran then, oldest first.
    /// </summary>
    Task<IEnumerable<Bolus>> GetExtendedRunningAtAsync(DateTime at, CancellationToken ct = default);

    /// <summary>
    /// Each <see cref="Nocturne.Core.Models.V4.BolusType.Square"/> or <see cref="Nocturne.Core.Models.V4.BolusType.Dual"/> bolus that started in
    /// [<paramref name="from"/>, <paramref name="to"/>], oldest first, whether or not its length is known.
    /// </summary>
    Task<IEnumerable<Bolus>> GetExtendedStartedWithinAsync(DateTime from, DateTime to, CancellationToken ct = default);

    // Explicit base-interface bridge — delegates to the extended overload
    Task<IEnumerable<Bolus>> IV4Repository<Bolus>.GetAsync(
        DateTime? from, DateTime? to, string? device, string? source,
        int limit, int offset, bool descending, CancellationToken ct)
        => GetAsync(from, to, device, source, limit, offset, descending, null, null, null, ct);

    /// <summary>
    /// Delete <see cref="Bolus"/> records matching the given data source and sync identifier (the uploading
    /// system's own, such as a UUID).
    /// </summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteBySyncIdentifierAsync(string dataSource, string syncIdentifier, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Delete only <paramref name="dataSource"/>'s own record under <paramref name="syncIdentifier"/>.
    /// Unlike <see cref="DeleteBySyncIdentifierAsync"/>, which takes every copy deduplication linked
    /// to it, a copy another source reported survives and becomes its group's primary.
    /// </summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> WithdrawBySyncIdentifierAsync(string dataSource, string syncIdentifier, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Soft-deletes <paramref name="row"/> of <paramref name="dataSource"/> when it is live, still holds the insulin it was
    /// read with and has not got its first edit of a person since. A copy another source reported becomes its group's primary.
    /// </summary>
    /// <returns>Whether it was deleted.</returns>
    Task<bool> DeleteUnchangedAsync(string dataSource, Bolus row, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Retrieve the timestamp of the most recently stored <see cref="Bolus"/> whose time no person changed, optionally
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

    /// <summary>Every <see cref="Bolus"/> sharing one of <paramref name="correlationIds"/>, in one query.</summary>
    Task<IEnumerable<Bolus>> GetByCorrelationIdsAsync(
        IEnumerable<Guid> correlationIds,
        CancellationToken ct = default
    );

    /// <summary>
    /// <see cref="GetByCorrelationIdsAsync"/> without the copies whose shown record has the same correlation id, so that
    /// each dose of a meal is there once.
    /// </summary>
    Task<IEnumerable<Bolus>> GetMealDosesAsync(
        IEnumerable<Guid> correlationIds,
        CancellationToken ct = default
    );

    /// <summary><see cref="GetByCorrelationIdsAsync"/>, with whether each record is a hidden copy.</summary>
    Task<IEnumerable<CorrelatedRecord<Bolus>>> GetCorrelatedAsync(
        IEnumerable<Guid> correlationIds,
        CancellationToken ct = default
    );

    /// <summary>
    /// Retrieve all <see cref="Bolus"/> records sharing the same correlation identifier, which links a bolus to its
    /// wizard calculation or meal.
    /// </summary>
    Task<IEnumerable<Bolus>> GetByCorrelationIdAsync(
        Guid correlationId,
        CancellationToken ct = default
    );

    /// <summary>
    /// The correlation identifier of the live bolus holding <paramref name="dataSource"/> and
    /// <paramref name="syncIdentifier"/>, or null when none does or it carries none. The bolus is
    /// found whether or not the caller's history clamp shows it, as the sync-key upsert finds it.
    /// </summary>
    Task<SyncKeyCorrelation?> GetCorrelationIdBySyncKeyAsync(
        string dataSource,
        string syncIdentifier,
        CancellationToken ct = default
    );

    /// <summary>
    /// Every live bolus sharing one of <paramref name="correlationIds"/>, in one query, whether or not the caller's
    /// history clamp shows it. They decide only whose the carbs of their group are, and are never answered.
    /// </summary>
    Task<IEnumerable<StoredGroupBolus>> GetGroupBolusesAsync(
        IEnumerable<Guid> correlationIds,
        CancellationToken ct = default
    );

    /// <summary>
    /// The group that the system-deleted bolus each of <paramref name="ids"/> names was in, by that id, when live carbs
    /// are left in it: the latest deleted one. An id names a bolus by its legacy id, its own id, or the prefix of its own id
    /// that reads serve. A group the caller's history clamp hides is read too, and is never answered.
    /// </summary>
    Task<IReadOnlyDictionary<string, DeletedBolusGroup>> GetDeletedGroupsWithCarbsAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken ct = default
    );
}

/// <summary>A live bolus of a correlation group, with the grant that wrote it (<see cref="StoredCarbIntake"/>).</summary>
public sealed record StoredGroupBolus(Guid Id, Guid CorrelationId, string? LegacyId, string? DataSource, Guid? WriterGrantId);

/// <summary>
/// The group a deleted bolus was in, when it was given, and whether the system deleted carbs of that group with it.
/// </summary>
public sealed record DeletedBolusGroup(Guid CorrelationId, DateTime Timestamp, bool CarbsDeleted);

/// <summary>
/// The correlation id a stored bolus holds, and whether the caller's history clamp hides the bolus. The
/// id of a hidden bolus is not the caller's to read: it may only be written onto the bolus's group.
/// </summary>
public sealed record SyncKeyCorrelation(Guid CorrelationId, bool Hidden);
