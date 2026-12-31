using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>Tells which records stand for others that reads hide as copies.</summary>
/// <typeparam name="T">The V4 record type stored by this repository.</typeparam>
public interface ICopyNamingRepository<T> where T : class, IStandsForCopies
{
    /// <summary>
    /// Fills <see cref="IStandsForCopies.HiddenCopies"/> and <see cref="IStandsForCopies.ShownAsId"/> of
    /// <paramref name="records"/>, in a number of statements that does not grow with them. A copy that is deleted, or that
    /// the reader may not read, is not named. For a public share, which may not read what links the records, both stay null.
    /// </summary>
    Task NameCopiesAsync(IReadOnlyCollection<T> records, CancellationToken ct = default);
}
