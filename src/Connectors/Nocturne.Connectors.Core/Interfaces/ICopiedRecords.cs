using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Core.Interfaces;

/// <summary>
///     The records a connector copied from another store under that store's own ids, for a connector that
///     follows what the other store deletes.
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

    /// <summary>Which of <paramref name="legacyIds"/> a live record holds, or one a person deleted.</summary>
    Task<HeldLegacyIds> GetHeldAsync<T>(
        IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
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
