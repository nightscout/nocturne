using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.DeviceStatuses;

/// <summary>
/// The legacy ids the snapshots a <see cref="DeviceStatus"/> decomposes into (APS, pump, uploader) are stored
/// under: which ids are held against a re-upload and by whom, which a source stored in a window, and the
/// upstream fingerprints its rows carry.
/// </summary>
/// <remarks>
/// An id is also held when it is the 24-hex prefix a held uuid-shaped legacy id is written back under. It is
/// never one of a source's, whose rows go by the id the source serves.
/// </remarks>
public interface IDecomposedDeviceStatusKeys : IFingerprintedLegacyKeys
{
    /// <summary>
    /// What the snapshots of a status carry in place of a fingerprint while the reconcile writes it. A write is
    /// several commits, the snapshots first, and one that stops between them must read as not done. No fingerprint
    /// equals it, so the next read of the status writes it again.
    /// </summary>
    /// <remarks>
    /// The crawl's create does without: a page that fails is owed and created again whole, held or not, and a second
    /// statement for each of its statuses would add to a long import.
    /// </remarks>
    const string WriteUnderWay = "write under way";

    /// <summary>
    /// Gives each of <paramref name="source"/>'s snapshots that carry <see cref="WriteUnderWay"/> the fingerprint
    /// <paramref name="fingerprints"/> holds for its legacy id: that of the document it was written from.
    /// </summary>
    Task FinishWriteAsync(string source, IReadOnlyDictionary<string, string> fingerprints, CancellationToken ct = default);

    /// <summary>
    /// The legacy ids of <paramref name="source"/>'s live snapshots whose time falls in
    /// [<paramref name="from"/>, <paramref name="to"/>], each with that time.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetStoredFromSourceAsync(
        string source, DateTime from, DateTime to, CancellationToken ct = default);
}
