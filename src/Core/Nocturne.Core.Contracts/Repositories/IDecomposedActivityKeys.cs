using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// The ids the records an <see cref="Activity"/> decomposes into are stored under: which ids are held
/// against a re-upload and by whom, which a source stored in a window, the upstream fingerprints its
/// rows carry, and the delete of the ones it no longer holds. An activity is stored as a state span,
/// heart rate, step count or sleep session, each under the activity's id.
/// </summary>
/// <remarks>
/// A sleep session counts only when an activity stored it, so a session a wearable recorded under the same id
/// does not hold it. One whose row names no connector, as those stored before the row kept one, is held and
/// is none of a source's stored ids, fingerprints or deletes.
/// </remarks>
public interface IDecomposedActivityKeys : IFingerprintedLegacyKeys, IWriteBackSentKeys
{
    /// <summary>
    /// The ids of <paramref name="source"/>'s live activities whose time falls in
    /// [<paramref name="from"/>, <paramref name="to"/>], each with that time.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetStoredFromSourceAsync(
        string source, DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// Those of <paramref name="ids"/>, legacy ids or uuids of rows, whose live activity upstream holds, as it accepted a send
    /// of it, each with what its row keeps of the sends (<see cref="WriteBackFingerprint.Stored"/>).
    /// </summary>
    /// <param name="ids">The ids asked for.</param>
    /// <param name="orHeldBefore">
    /// Whether those that came from a Nightscout site, pulled or imported, are among them too, and those upstream held until
    /// a delete took the document away: a restored one goes there again.
    /// </param>
    /// <param name="ct">Cancels the operation.</param>
    Task<IReadOnlyDictionary<string, string?>> GetHeldUpstreamAsync(
        IReadOnlyCollection<string> ids, bool orHeldBefore = false, CancellationToken ct = default);

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetLegacyIdsWriteBackMaySendAsync" />
    /// <remarks>
    /// A heart rate, step count or sleep session row is among them only once it keeps something of write-back:
    /// a send, or the upstream copy an edit began to replace.
    /// </remarks>
    Task<IEnumerable<WriteBackSendable>> GetLegacyIdsWriteBackMaySendAsync(
        IReadOnlyCollection<string> legacyIds, string skippedSource, CancellationToken ct = default);

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.FindUnkeyedOwnIdsAsync" />
    /// <remarks>An activity stored as a state span, heart rate or step count is among them, and only under its whole uuid.</remarks>
    Task<IEnumerable<UnkeyedOwnId>> FindUnkeyedOwnIdsAsync(
        IReadOnlyCollection<string> ids, string skippedSource, CancellationToken ct = default);

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.AdoptOwnIdsAsync" />
    /// <remarks>A heart rate or step count is written by its uuid as it is, so it takes the id without storing it.</remarks>
    /// <returns>The ids a stored record took.</returns>
    Task<IReadOnlyCollection<string>> AdoptOwnIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <summary>
    /// Deletes <paramref name="source"/>'s live activities under <paramref name="ids"/>, attributed as the
    /// scope's audit actor attributes it. Other sources' rows are left alone.
    /// </summary>
    /// <returns>The ids whose rows were deleted.</returns>
    Task<IReadOnlySet<string>> DeleteFromSourceAsync(string source, IReadOnlySet<string> ids, CancellationToken ct = default);

    /// <summary>
    /// As <see cref="DeleteFromSourceAsync"/>, for the activities stored as state spans alone. One a person edited stays.
    /// </summary>
    /// <param name="source">The connector whose activities go.</param>
    /// <param name="ids">Their ids.</param>
    /// <param name="auditedSince">As for <see cref="ILegacyKeyedRepository{TRecord}.GetNewestCopiedAsync"/>.</param>
    /// <param name="ct">Stops the write.</param>
    /// <returns>The ids whose rows were deleted.</returns>
    Task<IReadOnlySet<string>> WithdrawUneditedSpansAsync(
        string source, IReadOnlySet<string> ids, DateTime? auditedSince, CancellationToken ct = default);
}
