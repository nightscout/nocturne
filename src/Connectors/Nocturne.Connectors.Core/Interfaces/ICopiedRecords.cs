using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Core.Interfaces;

/// <summary>
///     The records a connector copied from another store under that store's own ids, for a connector that
///     follows what the other store deletes and corrects.
/// </summary>
public interface ICopiedRecords
{
    /// <summary>
    ///     The live records of <paramref name="source"/> timed at or before <paramref name="notAfter"/>, or all of
    ///     them when it is null, newest first and at most <paramref name="limit"/>.
    /// </summary>
    Task<IReadOnlyList<CopiedRecord>> GetNewestAsync<T>(
        string source, DateTime? notAfter, int limit, CancellationToken cancellationToken = default)
        where T : class, IV4Record;

    /// <summary>
    ///     The records of <paramref name="source"/> from <paramref name="from"/> to <paramref name="to"/> that a person
    ///     edited or deleted, by legacy id, each with its time.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetChangedByPersonAsync<T>(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
        where T : class, IV4Record;

    /// <summary>
    ///     Those of <paramref name="legacyIds"/> whose live record of <paramref name="source"/> a person edited, for a
    ///     type whose marks do not name every edit (<see cref="IPartlyMarkedEdits"/>): a connector that reads such a
    ///     record again leaves it whole. None for any other type, whose publish keeps the edited fields itself.
    /// </summary>
    Task<IReadOnlySet<string>> GetLeftWholeAsync<T>(
        IReadOnlyCollection<string> legacyIds, string source, CancellationToken cancellationToken = default)
        where T : class, IV4Record;

    /// <summary>Which of <paramref name="legacyIds"/> a live record holds, or one a person deleted.</summary>
    Task<HeldLegacyIds> GetHeldAsync<T>(
        IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
        where T : class, IV4Record;

    /// <summary>
    ///     Gives each live record of <paramref name="source"/> that a record names by legacy id the time and the values
    ///     of that record, where they differ. What a person edited stays: the field where the marks name every
    ///     edit, else the whole record (<see cref="IPartlyMarkedEdits"/>).
    /// </summary>
    /// <returns>Whether the store took the corrections.</returns>
    Task<bool> CorrectAsync<T>(
        IReadOnlyCollection<T> records, string source, CancellationToken cancellationToken = default)
        where T : class, IV4Record;

    /// <summary>
    ///     Soft-deletes the live records of <paramref name="source"/> under <paramref name="legacyIds"/> as a system
    ///     sweep, so the source can publish them again should they reappear. One a person edited stays.
    /// </summary>
    /// <returns>How many records were deleted.</returns>
    Task<int> DeleteAsync<T>(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
        where T : class, IV4Record;
}
