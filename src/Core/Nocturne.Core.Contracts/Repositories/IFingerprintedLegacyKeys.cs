using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// The lookups a connector publisher needs to write a record it already holds again only when its
/// source changed it: what holds an id, and the upstream fingerprints the source's rows carry.
/// </summary>
public interface IFingerprintedLegacyKeys
{
    /// <summary>
    /// The ids among <paramref name="legacyIds"/> a re-upload would find stored, from any source, and of
    /// those the ones held only by a record the user deleted.
    /// </summary>
    Task<HeldLegacyIds> GetHeldLegacyIdsAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <summary>
    /// The upstream fingerprint of each of <paramref name="source"/>'s live rows under
    /// <paramref name="legacyIds"/>, by legacy id. An id with no such row is absent.
    /// </summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string?>>> GetFingerprintsFromSourceAsync(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <summary>
    /// Stamps <paramref name="source"/>'s rows under each legacy id of <paramref name="fingerprints"/>
    /// that carry no fingerprint yet, in one transaction.
    /// </summary>
    Task StampUnfingerprintedAsync(
        string source, IReadOnlyDictionary<string, string> fingerprints, CancellationToken ct = default);
}
