using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Entries;

/// <summary>
/// The legacy ids the readings an <see cref="Entry"/> decomposes into (sensor glucose, meter glucose,
/// calibrations) are stored under: which ids are held against a re-upload and by whom, which a source
/// stored in a window, and the upstream fingerprints its rows carry.
/// </summary>
public interface IDecomposedEntryKeys : IFingerprintedLegacyKeys
{
    /// <summary>
    /// The legacy ids of <paramref name="source"/>'s live readings whose time falls in
    /// [<paramref name="from"/>, <paramref name="to"/>], each with that time.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetStoredFromSourceAsync(
        string source, DateTime from, DateTime to, CancellationToken ct = default);
}
