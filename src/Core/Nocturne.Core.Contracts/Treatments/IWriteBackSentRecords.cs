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
    /// row left, is stamped on its own deleted row, so the copy upstream then holds can be removed.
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

/// <summary><see cref="IWriteBackSends"/> over the rows of treatments, with what an edit and a delete of one ask of them.</summary>
public interface IWriteBackSentRecords : IWriteBackSends
{
    /// <summary>
    /// The ids among <paramref name="rowIds"/> of live treatment rows that hold a send upstream accepted
    /// (<see cref="WriteBackFingerprint.SendAccepted"/>). It answers for those rows alone: a tombstone
    /// or another row under the same legacy id does not count.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetSentRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

    /// <summary>
    /// The legacy ids of those of <paramref name="rowIds"/> a person or a credential deleted, which hold a send
    /// upstream accepted: the copies a send that overlapped the delete may have left upstream. An id a live
    /// treatment row still holds is left out, and so is a row the Nightscout connector pulled or the system deleted.
    /// </summary>
    /// <remarks>
    /// None while one of <paramref name="rowIds"/> is live. The halves of a meal can hold different legacy ids and
    /// still be sent as one document, so removing it under the id of a deleted bolus would remove live carbs. That
    /// document then keeps the bolus: the carbs are sent under their own id, so no send writes over it while the bolus is deleted.
    /// </remarks>
    Task<IReadOnlySet<string>> GetDeletedSentLegacyIdsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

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
    string? LegacyId, Guid? RecordId, IReadOnlyList<string> Documents, string? Replaced = null, bool RecordAccepted = false);
