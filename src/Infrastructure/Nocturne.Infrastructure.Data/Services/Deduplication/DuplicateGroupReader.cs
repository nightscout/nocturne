using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Services.Deduplication;

/// <inheritdoc />
public sealed class DuplicateGroupReader(INocturneDbContextFactory contexts) : IDuplicateGroupReader
{
    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> GetSurvivorsAsync(
        RecordType recordType, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
            return new Dictionary<Guid, IReadOnlyList<Guid>>();

        await using var db = await contexts.CreateAsync(cancellationToken);
        return await DuplicateGroupPrimaries.SurvivorsAsync(db, recordType, [.. ids.Distinct()], cancellationToken);
    }
}
