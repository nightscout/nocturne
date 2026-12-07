using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// The ids the records an <see cref="Activity"/> decomposes into are stored under: which ids are held
/// against a re-upload and by whom, which a source stored in a window, the upstream fingerprints its
/// rows carry, and the delete of the ones it no longer holds. An activity is stored as a state span,
/// heart rate, step count or sleep session, each under the activity's id.
/// </summary>
/// <remarks>
/// A sleep session counts only as held. Its row names no connector, so no source's stored ids,
/// fingerprints or deletes reach it.
/// </remarks>
public interface IDecomposedActivityKeys
{
    /// <summary>
    /// The ids among <paramref name="ids"/> a re-upload would find held by any of the four tables, from
    /// any source, and of those the ones held only by a record the user deleted. A sleep session counts
    /// only when an activity stored it, so a session of another source under the same id does not hold it.
    /// </summary>
    Task<HeldLegacyIds> GetHeldLegacyIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <inheritdoc cref="Entries.IDecomposedEntryKeys.GetFingerprintsFromSourceAsync"/>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string?>>> GetFingerprintsFromSourceAsync(
        string source, IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <inheritdoc cref="IDecomposedTreatmentKeys.StampUnfingerprintedAsync"/>
    Task StampUnfingerprintedAsync(
        string source, IReadOnlyDictionary<string, string> fingerprints, CancellationToken ct = default);

    /// <summary>
    /// The ids of <paramref name="source"/>'s live activities whose time falls in
    /// [<paramref name="from"/>, <paramref name="to"/>], each with that time.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetStoredFromSourceAsync(
        string source, DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// Deletes <paramref name="source"/>'s live activities under <paramref name="ids"/>, attributed as the
    /// scope's audit actor attributes it. Other sources' rows are left alone.
    /// </summary>
    /// <returns>The ids whose rows were deleted.</returns>
    Task<IReadOnlySet<string>> DeleteFromSourceAsync(string source, IReadOnlySet<string> ids, CancellationToken ct = default);
}
