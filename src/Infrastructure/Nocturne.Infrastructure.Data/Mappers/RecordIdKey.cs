using System.Linq.Expressions;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Mappers;

/// <summary>
/// The primary key a record's string id maps to, so a writer outside the mappers can find the row a
/// mapper stored under that id.
/// </summary>
public static class RecordIdKey
{
    /// <summary>
    /// The id itself when it is a GUID, a SHA1-derived GUID for any other string, or a new GUID for
    /// null or empty input.
    /// </summary>
    public static Guid ParseIdToGuid(string? id)
    {
        if (string.IsNullOrEmpty(id))
            return Guid.CreateVersion7();

        if (Guid.TryParse(id, out var guid))
            return guid;

        var hash = System.Security.Cryptography.SHA1.HashData(
            System.Text.Encoding.UTF8.GetBytes(id)
        );
        var guidBytes = new byte[16];
        Array.Copy(hash, guidBytes, 16);
        return new Guid(guidBytes);
    }

    /// <summary>
    /// Matches the row a mapper stored under <paramref name="id"/>: by the ObjectId kept in
    /// <see cref="IOriginalIdentified.OriginalId"/>, or by the key <see cref="ParseIdToGuid"/> derives.
    /// A null or empty id matches nothing.
    /// </summary>
    public static Expression<Func<T, bool>> Matching<T>(string? id)
        where T : IOriginalIdentified
    {
        if (string.IsNullOrEmpty(id))
            return _ => false;

        var key = ParseIdToGuid(id);
        return e => e.OriginalId == id || e.Id == key;
    }

    /// <summary>
    /// <see cref="Matching{T}"/> for the tables that keep the id in <see cref="ILegacyIdentified.LegacyId"/>.
    /// </summary>
    public static Expression<Func<T, bool>> MatchingLegacy<T>(string? id)
        where T : ILegacyIdentified
    {
        if (string.IsNullOrEmpty(id))
            return _ => false;

        var key = ParseIdToGuid(id);
        var forms = LegacyIdCase.LookupForms(id);
        return e => (e.LegacyId != null && forms.Contains(e.LegacyId)) || e.Id == key;
    }
}
