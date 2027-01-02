using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// Repository port for <see cref="StateSpan"/> operations. State spans represent
/// time-bounded states such as temporary basals, profile switches, exercise sessions,
/// and other duration-based events.
/// </summary>
/// <remarks>
/// Every write takes the <see cref="WriteOrigin"/> of the work that caused it and publishes the spans it
/// created, updated and deleted with it (<see cref="Events.RecordsChanged"/>); the realtime subscriber
/// sends only <see cref="WriteOrigin.Live"/> ones. An update that moved a span to another category names
/// its old form among the deleted. Writes that change rows they do not return (supersession settling the
/// neighbours of a span, the rows a hard delete purges) announce only the spans they name, and a delete
/// of more than 500 spans names none.
/// </remarks>
/// <seealso cref="StateSpan"/>
/// <seealso cref="StateSpanCategory"/>
public interface IStateSpanRepository
{
    /// <summary>
    /// The state spans that overlap [<paramref name="from"/>, <paramref name="to"/>] (both bounds inclusive, a
    /// <c>null</c> bound being none), filtered by each non-null filter. A span with no end reaches as far as its
    /// <see cref="StateSpanLongestRun"/>. <paramref name="active"/> <c>true</c> keeps the spans with no end that are not
    /// past that run now, and <c>false</c> all others, so one of those can have no end. Newest start first unless <paramref name="descending"/> is
    /// <c>false</c>, paged by <paramref name="count"/> and <paramref name="skip"/>.
    /// </summary>
    Task<IEnumerable<StateSpan>> GetStateSpansAsync(
        StateSpanCategory? category = null,
        string? state = null,
        DateTime? from = null,
        DateTime? to = null,
        string? source = null,
        bool? active = null,
        int count = 100,
        int skip = 0,
        bool descending = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Spans of any of <paramref name="categories"/> matching the filters, as
    /// <see cref="GetStateSpansAsync"/> reads them. An empty set matches nothing.
    /// </summary>
    Task<IEnumerable<StateSpan>> GetStateSpansInCategoriesAsync(
        IReadOnlyCollection<StateSpanCategory> categories,
        string? state,
        DateTime? from,
        DateTime? to,
        string? source,
        bool? active,
        int count,
        int skip,
        bool descending,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The number of spans <see cref="GetStateSpansInCategoriesAsync"/> pages over.
    /// </summary>
    Task<int> CountStateSpansInCategoriesAsync(
        IReadOnlyCollection<StateSpanCategory> categories,
        string? state,
        DateTime? from,
        DateTime? to,
        string? source,
        bool? active,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The number of spans <see cref="GetStateSpansAsync"/> returns for the same filters, before paging.
    /// </summary>
    Task<int> CountStateSpansAsync(
        StateSpanCategory? category = null,
        string? state = null,
        DateTime? from = null,
        DateTime? to = null,
        string? source = null,
        bool? active = null,
        CancellationToken cancellationToken = default);

    /// <returns>The <see cref="StateSpan"/> if found, or <c>null</c>.</returns>
    Task<StateSpan?> GetStateSpanByIdAsync(
        string id,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates or updates a state span by its original id, as a v4 client or a connector writes one: over a
    /// row of its own source in another category it writes only its start, end and state, and it writes
    /// nothing over a row of another source it may not claim. A Nightscout pull writes as a v1 or v3 fold does
    /// (<see cref="BulkUpsertAsync"/>).
    /// </summary>
    /// <returns>The persisted <see cref="StateSpan"/>.</returns>
    /// <exception cref="V4.Repositories.RecreationBlockedException">A row of another source holds the span's original id.</exception>
    /// <exception cref="DataExclusionWithoutEndException">
    /// The write would leave a data exclusion with no end: the span is one, or a person moved the row it updates there.
    /// </exception>
    Task<StateSpan> UpsertStateSpanAsync(
        StateSpan stateSpan,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="UpsertStateSpanAsync(StateSpan, WriteOrigin, CancellationToken)"/> for a writer who may write only the
    /// categories in <paramref name="writable"/>. The stored span the original id names, deleted or not, has to be in
    /// one of them, whatever category <paramref name="stateSpan"/> asks for: it is what the write changes and answers.
    /// </summary>
    /// <exception cref="StateSpanCategoryRefusedException">The stored span is in another category.</exception>
    Task<StateSpan> UpsertStateSpanAsync(
        StateSpan stateSpan,
        IReadOnlySet<StateSpanCategory> writable,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Upserts <paramref name="stateSpans"/> by original id with one save, leaving the rows a save per span in
    /// input order would. A fold of a v1 or v3 upload writes over the row its original id names, whatever its
    /// source or category, as Nightscout does, and so does a Nightscout pull, except that a span a person moved
    /// to another category keeps it with its metadata. Any other connector's publish is weighed as
    /// <see cref="UpsertStateSpanAsync(StateSpan, WriteOrigin, CancellationToken)"/> weighs it, a span held by another source answering
    /// <see cref="StateSpanUpsert.HeldByAnotherSource"/>. A stored data exclusion is left as it is, and answers
    /// <see cref="V4.Repositories.UpsertOutcome.Unchanged"/>, where the write would leave it with no end. A stored span
    /// that is another kind of record than an upload sends is left as it is, also when it becomes one while the write runs,
    /// and answers <see cref="StateSpanUpsert.Kept"/>. One under the key of a fold (<see cref="PumpModeSpanKeys.IsOfAFold"/>)
    /// that a person moved to another category is left as it is by every writer.
    /// </summary>
    /// <returns>Per input span, what the upsert did with it.</returns>
    Task<IReadOnlyList<StateSpanUpsert>> BulkUpsertAsync(
        IEnumerable<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes each of <paramref name="stateSpans"/> onto the live row carrying its id, with one save, and settles
    /// the spans around them by the succession rule.
    /// </summary>
    /// <remarks>
    /// A span's id is its original id when it has one, as <see cref="UpdateStateSpanAsync(string, StateSpan, WriteOrigin, CancellationToken)"/> matches it. A fold ends the
    /// spans of other sources too, and hands back the source and category it read. A row that holds another by now was
    /// changed since, by a person or as another record's, and is not written: the fold's times were worked out for what
    /// it was.
    /// </remarks>
    /// <returns>
    /// Per input span, the row it updated, or <c>null</c> where no live row carries its id, that row is no longer
    /// the span the caller read, or the caller's history clamp hides it.
    /// </returns>
    Task<IReadOnlyList<StateSpan?>> UpdateStateSpansAsync(
        IReadOnlyList<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes each of <paramref name="stateSpans"/> onto the live row of a treatment's category that
    /// <paramref name="source"/> stores under its original id, as the upstream record it was built from
    /// now stands, and settles the spans around it by the succession rule, in one transaction. A row
    /// that a superseder had ended stays ended at the first span that follows it while that span starts
    /// before the row's own end, if any; otherwise the row takes the span's own end. A span no such row
    /// is stored under writes nothing. A row a person moved to another category keeps it with its metadata, and
    /// takes the start, end and state alone, as a publish over one does (<see cref="UpsertStateSpanAsync(StateSpan, WriteOrigin, CancellationToken)"/>).
    /// </summary>
    /// <returns>The original ids of the rows written.</returns>
    Task<IReadOnlyList<string>> RewriteFromUpstreamAsync(
        string source,
        IReadOnlyList<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The spans of <paramref name="category"/> still open or overlapping <paramref name="from"/>
    /// through <paramref name="through"/>, and the first <paramref name="following"/> starting after
    /// <paramref name="through"/> from each of <paramref name="followingSources"/>, in one query. A null
    /// or empty source matches every source. The spans a fold reads, so duplicate-flagged spans are included.
    /// </summary>
    Task<IReadOnlyList<StateSpan>> GetStateSpansAroundAsync(
        StateSpanCategory category,
        DateTime from,
        DateTime through,
        IReadOnlyCollection<string?> followingSources,
        int following,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The live spans stored under any of <paramref name="originalIds"/>, whatever their category and source: the rows
    /// a write of those ids lands on, so duplicate-flagged spans are included.
    /// </summary>
    Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedAsync(
        IReadOnlyCollection<string> originalIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="GetStateSpansAroundAsync"/>, the spans the caller's history clamp hides included. They decide
    /// what a fold writes and are never part of an answer.
    /// </summary>
    Task<IReadOnlyList<StateSpan>> GetStateSpansAroundPastClampAsync(
        StateSpanCategory category,
        DateTime from,
        DateTime through,
        IReadOnlyCollection<string?> followingSources,
        int following,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The live spans of <paramref name="category"/> stored under any of <paramref name="originalIds"/>, or
    /// ending at any of <paramref name="endingAt"/> and starting no earlier than the first of them, or the first
    /// suspension (<see cref="PumpModeLines"/>), open or ended, that starts after each of
    /// <paramref name="firstSuspensionAfter"/>, and in turn each one the store ended where a span read starts (it
    /// ends at the start of the span it names) that starts no earlier than the first of those ends and times, in
    /// one query. The spans a fold reads, so duplicate-flagged spans are included, except as the first suspension
    /// after a time: a duplicate starts within the dedup window of the visible span it copies, found in its place.
    /// </summary>
    Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedOrEndingAsync(
        StateSpanCategory category,
        IReadOnlyCollection<string> originalIds,
        IReadOnlyCollection<DateTime> endingAt,
        IReadOnlyCollection<DateTime> firstSuspensionAfter,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="GetStateSpansKeyedOrEndingAsync"/>, the spans the caller's history clamp hides included. They
    /// decide what a fold writes and are never part of an answer.
    /// </summary>
    Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedOrEndingPastClampAsync(
        StateSpanCategory category,
        IReadOnlyCollection<string> originalIds,
        IReadOnlyCollection<DateTime> endingAt,
        IReadOnlyCollection<DateTime> firstSuspensionAfter,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes an edit of the span <paramref name="id"/> names, as a person's, and settles its neighbours. An end the store
    /// gave the span, where a later span started, does not bind the edit in a category where a later span ends an
    /// open one: when the new start is past it, the span opens and ends again at its first successor.
    /// </summary>
    /// <returns>The updated <see cref="StateSpan"/>, or <c>null</c> if not found.</returns>
    /// <exception cref="StateSpanEndsBeforeStartException">The edited span would end before it starts.</exception>
    /// <exception cref="DataExclusionWithoutEndException">The edit would leave a data exclusion with no end.</exception>
    Task<StateSpan?> UpdateStateSpanAsync(
        string id,
        StateSpan stateSpan,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="UpdateStateSpanAsync(string, StateSpan, WriteOrigin, CancellationToken)"/> for a writer who may write
    /// only the categories in <paramref name="writable"/>, one of which the span has to be stored in when it is written.
    /// </summary>
    /// <exception cref="StateSpanCategoryRefusedException">The stored span is in another category.</exception>
    Task<StateSpan?> UpdateStateSpanAsync(
        string id,
        StateSpan stateSpan,
        IReadOnlySet<StateSpanCategory> writable,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a state span by ID, with every other copy in its duplicate group.
    /// </summary>
    /// <returns>The spans deleted, the requested one first; empty if not found.</returns>
    Task<IReadOnlyList<StateSpan>> DeleteStateSpanAsync(
        string id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="DeleteStateSpanAsync(string, WriteOrigin, CancellationToken)"/> for a writer who may delete only spans
    /// of the categories in <paramref name="writable"/>, one of which the span has to be stored in when it is deleted.
    /// </summary>
    /// <exception cref="StateSpanCategoryRefusedException">The span is in another category.</exception>
    Task<IReadOnlyList<StateSpan>> DeleteStateSpanAsync(
        string id,
        IReadOnlySet<StateSpanCategory> writable,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a state span by ID because the record that reported it is gone. A copy that reads hide behind
    /// another record's span goes alone, since that record still reports the span shown; any other span goes
    /// as <see cref="DeleteStateSpanAsync(string, WriteOrigin, CancellationToken)"/> deletes it. A span that is
    /// not in <paramref name="category"/> when it is deleted stays, and so does a copy of another category.
    /// </summary>
    /// <returns>The spans deleted, the requested one first; empty if not found.</returns>
    Task<IReadOnlyList<StateSpan>> WithdrawStateSpanAsync(
        string id,
        StateSpanCategory category,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Erases the span whose row id is <paramref name="recordId"/>, with its duplicate link and the values its audit
    /// rows hold, if the system deleted it and no person edited it. The erasure leaves no block, so the record can
    /// open another span under the span's original id.
    /// </summary>
    /// <remarks>
    /// An edit is known by the audit row it left. Audit rows past the tenant's retention are gone, so an edit older
    /// than that is not seen.
    /// </remarks>
    /// <returns>Whether a span was erased.</returns>
    Task<bool> EraseWithdrawnAsync(Guid recordId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Those of <paramref name="keys"/>, the keys of pump suspensions (<see cref="PumpSuspensionSpanKeys"/>), whose
    /// span a person deleted.
    /// </summary>
    /// <remarks>Reads past the caller's history clamp: a fold decides what it writes from them and answers none.</remarks>
    Task<IReadOnlySet<string>> GetDeletedPumpSuspensionsAsync(
        IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default);

    /// <summary>
    /// The suspensions no stored record supports among the first <paramref name="count"/> the folds opened after
    /// <paramref name="after"/>, by start then row id: those whose device status or Pump Suspend is stored deleted, or is an
    /// event of another type now. One a person edited, as far back as the audit log goes, is not among them. Nor is one of a
    /// status that a cleanup took: a delete of many by date, one that no person or app asked for, or one that left no status of
    /// its device within a day before or after the suspension's start.
    /// </summary>
    /// <returns>Their keys, and the last suspension read, null when there are no more.</returns>
    Task<(IReadOnlyList<string> Keys, (DateTime Start, Guid Id)? Last)> GetUnsupportedPumpSuspensionsAsync(
        (DateTime Start, Guid Id)? after, int count, CancellationToken cancellationToken = default);

    /// <summary>
    /// Restores the suspension last stored under each of <paramref name="keys"/> when the system deleted it, a person had
    /// edited it, and nothing is stored under the key since.
    /// </summary>
    Task<IReadOnlyList<RestoredPumpSuspension>> RestoreEditedPumpSuspensionsAsync(
        IReadOnlyCollection<string> keys, WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>Those of the spans <paramref name="recordIds"/> whose end a person changed.</summary>
    /// <remarks>
    /// It is known by the audit row the edit left under the span's id, so an edit older than the tenant's audit retention is
    /// not seen.
    /// </remarks>
    Task<IReadOnlySet<Guid>> GetEndedByAPersonAsync(
        IReadOnlyCollection<Guid> recordIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a person corrected, at <paramref name="since"/> or later, the pump suspension that statuses from
    /// <paramref name="from"/> through <paramref name="through"/> repeat: deleted it, or edited it and it has ended. It is keyed to one of
    /// <paramref name="statusKeys"/>, or a device event opened it and it ran during them. One deleted while it was open
    /// ran during them when it started no earlier than <paramref name="openSince"/>.
    /// </summary>
    /// <remarks>
    /// An edit is known by the audit row it left under the span's id, so one older than the tenant's audit retention, or
    /// one of a span a rebuild has replaced since, is not seen. Reads past the caller's history clamp, as
    /// <see cref="GetDeletedPumpSuspensionsAsync"/> does.
    /// </remarks>
    Task<bool> IsPumpSuspensionCorrectedAsync(
        IReadOnlyCollection<string> statusKeys, DateTime from, DateTime through, DateTime openSince, DateTime since,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The <see cref="StateSpanCategory.Override"/> spans a person deleted that an override reported from
    /// <paramref name="from"/> through <paramref name="through"/> can repeat: those that overlap that time, and of
    /// each of <paramref name="sources"/> the last <paramref name="around"/> that start before it and the first
    /// <paramref name="around"/> that start after it. One that a live span of its source follows before
    /// <paramref name="from"/> is left out.
    /// </summary>
    /// <remarks>Reads past the caller's history clamp, as <see cref="GetDeletedPumpSuspensionsAsync"/> does.</remarks>
    Task<IReadOnlyList<StateSpan>> GetDeletedOverridesAsync(
        IReadOnlyCollection<string?> sources, DateTime from, DateTime through, int around,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Those of <paramref name="originalIds"/> that no other span may be keyed to: a live span has the key, or a
    /// span a person deleted had it, also one since erased, whose record then reports nothing. Each is returned as it is stored.
    /// </summary>
    Task<IReadOnlySet<string>> GetTakenKeysAsync(
        IReadOnlyCollection<string> originalIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves each of <paramref name="ids"/>, as <see cref="StateSpan.Id"/> reads return it (the
    /// original id or the row id), to the soft-deleted span it names, and returns each by row identifier
    /// with the id sent and its category, which is what <see cref="RestoreAsync"/> takes. Of several deleted spans
    /// sharing an original id, the latest deleted is the one named. An id naming no deleted span is
    /// left out.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, DeletedStateSpan>> ResolveDeletedAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The soft-deleted <see cref="StateSpanCategory.Override"/> spans the device status whose deleted snapshots are
    /// <paramref name="snapshots"/> opened: those keyed to it, from its device and starting at its time, and not
    /// from a treatment. One the system deleted after a person edited it is left out, by the rule of
    /// <see cref="EraseWithdrawnAsync"/>.
    /// </summary>
    Task<IReadOnlyList<DeletedStatusOverride>> GetDeletedStatusOverridesAsync(
        IReadOnlyCollection<StoredTombstone> snapshots,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Restores the end of each live <see cref="StateSpanCategory.Override"/> span from a "Temporary Override"
    /// treatment, of up to <paramref name="pageSize"/> such spans after <paramref name="after"/> by row id, that a
    /// device status ended early. Such a span has no superseder, a declared duration, and an end before it that
    /// falls on a stored device status. It is given the end its treatment declares, or the start of the next
    /// override span from a treatment when that is earlier, with no superseder.
    /// </summary>
    /// <remarks>
    /// Before the override fold skipped treatment spans, a device status reporting no override, or another one,
    /// ended every override span it fell inside, and Loop 3.15 reports <c>active: false</c> on every loop cycle
    /// while an override runs. An indefinite span is left as it is: an end a status gave it cannot be told apart
    /// from one an older Loop reported truly.
    /// </remarks>
    Task<CutTreatmentOverridePage> RestoreCutTreatmentOverridesAsync(
        Guid after,
        int pageSize,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The live <see cref="CutShortPumpModeSpan"/> that starts first, or null. A span ahead of the clock is
    /// one whose start is more than <paramref name="aheadBy"/> after it arrived.
    /// </summary>
    Task<CutShortPumpModeSpan?> GetFirstCutShortPumpSuspensionAsync(
        TimeSpan aheadBy,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The <see cref="OverlappingPumpSuspension"/> that starts first, by start then id, or null. Two suspensions
    /// overlap when each starts before the other ends; one ended at its own start overlaps nothing. A
    /// duplicate-flagged copy is not read: the folds read past it, and it overlaps the copy it duplicates.
    /// </summary>
    Task<OverlappingPumpSuspension?> GetFirstOverlappingPumpSuspensionAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The earliest start of the <see cref="StateSpanCategory.PumpMode"/> / <see cref="PumpModeState.Suspended"/>
    /// spans the suspension folds opened (<see cref="PumpSuspensionSpanKeys"/>) that start before
    /// <paramref name="from"/> and are open or end from it on, followed back through each such span, else
    /// <paramref name="from"/>: none of those spans reaches into a window starting there. With
    /// <see cref="PumpFoldSpans.SuspensionsAndLoopModes"/>, the loop-mode spans that end after it too.
    /// </summary>
    Task<DateTime> GetPumpModeWindowStartAsync(
        DateTime from, PumpFoldSpans spans = PumpFoldSpans.Suspensions, CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes, in one transaction, each live <see cref="StateSpanCategory.PumpMode"/> /
    /// <see cref="PumpModeState.Suspended"/> span a suspension fold opened (<see cref="PumpSuspensionSpanKeys"/>)
    /// for a record dated from <paramref name="from"/> on: a pump snapshot, or the device event of a Pump
    /// Suspend a treatment was decomposed into. Each delete is attributed to the system, so a fold can open
    /// the span again under its key. The spans it ended are reopened, to be ended at their first live
    /// successor, so the fold's span ends them again when it is written again; unlike
    /// <see cref="DeleteStateSpanAsync(string, WriteOrigin, CancellationToken)"/>, a deleted span's own end does not end them. No other span is deleted.
    /// With <see cref="PumpFoldSpans.SuspensionsAndLoopModes"/>, the loop-mode spans opened for a pump snapshot
    /// dated from <paramref name="from"/> on as well.
    /// </summary>
    /// <returns>The number of spans deleted.</returns>
    Task<int> ResetPumpModeSpansAsync(
        DateTime from, WriteOrigin origin,
        PumpFoldSpans spans = PumpFoldSpans.Suspensions, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes what a rebuild's fold made, all of it or none: <paramref name="changed"/> as
    /// <see cref="UpdateStateSpansAsync"/> writes them, then <paramref name="opened"/> as <see cref="BulkUpsertAsync"/>
    /// does, each given what its replaced row held (<see cref="CarryPumpModeSpansAsync"/>) and dated
    /// <see cref="StateSpan.CreatedAt"/>, the arrival the fold gave it. A span opened under a key that has a live span
    /// keeps the metadata of that span, save the keys the fold sets: a fold run again opens an open suspension again.
    /// One a person moved to another category is left as it is.
    /// </summary>
    /// <param name="changed">The stored spans the fold changed.</param>
    /// <param name="opened">The spans the fold opened.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="spans">The spans <see cref="ResetPumpModeSpansAsync"/> reset; others are written and not carried.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task WriteRefoldedPumpModeSpansAsync(
        IReadOnlyList<StateSpan> changed,
        IReadOnlyList<StateSpan> opened,
        WriteOrigin origin,
        PumpFoldSpans spans = PumpFoldSpans.Suspensions,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives each live suspension span keyed in <paramref name="opened"/> what the row
    /// <see cref="ResetPumpModeSpansAsync"/> deleted under its key held that a fold does not make again:
    /// the arrival of the record that opened it, and each metadata key the span lacks. A span dated no later than
    /// that arrival has been carried, and is left as it is, so what a person removed from it since stays removed.
    /// The deleted row is the latest the system deleted under the key, with those before it while the later one
    /// was itself never carried and the one before it is not dated before the record arrived.
    /// </summary>
    /// <remarks>
    /// A span folded again is a new row, which the store dates when it is written, and the pump-mode clock
    /// judges a span by when the record that opened it arrived; without its arrival, a span the rebuild
    /// opens reads as arriving then. Metadata is what a user adds to a span, which no fold writes.
    /// </remarks>
    /// <param name="opened">The keys of the spans, each with when the record that opened it arrived.</param>
    /// <param name="spans">The spans <see cref="ResetPumpModeSpansAsync"/> reset; keys of others are left out.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of spans written.</returns>
    Task<int> CarryPumpModeSpansAsync(
        IReadOnlyDictionary<string, DateTime> opened,
        WriteOrigin origin,
        PumpFoldSpans spans = PumpFoldSpans.Suspensions,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="CarryPumpModeSpansAsync"/> for every live span a record dated from <paramref name="from"/> on opened:
    /// a rebuild carries the spans of each upload as it folds it, and an upload that arrives meanwhile can open the span
    /// of a record already folded.
    /// </summary>
    /// <param name="from">The start of the window <see cref="ResetPumpModeSpansAsync"/> reset.</param>
    /// <param name="spans">The spans it reset.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>How many spans it changed.</returns>
    Task<int> CarryPumpModeSpansFromAsync(
        DateTime from,
        WriteOrigin origin,
        PumpFoldSpans spans = PumpFoldSpans.Suspensions,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The start and the end of the row <see cref="ResetPumpModeSpansAsync"/> deleted under <paramref name="key"/>, the
    /// latest the system deleted under it, and whether it expired at that end
    /// (<see cref="StateSpanMetadataExtensions.EndedByExpiry"/>); null when there is none.
    /// </summary>
    Task<(DateTime Start, DateTime? End, bool Expired)?> GetResetPumpModeSpanAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends each open span <see cref="ResetPumpModeSpansAsync"/> deletes for <paramref name="from"/> whose
    /// deleted row (<see cref="CarryPumpModeSpansAsync"/>) had an end, at that end, so a suspension ended by
    /// hand with no resume stored stays ended. A span ended at its own start ends nothing, so the spans it
    /// ended are released and judged in turn. One whose deleted row expired at its end is marked as expired at the end it
    /// gets (<see cref="StateSpanMetadataExtensions.MarkExpired"/>).
    /// </summary>
    /// <param name="from">The window's start.</param>
    /// <param name="spans">The spans <see cref="ResetPumpModeSpansAsync"/> reset.</param>
    /// <param name="moveWithStart">
    /// Whether the end kept moves by as much as the span's start moved from its deleted row's: for a rebuild
    /// that corrected the clocks the spans start at, whose deleted rows' ends were off by as much.
    /// </param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of spans ended.</returns>
    Task<int> KeepPumpModeSpanEndsAsync(
        DateTime from,
        WriteOrigin origin,
        PumpFoldSpans spans = PumpFoldSpans.Suspensions,
        bool moveWithStart = false,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="IV4Repository{T}.RestoreAsync"/>
    /// <remarks>
    /// Refused only when a live span holds the same original id at restore time; nothing prevents one
    /// being written afterwards, as no unique index backs it. A span another span superseded before
    /// the delete is not re-pointed at; the link is not recoverable.
    /// </remarks>
    Task<StateSpan> RestoreAsync(Guid id, WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="IV4Repository{T}.BulkRestoreAsync"/>
    Task<BulkRestoreResult<StateSpan>> BulkRestoreAsync(
        IEnumerable<Guid> ids, WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Hard-deletes every span written by <paramref name="source"/> and writes <paramref name="stateSpans"/>
    /// in their place in one transaction, as given: no end-at-successor or deduplication of them. A span of
    /// another source that a purged span ended is reopened, whatever end the purged span had of its own, as
    /// the source is written again. Every span of another source that is open, or ended by supersession, is
    /// then ended at its first live successor among what is stored after the write, so a span written again
    /// ends it as before. For the sample-data seeder's idempotent re-seed only.
    /// </summary>
    Task ReplaceBySourceAsync(
        string source,
        IReadOnlyCollection<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the <see cref="StateSpan"/> of <paramref name="category"/> that contains
    /// <paramref name="at"/> (<c>StartTimestamp &lt;= at &lt; EndTimestamp</c>),
    /// filtered by <paramref name="state"/> unless it is <c>null</c>, which matches any state. When
    /// multiple spans overlap the instant, the one with the most recent <c>StartTimestamp</c> wins.
    /// Returns <c>null</c> if no span is active. A temporary target is active until it ends or the next target
    /// or cancel starts, and a cancel never is (<see cref="TemporaryTargetRuns"/>). A span with no end is active for
    /// at most the <see cref="StateSpanLongestRun"/> of its category.
    /// </summary>
    Task<StateSpan?> GetActiveAtAsync(
        StateSpanCategory category,
        string? state,
        DateTime at,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Where <see cref="GetActiveAtAsync"/> finds no span, whether that is because it is not known: a span of
    /// <paramref name="category"/> and <paramref name="state"/> has no end and is past its
    /// <see cref="StateSpanLongestRun"/>. A later start of the category by <paramref name="at"/>, in any state and
    /// ended or not, makes it known that the open one is over. Always false for a category with no longest run.
    /// </summary>
    Task<bool> IsOverrunAtAsync(
        StateSpanCategory category,
        string? state,
        DateTime at,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The spans of <paramref name="category"/> with no end that decide what <see cref="GetActiveAtAsync"/> and
    /// <see cref="IsOverrunAtAsync"/> answer at <paramref name="at"/>, newest first: each within its
    /// <see cref="StateSpanLongestRun"/>, and an older one only when no span of the category started after it.
    /// </summary>
    Task<IReadOnlyList<StateSpan>> GetOpenAtAsync(
        StateSpanCategory category,
        DateTime at,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The pump suspension that started last at or before <paramref name="to"/>, open or ended, however long ago.
    /// One that ends at its own start is none. Null when there is none.
    /// </summary>
    Task<StateSpan?> GetNewestPumpSuspensionAsync(DateTime to, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every live span of <paramref name="category"/> overlapping [<paramref name="from"/>, <paramref name="to"/>],
    /// oldest start first, including the copies deduplication hides behind another record's primary. Not capped.
    /// A null <paramref name="to"/> sets no later bound.
    /// </summary>
    Task<IReadOnlyList<StateSpan>> GetAllCopiesAsync(
        StateSpanCategory category,
        DateTime from,
        DateTime? to,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns every state span in <paramref name="category"/> overlapping [<paramref name="from"/>,
    /// <paramref name="to"/>], newest start first. Not capped.
    /// </summary>
    Task<IEnumerable<StateSpan>> GetByCategory(
        StateSpanCategory category,
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The live <see cref="StateSpanCategory.DataExclusion"/> spans that cover some of
    /// [<paramref name="from"/>, <paramref name="to"/>], every one still open from before <paramref name="from"/>
    /// included: the spans whose readings statistics leave out, as the readings' own read does.
    /// </summary>
    Task<IReadOnlyList<StateSpan>> GetDataExclusionsAsync(
        DateTime from, DateTime to, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns state spans grouped by category for multiple categories within the time range
    /// [<paramref name="from"/>, <paramref name="to"/>], either bound optional.
    /// Open spans that started before <paramref name="from"/> are limited per category. An exclusive
    /// category returns its newest span from before <paramref name="from"/> only if that span is open,
    /// per state for PumpMode. Other categories return at most 10, none whose <see cref="StateSpanLongestRun"/> ended
    /// before <paramref name="from"/>. A temporary target that a later target or
    /// cancel ended before <paramref name="from"/> is left out, whatever its planned end.
    /// </summary>
    /// <returns>A dictionary mapping each category to its matching <see cref="StateSpan"/> records.</returns>
    Task<Dictionary<StateSpanCategory, List<StateSpan>>> GetByCategories(
        IEnumerable<StateSpanCategory> categories,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default);

    // Activity Compatibility Methods

    /// <summary>
    /// Returns activity-category state spans with pagination, those starting within
    /// [<paramref name="from"/>, <paramref name="to"/>], a <c>null</c> bound being none.
    /// Compatibility layer for the legacy Activity API.
    /// </summary>
    /// <returns>A collection of activity <see cref="StateSpan"/> records, newest start first.</returns>
    Task<IEnumerable<StateSpan>> GetActivityStateSpansAsync(
        int count = 10,
        int skip = 0,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default);

    /// <summary>The number of spans <see cref="GetActivityStateSpansAsync"/> returns with no page.</summary>
    Task<int> CountActivityStateSpansAsync(DateTime? from, DateTime? to, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the latest <c>StartTimestamp</c> across activity-category state spans written by
    /// <paramref name="source"/> (a connector's resume watermark), or <c>null</c> when that source
    /// has written no activity span at or before <paramref name="notAfter"/>
    /// (<see cref="DeviceClockSkew.LatestCredible"/>).
    /// </summary>
    Task<DateTime?> GetLatestActivityTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the latest <c>StartTimestamp</c> across the state spans written by
    /// <paramref name="source"/> outside the activity categories, or <c>null</c> when that source
    /// has written none at or before <paramref name="notAfter"/>
    /// (<see cref="DeviceClockSkew.LatestCredible"/>). Activity spans are left out because they
    /// carry their own watermark (<see cref="GetLatestActivityTimestampAsync"/>) and would otherwise
    /// advance this one.
    /// </summary>
    Task<DateTime?> GetLatestNonActivityTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The live spans of <paramref name="category"/> that <paramref name="source"/> stored with no end, by
    /// legacy id, each with its start. A span the duplicate linker hides is one of them.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetOpenFromSourceAsync(
        string source,
        StateSpanCategory category,
        CancellationToken cancellationToken = default);

    /// <returns>The activity <see cref="StateSpan"/> if found, or <c>null</c>.</returns>
    Task<StateSpan?> GetActivityStateSpanByIdAsync(
        string id,
        CancellationToken cancellationToken = default);

    /// <returns>
    /// The created or updated <see cref="StateSpan"/> records. A span whose original id the user
    /// deleted is not written and not returned, and neither is one kept as <see cref="BulkUpsertAsync"/> keeps it
    /// (<see cref="V4.Repositories.BulkWrite{TRecord}.SpansKept"/>).
    /// </returns>
    Task<V4.Repositories.BulkWrite<StateSpan>> CreateActivitiesAsStateSpansAsync(
        IEnumerable<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <returns>
    /// The updated <see cref="StateSpan"/>, or <c>null</c> if not found or no longer an activity when it is written.
    /// </returns>
    Task<StateSpan?> UpdateActivityStateSpanAsync(
        string id,
        StateSpan stateSpan,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes an activity state span by ID, with every other copy in its duplicate group.
    /// </summary>
    /// <returns>
    /// The spans deleted, the requested one first; empty if not found, or if it is no longer an activity when it is
    /// deleted.
    /// </returns>
    Task<IReadOnlyList<StateSpan>> DeleteActivityStateSpanAsync(
        string id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);
}

/// <summary>What an upsert did with one state span.</summary>
/// <param name="Span">The row the span wrote, or the row that blocked it.</param>
/// <param name="Outcome">
/// <see langword="null"/> when a row the user deleted, or one of another source, holds the span's original
/// id, so nothing was written.
/// </param>
/// <param name="HeldByAnotherSource">Whether the row that blocked it is a live row of another source, or of another kind of record.</param>
public sealed record StateSpanUpsert(StateSpan Span, V4.Repositories.UpsertOutcome? Outcome, bool HeldByAnotherSource = false)
{
    /// <summary>
    /// The category of the live row that blocked an upload, when that row is of another kind of record.
    /// </summary>
    public StateSpanCategory? Kept { get; init; }
}
