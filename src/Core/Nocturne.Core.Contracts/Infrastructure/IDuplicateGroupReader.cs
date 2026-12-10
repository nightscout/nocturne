using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Infrastructure;

/// <summary>Reads which records survive their duplicate groups.</summary>
public interface IDuplicateGroupReader
{
    /// <summary>
    /// Each of <paramref name="ids"/>, records of <paramref name="recordType"/>, that survives its
    /// duplicate group, with the other records of that group. A copy another record survives is
    /// absent, and a record that is not linked survives alone.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> GetSurvivorsAsync(
        RecordType recordType, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);
}
