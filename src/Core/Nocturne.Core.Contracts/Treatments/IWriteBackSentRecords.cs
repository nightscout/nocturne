using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Treatments;

/// <summary>
/// The upstream documents of each stored row's record a pull may bring back as an echo, by their
/// <see cref="WriteBackFingerprint"/>, in the list <see cref="WriteBackFingerprint.Stored"/> describes. A
/// row holds them only once upstream has accepted a send of its record, so their presence also answers
/// whether write-back ever sent it.
/// </summary>
public interface IWriteBackSends
{
    /// <summary>
    /// Stamps the live rows of each of <paramref name="records"/> with the documents upstream accepted
    /// it as (<see cref="WriteBackFingerprint.Accepted"/>).
    /// </summary>
    Task RecordSentAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default);

    /// <summary>
    /// Adds the documents each of <paramref name="records"/> is about to go upstream as to its live rows
    /// that already hold some (<see cref="WriteBackFingerprint.Sending"/>), before the send, so a pull
    /// during it, or after it fails part way, reads them as echoes. A row that holds none is left so.
    /// </summary>
    Task RecordSendingAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default);
}

/// <summary><see cref="IWriteBackSends"/> over the rows of treatments, with what an edit and a delete of one ask of them.</summary>
public interface IWriteBackSentRecords : IWriteBackSends
{
    /// <summary>The ids among <paramref name="legacyIds"/> whose record write-back has sent upstream.</summary>
    /// <remarks>
    /// It reads past the member history clamp, so its answer may only feed a decision made inside
    /// Nocturne, such as whether to remove a record upstream. It must never be returned to a caller: a
    /// clamped member would learn of a record dated before the window.
    /// </remarks>
    Task<IReadOnlySet<string>> GetSentUpstreamAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <summary>
    /// The ids among <paramref name="rowIds"/> of live treatment rows that hold what write-back sent
    /// upstream. Unlike <see cref="GetSentUpstreamAsync"/> it answers for those rows alone: a tombstone
    /// or another row under the same legacy id does not count.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetSentRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default);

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
/// The <see cref="WriteBackFingerprint"/> of the upstream document the send took the place of. A row that
/// holds none yet keeps it as an earlier send, which a pull that read it before this one can still bring back.
/// </param>
public sealed record WriteBackSentRecord(
    string? LegacyId, Guid? RecordId, IReadOnlyList<string> Documents, string? Replaced = null);
