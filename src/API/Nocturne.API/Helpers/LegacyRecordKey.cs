using System.Diagnostics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;

namespace Nocturne.API.Helpers;

/// <summary>One way a client-sent id may name a stored record.</summary>
internal abstract record LegacyRecordKey
{
    public sealed record RecordId(Guid Id) : LegacyRecordKey;

    public sealed record LegacyId(string Id) : LegacyRecordKey;

    public sealed record RecordIdPrefix(Guid Low, Guid High) : LegacyRecordKey;

    public sealed record LegacyIdUuidPrefix(string ObjectId) : LegacyRecordKey;

    public sealed record LegacyIdHash(string ObjectId) : LegacyRecordKey;

    /// <summary>
    /// A UUID is a record's own id or a client's legacy id. A 24-hex id is a client's legacy id, the
    /// prefix of a record's own id (the id reads serve), or the coerced legacy id an older create
    /// echoed.
    /// </summary>
    internal static IEnumerable<LegacyRecordKey> For(string id)
    {
        if (Guid.TryParse(id, out var guid))
        {
            yield return new RecordId(guid);
            yield return new LegacyId(LegacyIdCase.Stored(id)!);
            yield break;
        }

        yield return new LegacyId(id);

        if (MongoObjectId.TryGetGuidPrefixRange(id, out var low, out var high))
        {
            yield return new RecordIdPrefix(low, high);
            yield return new LegacyIdUuidPrefix(id);
            yield return new LegacyIdHash(id);
        }
    }

    /// <summary>
    /// The record of <paramref name="found"/> <see cref="FindInAsync{T}"/> would return for this key: any
    /// one stored under a legacy id, else the first by id of those a prefix or range admits.
    /// </summary>
    internal IV4Record? Resolve(IReadOnlyList<IV4Record> found)
    {
        var named = found.Where(Names);
        return this is LegacyId
            ? named.FirstOrDefault()
            : named.OrderBy(r => r.Id.ToString("N"), StringComparer.Ordinal).FirstOrDefault();
    }

    private bool Names(IV4Record record) => this switch
    {
        RecordId k => record.Id == k.Id,
        LegacyId k => record.LegacyId == k.Id,
        RecordIdPrefix k => string.CompareOrdinal(record.Id.ToString("N"), k.Low.ToString("N")) >= 0
            && string.CompareOrdinal(record.Id.ToString("N"), k.High.ToString("N")) <= 0,
        LegacyIdUuidPrefix k => record.LegacyId is { } legacyId && LegacyWireIdLookups.HasUuidPrefix(legacyId, k.ObjectId),
        LegacyIdHash k => record.LegacyId is { } legacyId && MongoObjectId.Coerce(legacyId) == k.ObjectId,
        _ => throw new UnreachableException(),
    };

    internal async Task<T?> FindInAsync<T>(ILegacyKeyedRepository<T> repository, CancellationToken ct)
        where T : class, IV4Record =>
        this switch
        {
            RecordId k => await repository.GetByIdAsync(k.Id, ct),
            LegacyId k => await repository.GetByLegacyIdAsync(k.Id, ct),
            RecordIdPrefix k => await repository.GetByGuidRangeAsync(k.Low, k.High, ct),
            LegacyIdUuidPrefix k => await repository.GetByLegacyIdUuidPrefixAsync(k.ObjectId, ct),
            LegacyIdHash k => await repository.GetByLegacyIdHashAsync(k.ObjectId, ct),
            _ => throw new UnreachableException(),
        };
}
