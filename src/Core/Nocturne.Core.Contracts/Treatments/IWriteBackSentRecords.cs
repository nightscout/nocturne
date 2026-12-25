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
    /// it as (<see cref="WriteBackFingerprint.Accepted"/>). A treatment deleted during its send, with no live
    /// row under its legacy id left, is stamped on its own deleted row, so the copy upstream then holds can be removed.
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
}

/// <summary><see cref="IWriteBackSends"/> over rows upstream finds by one key each, with what a delete of one asks of them.</summary>
public interface IWriteBackSentKeys : IWriteBackSends
{
    /// <summary>
    /// The keys upstream holds the records <paramref name="ids"/> name under: the legacy id of each live row
    /// that holds a send upstream accepted (<see cref="WriteBackFingerprint.SendAccepted"/>), or its uuid when it
    /// has none. A row the Nightscout connector pulled is left out: upstream holds that record's original, which
    /// Nocturne did not create.
    /// </summary>
    /// <param name="ids">A legacy id, or a row's own uuid.</param>
    /// <param name="ct">Cancels the operation.</param>
    Task<IReadOnlySet<string>> GetSentKeysAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);
}

/// <summary><see cref="IWriteBackSends"/> over the rows of treatments, with what an edit and a delete of one ask of them.</summary>
public interface IWriteBackSentRecords : IWriteBackSends
{
    /// <summary>
    /// The ids among <paramref name="rowIds"/> of live treatment rows that hold a send upstream accepted
    /// (<see cref="WriteBackFingerprint.SendAccepted"/>). It answers for those rows alone: a tombstone
    /// or another row under the same legacy id does not count, nor does a state span the Nightscout connector pulled.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetSentRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>As <see cref="GetSentRowsAsync"/>, for rows that are deleted, each asked for by its own id.</summary>
    Task<IReadOnlySet<Guid>> GetSentDeletedRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>
    /// The ids among <paramref name="rowIds"/> of live boluses, carbs and bolus calculations that are a connector's as it stored them: no
    /// credential inserted them, no person changed them, and upstream accepted no send of them. A half that an edit adds
    /// to a connector's treatment takes that treatment's source, so the source alone does not tell. The Nightscout
    /// connector's are not among them: upstream holds those itself. A bolus calculation keeps no
    /// mark of a person's change, so one is among them until upstream accepts a send of it.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetConnectorsOwnRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>
    /// The keys upstream holds the copies of <paramref name="rowIds"/> under that a send overlapping their delete left:
    /// the legacy id, or else the uuid, of each row a person or a credential deleted that holds a send upstream accepted. A
    /// key a live treatment row holds is left out, and so is a row the Nightscout connector pulled or the system deleted.
    /// </summary>
    /// <remarks>
    /// None while one of <paramref name="rowIds"/> is live. The halves of a meal can hold different legacy ids and
    /// still be sent as one document, so removing it under the id of a deleted bolus would remove live carbs.
    /// </remarks>
    Task<IReadOnlySet<string>> GetDeletedSentKeysAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>
    /// The ids among <paramref name="rowIds"/> of boluses and carbs, live or deleted, whose duplicate group holds another
    /// record that is live: another source reports the same dose. It answers for copies a caller's history clamp hides too.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetRowsWithLiveCopiesAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>
    /// The legacy id of a live copy the Nightscout connector pulled into the duplicate group of the stored
    /// record <paramref name="recordId"/>, other than the record itself, or null: the id of the document
    /// upstream already holds for the record.
    /// </summary>
    Task<string?> GetPulledCopyLegacyIdAsync(Guid recordId, CancellationToken ct = default);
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
}
