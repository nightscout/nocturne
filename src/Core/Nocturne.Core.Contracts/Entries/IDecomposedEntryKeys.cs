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
    /// The ids among <paramref name="entries"/> a reading of another type is stored under, live or deleted by
    /// the system (as an edit that changes its type deletes it): those of readings whose type was changed,
    /// which are stored anew in the table of their new type.
    /// </summary>
    Task<IReadOnlySet<string>> GetRetypedAsync(IReadOnlyCollection<Entry> entries, CancellationToken ct = default);

    /// <summary>
    /// The entry types (<c>sgv</c>, <c>mbg</c>, <c>cal</c>) whose live readings hold each of
    /// <paramref name="correlationIds"/> that any live reading holds.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlySet<string>>> GetLiveTypesByCorrelationIdAsync(
        IReadOnlyCollection<Guid> correlationIds, CancellationToken ct = default);
}
