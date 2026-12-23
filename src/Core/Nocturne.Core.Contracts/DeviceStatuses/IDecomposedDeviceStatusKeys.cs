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
    /// What the snapshots of a status carry in place of a fingerprint while it is rewritten. A rewrite is several
    /// commits, and one that stops between them must read as not done. No fingerprint equals it, so the
    /// next read of the status writes it again.
    /// </summary>
    const string RewriteUnderWay = "rewrite under way";

    /// <summary>
    /// Gives <paramref name="source"/>'s snapshots under <paramref name="legacyId"/> that carry
    /// <see cref="RewriteUnderWay"/> the <paramref name="fingerprint"/> of the document they were rewritten from.
    /// </summary>
    Task FinishRewriteAsync(string source, string legacyId, string fingerprint, CancellationToken ct = default);

    /// <summary>
    /// The legacy ids of <paramref name="source"/>'s live snapshots whose time falls in
    /// [<paramref name="from"/>, <paramref name="to"/>], each with that time.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetStoredFromSourceAsync(
        string source, DateTime from, DateTime to, CancellationToken ct = default);
}
