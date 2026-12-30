using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Entries;

/// <summary>
/// The legacy ids the readings an <see cref="Entry"/> decomposes into (sensor glucose, meter glucose,
/// calibrations) are stored under: which ids are held against a re-upload and by whom, which a source
/// stored in a window, the upstream fingerprints its rows carry, and what write-back sent of them.
/// </summary>
public interface IDecomposedEntryKeys : IFingerprintedLegacyKeys, IWriteBackSentKeys
{
    /// <summary>
    /// The legacy ids of <paramref name="source"/>'s live readings whose time falls in
    /// [<paramref name="from"/>, <paramref name="to"/>], each with that time.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetStoredFromSourceAsync(
        string source, DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// Up to two live readings matching the uploader id or the millisecond across all entry types.
    /// A second match makes a single-entry delete ambiguous.
    /// </summary>
    Task<IReadOnlyList<EntryDeleteMatch>> GetDeleteMatchesAsync(
        string clientId, DateTime timestamp, CancellationToken ct = default);

    /// <summary>
    /// The ids among <paramref name="entries"/> a reading of another type is stored under, live or deleted by
    /// the system (as an edit that changes its type deletes it): those of readings whose type was changed,
    /// which are stored anew in the table of their new type.
    /// </summary>
    Task<IReadOnlySet<string>> GetRetypedAsync(IReadOnlyCollection<Entry> entries, CancellationToken ct = default);

    /// <summary>
    /// The ids among <paramref name="legacyIds"/> whose document upstream holds for a deleted reading of
    /// <paramref name="source"/>: upstream accepted a send of it (<see cref="WriteBackFingerprint.SendAccepted"/>), and no
    /// live reading has the id. The original of one that was pulled or imported is not Nocturne's to remove for its source.
    /// </summary>
    Task<IReadOnlyCollection<string>> GetSentIdsOfDeletedAsync(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);
}

/// <summary>The stored row id and v1 entry type of a reading.</summary>
public sealed record EntryDeleteMatch(Guid Id, string Type);
