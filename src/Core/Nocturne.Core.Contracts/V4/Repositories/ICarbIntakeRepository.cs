using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="CarbIntake"/> records representing carbohydrate consumption events.
/// </summary>
/// <remarks>
/// Carb intake records are produced natively by the Nocturne v4 meal submission flow, or projected
/// from legacy V1/V2/V3 treatment records.
/// </remarks>
/// <seealso cref="CarbIntake"/>
/// <seealso cref="IBolusRepository"/>
/// <seealso cref="IV4Repository{T}"/>
public interface ICarbIntakeRepository
    : ILegacyKeyedRepository<CarbIntake>, ISyncKeyedRepository<CarbIntake>, IRepeatableCreateRepository<CarbIntake>, IPersonEditedRepository,
        ICopyNamingRepository<CarbIntake>
{
    /// <summary>
    /// The page <see cref="IV4Repository{T}.GetAsync"/> describes. <paramref name="afterTimestamp"/> and
    /// <paramref name="afterId"/>, given together, are those of the last row of the page before, and the page
    /// starts after that row instead of at <paramref name="offset"/>.
    /// </summary>
    Task<IEnumerable<CarbIntake>> GetAsync(
        DateTime? from,
        DateTime? to,
        string? device,
        string? source,
        int limit = 100,
        int offset = 0,
        bool descending = true,
        DateTime? afterTimestamp = null,
        Guid? afterId = null,
        CancellationToken ct = default
    );

    // Explicit base-interface bridge — delegates to the extended overload
    Task<IEnumerable<CarbIntake>> IV4Repository<CarbIntake>.GetAsync(
        DateTime? from, DateTime? to, string? device, string? source,
        int limit, int offset, bool descending, CancellationToken ct)
        => GetAsync(from, to, device, source, limit, offset, descending, null, null, ct);

    /// <summary>
    /// Delete <see cref="CarbIntake"/> records matching the given data source and sync identifier (the uploading
    /// system's own, such as a UUID).
    /// </summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteBySyncIdentifierAsync(string dataSource, string syncIdentifier, WriteOrigin origin, CancellationToken ct = default);

    /// <inheritdoc cref="IBolusRepository.WithdrawBySyncIdentifierAsync"/>
    Task<int> WithdrawBySyncIdentifierAsync(string dataSource, string syncIdentifier, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Soft-deletes <paramref name="row"/> of <paramref name="dataSource"/> when it is live, still holds the carbs it was
    /// read with, has not got its first edit of a person since and has no food line. A copy another source reported becomes its group's primary.
    /// </summary>
    /// <returns>Whether it was deleted.</returns>
    Task<bool> DeleteUnchangedAsync(string dataSource, CarbIntake row, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Retrieve the timestamp of the most recently stored <see cref="CarbIntake"/> whose time no person changed, optionally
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

    /// <summary>
    /// Retrieve all <see cref="CarbIntake"/> records sharing the same correlation identifier, which links a carb
    /// entry to its bolus or meal.
    /// </summary>
    Task<IEnumerable<CarbIntake>> GetByCorrelationIdAsync(
        Guid correlationId,
        CancellationToken ct = default
    );

    /// <summary>Every <see cref="CarbIntake"/> sharing one of <paramref name="correlationIds"/>, in one query.</summary>
    Task<IEnumerable<CarbIntake>> GetByCorrelationIdsAsync(
        IEnumerable<Guid> correlationIds,
        CancellationToken ct = default
    );

    /// <summary><see cref="GetByCorrelationIdsAsync"/>, with whether each record is a hidden copy.</summary>
    Task<IEnumerable<CorrelatedRecord<CarbIntake>>> GetCorrelatedAsync(
        IEnumerable<Guid> correlationIds,
        CancellationToken ct = default
    );

    /// <summary>
    /// Every <see cref="CarbIntake"/> sharing one of <paramref name="correlationIds"/>, in one query, whether or
    /// not the caller's history clamp shows it. They decide only which stored carbs a re-sent meal updates or
    /// drops, and are never answered.
    /// </summary>
    Task<IEnumerable<StoredCarbIntake>> GetGroupCarbsAsync(
        IEnumerable<Guid> correlationIds,
        CancellationToken ct = default
    );

    /// <summary>
    /// Writes each sent intake onto the stored row its id names, a meal half of
    /// <see cref="GetGroupCarbsAsync"/>. The row keeps its legacy id, sync key, source and group, and takes the
    /// sent legacy id only when it has none. One the caller's history clamp hides is answered as sent, under the
    /// row's id.
    /// </summary>
    Task<BulkWrite<CarbIntake>> UpdateMealHalvesAsync(
        IReadOnlyList<(Guid Id, CarbIntake Sent)> halves,
        WriteOrigin origin,
        CancellationToken ct = default
    );

    /// <summary>
    /// The carbs that <paramref name="source"/> gave in [<paramref name="from"/>, <paramref name="to"/>] and a person deleted,
    /// with the time and amount the source gave. Only for a source that can hold one entry several times
    /// (<see cref="MatchCriteria.RepeatableAt"/>): there are none of any other.
    /// </summary>
    /// <remarks>
    /// Left out are a record that is stored again under its legacy id, and one that a person changed first when the audit log no
    /// longer says what it was.
    /// </remarks>
    Task<IReadOnlyList<DeletedCarbs>> GetDeletedByPersonAsync(
        string source, DateTime from, DateTime to, TimeSpan sameMeal, CancellationToken ct = default);

    /// <summary>
    /// The intakes of more than zero carbs timestamped in [<paramref name="from"/>, <paramref name="to"/>],
    /// newest first, from the demo source only when <paramref name="demo"/> is set and from every other
    /// source otherwise. Rows flagged as duplicates are included, but one entry that its source holds several
    /// times is in a meal once; an intake a connector wrote for one of its own food logs
    /// (<see cref="Nocturne.Core.Constants.FoodLogCarbs"/>) is not.
    /// </summary>
    Task<IReadOnlyList<CarbIntake>> GetMealCandidatesAsync(
        DateTime from,
        DateTime to,
        bool demo,
        CancellationToken ct = default
    );

    /// <summary>
    /// The window read of <see cref="ILegacyKeyedRepository{T}.GetIncludingDeletedAsync"/>, without the rows
    /// stored deleted unless <paramref name="includeDeleted"/>, over the intakes a loop may read: every intake
    /// but a food log's that <see cref="Nocturne.Core.Constants.FoodLogCarbs"/> holds back.
    /// </summary>
    Task<IReadOnlyList<HistoryRecord<CarbIntake>>> GetServedToLoopsAsync(
        DateTime? from, DateTime? to, int limit, bool descending, bool includeDeleted, CancellationToken ct = default);

    /// <summary>
    /// The live intakes of <paramref name="dataSource"/> whose sync identifier starts with
    /// <paramref name="syncIdentifierPrefix"/>, oldest first, at most <paramref name="limit"/>. Rows flagged
    /// as duplicates are included, so a writer removing what it wrote finds the copies a duplicate group hides.
    /// </summary>
    Task<IReadOnlyList<CarbIntake>> GetWrittenByAsync(
        string dataSource,
        string syncIdentifierPrefix,
        int limit,
        CancellationToken ct = default
    );

    /// <summary>
    /// As <see cref="GetWrittenByAsync(string, string, int, CancellationToken)"/>, for the intakes whose sync
    /// identifier also ends with <paramref name="syncIdentifierSuffix"/>.
    /// </summary>
    Task<IReadOnlyList<CarbIntake>> GetWrittenByAsync(
        string dataSource,
        string syncIdentifierPrefix,
        string syncIdentifierSuffix,
        int limit,
        CancellationToken ct = default);

    /// <summary>
    /// Deletes the live intakes of <paramref name="dataSource"/> among <paramref name="ids"/>, for the writer
    /// that stored them, and broadcasts their delete. Another source's intake is never deleted: a copy
    /// deduplication linked to a deleted intake is promoted in its place.
    /// </summary>
    /// <returns>Number of intakes deleted.</returns>
    Task<int> DeleteWrittenAsync(
        string dataSource,
        IReadOnlyCollection<Guid> ids,
        WriteOrigin origin,
        CancellationToken ct = default
    );

    /// <summary>
    /// Records, for the caller's actor, that a removal they asked for deleted <paramref name="count"/>
    /// intakes under <paramref name="scope"/>, when <see cref="DeleteWrittenAsync"/> ran system-attributed.
    /// </summary>
    Task RecordRemovalAsync(int count, string scope, CancellationToken ct = default);

    /// <summary>
    /// Stores <paramref name="held"/>, a food log's intake under its held key
    /// (<see cref="Nocturne.Core.Constants.FoodLogCarbs.Held"/>), in place of the served one
    /// <paramref name="servedId"/>, in one transaction: the served row is deleted as the system, and its food lines
    /// and the food entries matched to it go to the held one. A held intake a person deleted before does not refuse
    /// it, since the log is live.
    /// </summary>
    /// <returns>The held intake, or null with nothing written when the served one is not live any more: deleted, or held by another edit.</returns>
    Task<CarbIntake?> HoldFoodLogAsync(Guid servedId, CarbIntake held, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// For each of <paramref name="ids"/>, as clients send them, that names the served intake of a food log
    /// <see cref="HoldFoodLogAsync"/> replaced: the intake that is held in its place now.
    /// </summary>
    Task<IReadOnlyDictionary<string, ReplacedFoodLog>> GetReplacedFoodLogsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <summary>
    /// The key, time and grams of every live intake <paramref name="dataSource"/> stored under a legacy id, also of one
    /// that a duplicate group hides.
    /// </summary>
    Task<IReadOnlyList<KeyedCarbs>> GetKeyedCarbsAsync(string dataSource, CancellationToken ct = default);

    /// <summary>
    /// Gives the food lines of the intake <paramref name="fromId"/>, and the food entries matched to it, to the intake
    /// <paramref name="toId"/>, which holds the same carbs.
    /// </summary>
    /// <param name="fromId">The intake that has the foods.</param>
    /// <param name="toId">The intake that gets them.</param>
    /// <param name="foods">The foods to give, or null for all.</param>
    /// <param name="ct">Cancels the write.</param>
    Task HandOverFoodsAsync(Guid fromId, Guid toId, IReadOnlyCollection<MealFood>? foods = null, CancellationToken ct = default);

    /// <summary>
    /// The foods of deleted intakes of <paramref name="dataSource"/> that an intake it stored again can have: one of the
    /// same time and carbs, stored after the delete, that has no food yet. A food whose intake has none goes to one of
    /// its own carbs at that time, for a source that gives a meal as one intake in one way and each of its foods in another.
    /// </summary>
    /// <remarks>
    /// The foods of an intake that a person deleted stay with it. Of several intakes of one time and carbs each gets
    /// the foods of one.
    /// </remarks>
    Task<IReadOnlyList<FoodHandOver>> FindFoodHandOversAsync(string dataSource, CancellationToken ct = default);

    /// <summary>
    /// Has the food entries that are still matched to a deleted intake of <paramref name="dataSource"/> wait for a match
    /// again, without the food lines they had there. For when no intake of it can come back. Those of an intake that a
    /// person deleted stay.
    /// </summary>
    /// <returns>How many entries wait.</returns>
    Task<int> ReleaseFoodsOfDeletedAsync(string dataSource, CancellationToken ct = default);
}

/// <summary>Foods of a deleted carb intake that a live one can have.</summary>
/// <param name="From">The deleted intake.</param>
/// <param name="To">The live intake.</param>
/// <param name="Foods">The foods, or null for all those of the deleted intake.</param>
public sealed record FoodHandOver(CarbIntake From, CarbIntake To, IReadOnlyList<MealFood>? Foods);

/// <summary>A food of a carb intake.</summary>
/// <param name="LineId">Its food line.</param>
/// <param name="EntryId">The food entry it was made from, or null for none.</param>
public sealed record MealFood(Guid LineId, Guid? EntryId);

/// <summary>A served food log intake that a held one replaced.</summary>
/// <param name="Held">The held intake, or null when a person deleted it or the caller's history clamp hides it.</param>
public sealed record ReplacedFoodLog(CarbIntake? Held)
{
    /// <summary>Whether <paramref name="id"/> has a form a served food log is named by: its row's id, the prefix of it v1 serves, or its key.</summary>
    public static bool MayBeNamedBy(string id) =>
        Guid.TryParse(id, out _) || MongoObjectId.IsGuidPrefixShaped(id)
        || id.StartsWith(FoodLogCarbs.SyncIdentifierPrefix, StringComparison.Ordinal);
}

/// <summary>What <see cref="ICarbIntakeRepository.GetKeyedCarbsAsync"/> reads of an intake.</summary>
public sealed record KeyedCarbs(string LegacyId, DateTime Timestamp, double Carbs, string? SyncIdentifier = null);

/// <summary>
/// A stored carb intake, whether the caller's history clamp hides it, the grant that wrote it, which is null for a
/// connector, a background job and a signed-in person, and whether reads show another source's copy in its place.
/// </summary>
public sealed record StoredCarbIntake(CarbIntake Record, bool Hidden, Guid? WriterGrantId = null, bool IsCopy = false);

/// <summary>Carbs that a person deleted.</summary>
/// <param name="Carbs">The record, with the time and amount its source gave.</param>
/// <param name="Stayed">
/// The records of the source within the time of one meal that were stored when the person deleted these carbs and that they
/// did not delete, also when the source has dropped them since.
/// </param>
public sealed record DeletedCarbs(CarbIntake Carbs, IReadOnlyList<CarbIntake> Stayed);
