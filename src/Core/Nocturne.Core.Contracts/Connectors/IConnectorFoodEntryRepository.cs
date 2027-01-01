using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Connectors;

/// <seealso cref="IConnectorFoodEntryService"/>
public interface IConnectorFoodEntryRepository
{
    /// <returns>The matching food entry, or null if not found.</returns>
    Task<ConnectorFoodEntry?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <returns>
    /// Food entries with pending status from <paramref name="from"/> to <paramref name="to"/>, both
    /// inclusive.
    /// </returns>
    Task<IReadOnlyList<ConnectorFoodEntry>> GetPendingInTimeRangeAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default);

    /// <summary>
    /// The entries with carbs unknown or 0 g from <paramref name="from"/> to <paramref name="to"/>, both
    /// inclusive, that no meal shows: pending, dismissed, or matched with unknown carbs to a carb intake that is
    /// gone or that the food was unlinked from. Oldest first.
    /// </summary>
    Task<IReadOnlyList<ConnectorFoodEntry>> GetUnlinkedWithoutCarbsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default);

    Task<IReadOnlyList<ConnectorFoodEntry>> GetByIdsAsync(
        IEnumerable<Guid> ids,
        CancellationToken ct = default);

    /// <summary>
    /// Dismisses a pending food entry as <see cref="ConnectorFoodEntryStatus.Standalone"/> with one
    /// update conditional on it still being pending, the claim <see cref="AcceptMatchAsync"/> makes, so
    /// an entry an accept has linked is left as it is.
    /// </summary>
    /// <remarks>
    /// An entry already dismissed is <see cref="DismissMatchOutcome.AlreadyDismissed"/>. One matched or
    /// withdrawn is <see cref="DismissMatchOutcome.AlreadyResolved"/>.
    /// </remarks>
    Task<DismissMatchOutcome> DismissAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Links a pending food entry to a carb intake: claims the entry and writes
    /// <paramref name="treatmentFood"/>, whose id is that of the entry, in one transaction, so two accepts racing
    /// for one entry write one row and only the winner reports <see cref="AcceptMatchOutcome.Linked"/>.
    /// </summary>
    /// <remarks>
    /// An entry already matched to <see cref="TreatmentFood.CarbIntakeId"/> is
    /// <see cref="AcceptMatchOutcome.AlreadyLinked"/>. One matched to another carb intake or to none
    /// on record, dismissed or withdrawn is <see cref="AcceptMatchOutcome.AlreadyResolved"/>.
    /// </remarks>
    Task<AcceptMatchOutcome> AcceptMatchAsync(
        Guid foodEntryId,
        TreatmentFood treatmentFood,
        CancellationToken ct = default);

    /// <summary>
    /// Upserts the foods the imports carry and the entries that reference them in one commit, so a
    /// failure leaves neither half written.
    /// </summary>
    /// <remarks>
    /// An import with no connector source or no external entry id is skipped. A food is matched on
    /// connector source and external id. A food with unknown carbs is not stored: it names its entry, which is
    /// linked to the food when an earlier import stored it. A food the user deleted stays deleted and its entries are not
    /// linked to it; one a system sweep deleted is restored on its own row. Foods are published as written
    /// (<see cref="Events.IRecordChangePublisher"/>) after the commit when an existing one changed, since a
    /// legacy treatment is served with the name of its food. Imports of one connector source and trimmed
    /// external entry id are one entry, written from the first of them; the others, and the food they
    /// carry, are ignored. When the carbs of a matched entry become known, its food line takes them, unless a
    /// person gave the line carbs first.
    /// <para>
    /// A row under a <see cref="ConnectorFoodEntryImport.FormerExternalEntryId"/> goes to the import whose carb intake
    /// (<see cref="ConnectorFoodEntryImport.CarbIntakeLegacyId"/>) it is matched to, whatever time a person gave that,
    /// else to the import at its time. Of several it is the one with its carbs, else the first. The time of a row
    /// matched to a carb intake of the same source is that of the carb intake, since
    /// <see cref="ConnectorFoodEntry.ConsumedAt"/> may have been overwritten by another meal. A block under the former
    /// id keeps out only what was consumed before it was made.
    /// </para>
    /// </remarks>
    Task<ConnectorFoodEntryUpsert> UpsertAsync(
        IReadOnlyList<ConnectorFoodEntryImport> imports,
        CancellationToken ct = default);

    /// <summary>
    /// The external entry ids of the pending entries of <paramref name="connectorSource"/> consumed in the window
    /// and absent from <paramref name="presentExternalEntryIds"/>, which
    /// <see cref="MarkMissingAsDeletedAsync"/> would mark.
    /// </summary>
    Task<IReadOnlyList<string>> FindMissingAsync(
        string connectorSource,
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlySet<string> presentExternalEntryIds,
        CancellationToken ct = default);

    /// <summary>
    /// Marks the pending entries of <paramref name="connectorSource"/> consumed in the window, both ends
    /// inclusive, and absent from <paramref name="presentExternalEntryIds"/> as
    /// <see cref="ConnectorFoodEntryStatus.Deleted"/>, stamped <paramref name="resolvedAt"/>. Each is
    /// claimed with an update conditional on it still being pending, so an entry matched or dismissed since
    /// the read is left alone and is not returned.
    /// </summary>
    /// <returns>The ids of the entries marked.</returns>
    Task<IReadOnlyList<Guid>> MarkMissingAsDeletedAsync(
        string connectorSource,
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlySet<string> presentExternalEntryIds,
        DateTimeOffset resolvedAt,
        CancellationToken ct = default);

    /// <summary>
    /// Marks the entries of <paramref name="connectorSource"/> stored under <paramref name="externalEntryIds"/> as
    /// <see cref="MarkMissingAsDeletedAsync"/> does, for entries the source says that it deleted. Beside the pending
    /// ones it takes those matched to a carb intake that is deleted, so that one the source sends again is matched to
    /// its new carbs.
    /// </summary>
    /// <returns>The ids of the entries marked.</returns>
    Task<IReadOnlyList<Guid>> MarkDeletedAsync(
        string connectorSource,
        IReadOnlyCollection<string> externalEntryIds,
        DateTimeOffset resolvedAt,
        CancellationToken ct = default);

    /// <summary>
    /// The entries of <paramref name="connectorSource"/> consumed in <c>[from, to)</c> that are not
    /// withdrawn, whatever else their status.
    /// </summary>
    Task<IReadOnlyList<ConnectorFoodEntry>> GetBySourceConsumedInAsync(
        string connectorSource, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);

    /// <summary>
    /// The entries of <paramref name="connectorSource"/> stored under <paramref name="externalEntryIds"/>,
    /// whatever their status.
    /// </summary>
    Task<IReadOnlyList<ConnectorFoodEntry>> GetBySourceExternalIdsAsync(
        string connectorSource, IReadOnlyCollection<string> externalEntryIds, CancellationToken ct = default);

    /// <summary>
    /// Every stored entry of <paramref name="connectorSource"/> that is not
    /// <see cref="ConnectorFoodEntryStatus.Deleted"/>, by its external entry id.
    /// </summary>
    Task<IReadOnlyDictionary<string, StoredFoodEntry>> GetStoredEntriesAsync(
        string connectorSource, CancellationToken ct = default);

    /// <summary>
    /// The entries of <paramref name="connectorSource"/> among <paramref name="externalEntryIds"/> that are a
    /// food line of a carb intake that is not deleted, with the legacy id of that intake, null when it has none. An
    /// entry a person unlinked is not one. One that waits for a match after a purge is, while the meal has its line.
    /// </summary>
    Task<IReadOnlyDictionary<string, string?>> GetLinkedCarbIntakesAsync(
        string connectorSource, IReadOnlyCollection<string> externalEntryIds, CancellationToken ct = default);

    /// <summary>
    /// Those of <paramref name="externalEntryIds"/> that a new entry of <paramref name="connectorSource"/> cannot take,
    /// each with the meal name stored under it: empty for an entry stored without one, and null for an id that only a
    /// purge keeps out, whose name is gone. An entry withdrawn without a name leaves its id free, for the source to
    /// report it again.
    /// </summary>
    Task<IReadOnlyDictionary<string, string?>> GetTakenIdsAsync(
        string connectorSource, IReadOnlyCollection<string> externalEntryIds, CancellationToken ct = default);

    /// <summary>The matched entries that are food lines of the carb intakes in <paramref name="carbIntakeIds"/>, oldest first.</summary>
    Task<IReadOnlyList<ConnectorFoodEntry>> GetMatchedToAsync(
        IReadOnlyCollection<Guid> carbIntakeIds, CancellationToken ct = default);

    /// <summary>
    /// Sets the status of the entries in <paramref name="ids"/>, with <paramref name="matchedCarbIntakeId"/>
    /// as their carb intake when <paramref name="status"/> is Matched. For a connector that attributes its
    /// own entries; a person's accept goes through <see cref="AcceptMatchAsync"/>.
    /// </summary>
    Task SetResolutionAsync(
        IReadOnlyCollection<Guid> ids,
        ConnectorFoodEntryStatus status,
        Guid? matchedCarbIntakeId,
        CancellationToken ct = default);

    /// <summary>
    /// Counts the entries of <paramref name="connectorSource"/> that are not withdrawn, consumed from
    /// <paramref name="since"/> on or all of them when it is null. Null when there are none. A diary holds meals
    /// planned for later, which are in the count alone: one is neither from the last 24 hours nor the latest, which is null when there are no others.
    /// </summary>
    Task<ConnectorFoodEntryStats?> DescribeSourceAsync(
        string connectorSource, DateTime? since, DateTime last24Hours, CancellationToken ct = default);

    /// <summary>
    /// Erases every entry of <paramref name="connectorSource"/>, or those consumed from <paramref name="since"/> on. With <paramref name="keepOut"/> each
    /// leaves a block that stops a resync re-creating it; without, the source's blocks are released too.
    /// </summary>
    /// <remarks>
    /// The food line of a matched entry stays, since the person's meal has it, but for a line on a deleted carb intake that
    /// the source can store again: it brings the food with that. When the meal is still there, the entry
    /// leaves a withdrawn row with its ids, time and carbs, which names the carb intake. <see cref="UpsertAsync"/> matches
    /// the entry to it again when the source reports the entry as it was, so the person is not asked for it twice.
    /// </remarks>
    Task<ConnectorFoodEntryPurge> PurgeSourceAsync(
        string connectorSource, bool keepOut, DateTime? since = null, CancellationToken ct = default);
}

/// <summary>What a purge of a source's entries erased.</summary>
/// <param name="Count">How many entries, without those already withdrawn.</param>
/// <param name="Pending">The entries that waited for a match, which can have a suggestion.</param>
public sealed record ConnectorFoodEntryPurge(int Count, IReadOnlyList<Guid> Pending);

/// <summary>What a re-correction needs to know of an entry already stored.</summary>
/// <param name="MealName">Its meal name, empty when it has none.</param>
/// <param name="ConsumedAt">The time it is stored at, before the re-correction.</param>
public sealed record StoredFoodEntry(string MealName, DateTimeOffset ConsumedAt);

/// <summary>How many entries a source holds, and the span of their consumed times.</summary>
public sealed record ConnectorFoodEntryStats(long Count, int CountLast24Hours, DateTime? Latest, DateTime Oldest);
