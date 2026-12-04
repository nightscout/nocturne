using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Entries;

/// <summary>
/// The legacy ids the readings an <see cref="Entry"/> decomposes into (sensor glucose, meter glucose,
/// calibrations) are stored under: which ids are held against a re-upload and by whom, which a source
/// stored in a window, and the upstream fingerprints its rows carry.
/// </summary>
public interface IDecomposedEntryKeys
{
    /// <inheritdoc cref="IDecomposedTreatmentKeys.GetHeldLegacyIdsAsync"/>
    Task<HeldLegacyIds> GetHeldLegacyIdsAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <summary>
    /// The upstream fingerprint of each of <paramref name="source"/>'s live rows under
    /// <paramref name="legacyIds"/>, by legacy id. An id with no such row is absent.
    /// </summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string?>>> GetFingerprintsFromSourceAsync(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <inheritdoc cref="IDecomposedTreatmentKeys.StampUnfingerprintedAsync"/>
    Task StampUnfingerprintedAsync(
        string source, IReadOnlyDictionary<string, string> fingerprints, CancellationToken ct = default);

    /// <summary>
    /// The legacy ids of <paramref name="source"/>'s live readings whose time falls in
    /// [<paramref name="from"/>, <paramref name="to"/>], each with that time.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetStoredFromSourceAsync(
        string source, DateTime from, DateTime to, CancellationToken ct = default);
}
