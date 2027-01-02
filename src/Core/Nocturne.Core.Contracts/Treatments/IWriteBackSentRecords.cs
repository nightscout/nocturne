using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Treatments;

/// <summary>
/// The upstream documents of each stored row's record a pull may bring back as an echo, by their
/// <see cref="WriteBackFingerprint"/>, in the list <see cref="WriteBackFingerprint.Stored"/> describes. A
/// row holds them once write-back has begun an edit of its record onto a document upstream holds, or
/// upstream has accepted a send of it. Only the second makes the copy upstream holds under the record's id
/// one Nocturne wrote, which <see cref="WriteBackFingerprint.SendAccepted"/> reads. An edit upstream
/// refused leaves them: the edit stays here, a pull of the document it was to replace is an echo, a later
/// change made upstream is applied, and the next edit is sent; the record still reads as never accepted.
/// </summary>
public interface IWriteBackSends
{
    /// <summary>
    /// Stamps the live rows of each of <paramref name="records"/> with the documents upstream accepted
    /// it as (<see cref="WriteBackFingerprint.Accepted"/>). A record deleted during its send, with no live row under
    /// its id left, is stamped on its deleted rows, so the copy upstream then holds can be removed: a treatment on its own
    /// row only, an entry or activity on each its id names.
    /// A send of the record under the key of a document that had stayed for it (<see cref="IWriteBackSentRecords.GetHeldCopyKeyAsync"/>)
    /// is stamped on the deleted row of that key.
    /// </summary>
    Task RecordSentAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default);

    /// <summary>
    /// Stamps the live rows of each of <paramref name="records"/> with the documents a pull applied an edit made
    /// upstream as (<see cref="WriteBackFingerprint.Applied"/>). Whether upstream accepted a send of the record
    /// stays as it was (<see cref="WriteBackSentRecord.RecordAccepted"/>): Nocturne wrote none of the edit.
    /// </summary>
    Task RecordAppliedAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default);

    /// <summary>
    /// Adds the documents each of <paramref name="records"/> is about to go upstream as to its live rows
    /// (<see cref="WriteBackFingerprint.Sending"/>), before the send, so a pull during it, or after it fails
    /// part way, reads them as echoes, and those of <see cref="WriteBackSentRecord.Replaced"/> too. A row
    /// that holds none is left so when the record names no upstream document it replaces.
    /// </summary>
    Task RecordSendingAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default);

    /// <summary>
    /// Runs <paramref name="remove"/>, a delete upstream of the documents of the deleted records <paramref name="key"/>
    /// names, and when upstream answered it, keeps on their rows that it holds none
    /// (<see cref="WriteBackFingerprint.Removed"/>). A row a send was recorded on meanwhile keeps that send: it may have
    /// stored the document again.
    /// </summary>
    /// <returns>What <paramref name="remove"/> answered.</returns>
    Task<bool> RecordRemovalAsync(string key, Func<Task<bool>> remove, CancellationToken ct = default);
}

/// <summary><see cref="IWriteBackSends"/> over rows upstream finds by one key each, with what a delete of one asks of them.</summary>
public interface IWriteBackSentKeys : IWriteBackSends
{
    /// <summary>
    /// The live rows a delete of the records <paramref name="ids"/> name takes, each with the key upstream has its record
    /// under: the row's legacy id, or its uuid when it has none. A delete takes the copies of the record with it.
    /// Rows of two tables can share a uuid.
    /// </summary>
    /// <param name="ids">A legacy id, or a row's own uuid.</param>
    /// <param name="ct">Cancels the operation.</param>
    Task<IReadOnlyList<RowOfDelete>> GetRowsOfDeleteAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <summary>
    /// The documents upstream holds of the deleted rows among <paramref name="rowIds"/>: one for each that keeps a send
    /// upstream accepted (<see cref="WriteBackFingerprint.SendAccepted"/>). An accepted edit makes the original of a record
    /// that was pulled or imported one of them (<see cref="SentDocument.IsNocturnes"/> is then false) when a person or a
    /// credential deleted the row; one Nocturne never sent back is not, nor one the system deleted, since its source took
    /// it back itself.
    /// </summary>
    Task<IReadOnlyList<SentDocument>> GetSentDocumentsOfDeletedAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>
    /// The documents a send upstream accepted leaves there of the record <paramref name="key"/> names, which a delete
    /// overtook: Nocturne's own under that key, or for a record that was pulled or imported, what
    /// <see cref="GetSentDocumentsOfDeletedAsync"/> answers for the rows deleted last. None for such a record with a live row.
    /// </summary>
    Task<IReadOnlyList<SentDocument>> GetDocumentsOfOvertakenAsync(string key, CancellationToken ct = default);
}

/// <param name="Id">The row's uuid.</param>
/// <param name="Key">The key upstream has its record under.</param>
public sealed record RowOfDelete(Guid Id, string Key);

/// <summary><see cref="IWriteBackSends"/> over the rows of treatments, with what an edit and a delete of one ask of them.</summary>
public interface IWriteBackSentRecords : IWriteBackSends
{
    /// <summary>
    /// The ids among <paramref name="rowIds"/> of live treatment rows that hold a send upstream accepted
    /// (<see cref="WriteBackFingerprint.SendAccepted"/>), or whose dose is in a document that stayed for them
    /// (<see cref="GetStayedDocumentsAsync"/>). A tombstone or another row under the same legacy id does not count.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetSentRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>
    /// Those of <see cref="GetSentRowsAsync"/> that the document of their own key holds, as upstream accepted it last: not
    /// one that only another record's carried, nor one whose document last went as the other half of its id alone. Another
    /// document can hold the same dose too, and upstream can have lost this one since.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetRowsInTheirDocumentAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>The ids among <paramref name="rowIds"/> of deleted rows that hold a send upstream accepted.</summary>
    Task<IReadOnlySet<Guid>> GetSentDeletedRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>
    /// Those of <see cref="GetSentDeletedRowsAsync"/> upstream accepted a document of, and not only one of another record
    /// that carried the row.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetDeletedRowsWithADocumentAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>
    /// The ids among <paramref name="rowIds"/> of live boluses, carbs and bolus calculations that are a connector's as it stored them: no
    /// credential inserted them, no person changed them, and upstream accepted no send of them. A half that an edit adds
    /// to a connector's treatment takes that treatment's source, so the source alone does not tell. The Nightscout
    /// connector's are not among them: upstream holds those itself.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetConnectorsOwnRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>
    /// The documents upstream holds only because of the deleted rows among <paramref name="rowIds"/>: the one rule of
    /// what a delete, a take-back and a send that either overlapped remove there. Each needs a send upstream accepted, and
    /// stays while a live copy still reports the record.
    /// <list type="bullet">
    /// <item>A row a person or a credential deleted gives its document, and those of the copies deleted with it. When the row was pulled or imported, that is the
    /// original (<see cref="SentDocument.IsNocturnes"/> is false), and only when a send wrote onto it
    /// (<see cref="WriteBackFingerprint.OwnSendAccepted"/>). Two such rows of one duplicate group say nothing certain,
    /// since a row stored before that was kept may only have been carried, so both originals stay.</item>
    /// <item>A row the system deleted, as it does for an app or a connector that takes a record back, gives its document. The original of a pulled one stays: its source took it back itself.</item>
    /// <item>With the last live copy of a record go the documents that had stayed for it
    /// (<see cref="GetHeldCopyKeyAsync"/>). One of a copy the record left behind (<see cref="GetStayedDocumentsAsync"/>)
    /// goes too when the live copy that is left has a document of its own.</item>
    /// </list>
    /// </summary>
    /// <remarks>Read past the history clamp of the caller, who is told nothing of it.</remarks>
    /// <param name="rowIds">The rows, of which the live ones are passed over.</param>
    /// <param name="asOneDocument">
    /// Whether the rows went upstream as one document. The halves of a meal can hold different legacy ids and still be one,
    /// so it stays while one of them is live.
    /// </param>
    /// <param name="ct">Cancels the operation.</param>
    Task<IReadOnlyList<DeletedDocument>> GetDeletedDocumentsAsync(
        IReadOnlyCollection<Guid> rowIds, bool asOneDocument = false, CancellationToken ct = default);

    /// <summary>
    /// The documents that stayed upstream for each of <paramref name="rowIds"/> that is live, when an app took back its own
    /// report of the same record. Upstream holds them beside a document of the row's own, if it has one. One that a live row
    /// beside <paramref name="rowIds"/> reports too is left out. A row that left the duplicate group of such a copy, as one
    /// its connector corrected does, still has its document here, until upstream answers the removal of it.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<SentDocument>>> GetStayedDocumentsAsync(
        IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>
    /// The ids among <paramref name="rowIds"/>, live or deleted, whose duplicate group holds another record that is live:
    /// another source reports the same event. It answers for copies a caller's history clamp hides too.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetRowsWithLiveCopiesAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>
    /// The live rows among <paramref name="rowIds"/> that upstream accepted a document of, and whose dose no other live copy
    /// has a document of.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetRowsOnlyTheirDocumentHoldsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>
    /// The ids among <paramref name="rowIds"/> of which upstream accepted a send from here, or of another live copy of the
    /// same record. One that only the Nightscout connector pulled is not among them
    /// (<see cref="GetHeldCopyKeyAsync"/>).
    /// </summary>
    Task<IReadOnlySet<Guid>> GetRowsWithASentCopyAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>
    /// The live copies of each record under <paramref name="keys"/> that was taken back, but for those under a key
    /// themselves and those beside a copy that the Nightscout connector pulled. The document of the key, if it had one, had
    /// stayed for them, also for one that left the duplicate group since. It answers for copies a caller's history clamp
    /// hides too.
    /// </summary>
    Task<IReadOnlyList<TakenBackCopy>> GetCopiesOfTakenBackAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default);

    /// <summary>
    /// The key of the document upstream already holds for the stored record <paramref name="recordId"/> under another
    /// name: the legacy id of a live copy the Nightscout connector pulled into its duplicate group, or else, for a record
    /// whose own document upstream accepted no send of, the key of a copy that was taken back while this one still reported it, whose
    /// document stayed. Null when there is none.
    /// </summary>
    Task<string?> GetHeldCopyKeyAsync(Guid recordId, CancellationToken ct = default);

    /// <summary>
    /// Each live bolus and carb intake a person or an app gave, in the duplicate groups of <paramref name="rowIds"/>, that reads hide behind
    /// a connector's. The connector's is not sent, so the document of the other is that of the dose reads show. None of a
    /// group with a copy that the Nightscout connector pulled (<see cref="GetHeldCopyKeyAsync"/>), nor of one whose
    /// connector's record has a document of its own, or one that stayed for it (<see cref="GetStayedDocumentsAsync"/>).
    /// </summary>
    /// <param name="rowIds">The rows.</param>
    /// <param name="withTheirMeals">Whether the boluses and the carbs of the meals of <paramref name="rowIds"/> are asked for too.</param>
    /// <param name="ct">Cancels the operation.</param>
    Task<IReadOnlyList<CopyBehindAConnectors>> GetCopiesBehindConnectorsAsync(
        IReadOnlyCollection<Guid> rowIds, bool withTheirMeals = false, CancellationToken ct = default);

    /// <summary>The legacy id of the live treatment row <paramref name="rowId"/>, or null when it has none.</summary>
    Task<string?> GetLegacyIdAsync(Guid rowId, CancellationToken ct = default);

    /// <summary>The live carb intakes in the meal of the bolus <paramref name="bolusId"/>.</summary>
    Task<IReadOnlySet<Guid>> GetCarbsOfMealAsync(Guid bolusId, CancellationToken ct = default);

    /// <summary>The live treatment rows with <paramref name="key"/> as their legacy id, each with its kind of record.</summary>
    Task<IReadOnlyDictionary<Guid, Type>> GetLiveRowsUnderAsync(string key, CancellationToken ct = default);

    /// <summary>
    /// What Nocturne has held of one treatment, deleted rows included: those of <paramref name="rowIds"/>, those with
    /// <paramref name="key"/> as their legacy id, and those in the group of either.
    /// </summary>
    Task<EverStored> GetEverStoredAsync(string? key, IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>
    /// Whether a live record under <paramref name="key"/>, its legacy id or else its uuid, says that a send of Nocturne's under
    /// that key was accepted, so upstream has a document of its own for it. A record that went in the document of another
    /// key does not count.
    /// </summary>
    Task<bool> IsWrittenOntoAsync(string key, CancellationToken ct = default);
}

/// <param name="Row">The deleted row the document goes with.</param>
/// <param name="Document">The document, named by the key of the row it was sent for.</param>
/// <param name="HeldLive">
/// Whether a live treatment row holds that key, so the document is that row's now and is written, not removed.
/// </param>
/// <param name="IsBesideALiveHalf">
/// Whether a live row holds that key but was never in the document, which went with the deleted half alone.
/// </param>
/// <param name="LiveHalfHasNoOther">
/// Whether that live row had been in the document before, and no other holds its dose
/// (<see cref="IWriteBackSentRecords.GetRowsOnlyTheirDocumentHoldsAsync"/>).
/// </param>
public sealed record DeletedDocument(
    Guid Row, SentDocument Document, bool HeldLive, bool IsBesideALiveHalf = false, bool LiveHalfHasNoOther = false);

/// <param name="Shown">The connector's record, which reads show.</param>
/// <param name="Copy">The record hidden behind it.</param>
/// <param name="IsSent">Whether upstream accepted a send of <paramref name="Copy"/>.</param>
public sealed record CopyBehindAConnectors(Guid Shown, Guid Copy, bool IsSent);

/// <param name="Of">The row under the key.</param>
/// <param name="Key">The key.</param>
/// <param name="IsSentAgain">Whether that row is live, so its record was sent again since.</param>
/// <param name="Row">The live copy of it.</param>
/// <param name="HadDocument">Whether upstream accepted the document of the row that was taken back.</param>
/// <param name="HeldIn">What else holds the dose of the copy upstream, once that document is another dose's.</param>
public sealed record TakenBackCopy(Guid Of, string Key, bool IsSentAgain, Guid Row, bool HadDocument, CopyHeldIn HeldIn);

/// <summary>Where upstream holds a copy of a dose.</summary>
public enum CopyHeldIn
{
    /// <summary>In no document but one that had stayed for it.</summary>
    NoOther,

    /// <summary>In that of another live copy of it, which need not hold the rest of its meal.</summary>
    AnotherCopys,

    /// <summary>In its own.</summary>
    ItsOwn,
}

/// <summary>A stored record and the documents it goes upstream as.</summary>
/// <param name="LegacyId">The record's legacy id, which names its rows.</param>
/// <param name="RecordId">The record's own uuid, which names its rows when it has no legacy id.</param>
/// <param name="Documents">
/// The <see cref="WriteBackFingerprint"/> of each document: one, or two for a meal
/// <see cref="PreBolusSplit.ForWriteBack"/> splits into its bolus and its carbs.
/// </param>
/// <param name="Replaced">
/// The <see cref="WriteBackFingerprint"/> of each upstream document the send takes the place of, as
/// <see cref="WriteBackFingerprint.Replaced"/> lists them: a pull that read one before the send can still bring it back.
/// </param>
/// <param name="RecordAccepted">
/// For an upstream edit a pull applied (<see cref="IWriteBackSends.RecordAppliedAsync"/>), whether upstream had
/// accepted a send of the record before it, as its rows said when the pull planned it
/// (<see cref="WriteBackFingerprint.Applied"/>).
/// </param>
public sealed record WriteBackSentRecord(
    string? LegacyId, Guid? RecordId, IReadOnlyList<string> Documents, string? Replaced = null, bool RecordAccepted = false)
{
    /// <summary>
    /// The rows whose content the documents carried, which keep the send beside those of <see cref="LegacyId"/>. When
    /// null, a record named by its uuid is taken to carry the rows of its meal that have no legacy id.
    /// </summary>
    public IReadOnlyCollection<Guid>? Rows { get; init; }

    /// <summary>
    /// For an upstream edit a pull applied, the kinds of record it left as they are: their rows keep what they had, so a
    /// pull that takes those kinds reads the document as an edit it has yet to apply. The same for each record of a call.
    /// </summary>
    public IReadOnlySet<Type> LeavesOut { get; init; } = new HashSet<Type>();

    /// <summary>Whether the send went to the document of another record than the row it is stamped on.</summary>
    public bool OnlyCarried { get; init; }

    /// <summary>
    /// Whether the documents are of the row <paramref name="rowId"/>'s own key, rather than of another record whose
    /// document carried its content.
    /// </summary>
    public bool IsOf(Guid rowId, string? legacyId) =>
        LegacyId is { Length: > 0 } key
            ? LegacyIdCase.Stored(key) == LegacyIdCase.Stored(legacyId)
            : RecordId == rowId || string.IsNullOrEmpty(legacyId);
}

/// <param name="Kinds">
/// The kinds of the rows. A part of the treatment's document that is of no such kind was never stored, so nobody took it
/// out here, unless Nocturne sent the document itself.
/// </param>
/// <param name="Sends">What the rows keep of the sends upstream accepted (<see cref="WriteBackFingerprint.SendAccepted"/>).</param>
/// <param name="At">When it was read.</param>
public sealed record EverStored(IReadOnlySet<Type> Kinds, IReadOnlyList<string> Sends, DateTimeOffset At)
{
    /// <summary>Whether <paramref name="document"/>, as upstream holds it, is one Nocturne sent.</summary>
    public bool IsSent(Treatment document) =>
        WriteBackFingerprint.Of(document) is var fingerprint
        && Sends.Any(kept => WriteBackFingerprint.MayBeSent(kept, fingerprint, At));
}
