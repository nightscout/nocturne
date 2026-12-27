using Nocturne.Core.Models.Queries;

namespace Nocturne.API.Helpers;

/// <summary>
/// Serves a find that names its records by <c>_id</c> as a read by id resolves each one. A client's own id
/// is stored beside the id a record is served under, so matching the served documents would not find it,
/// and would read the whole history to look.
/// </summary>
public static class FindById
{
    /// <summary>
    /// Most ids resolved one by one. Each lookup costs several queries, so a longer list is matched
    /// against the served documents.
    /// </summary>
    private const int MaxLookups = 100;

    /// <summary>
    /// The same for treatments and entries, whose lookup of an id nothing holds ends in a scan of every stored legacy
    /// id in each of their tables.
    /// </summary>
    public const int MaxScanningLookups = 20;

    /// <summary>
    /// <paramref name="find"/> with <c>identifier</c> read as <c>_id</c>: a record is served with the same value in
    /// both, so either name finds what the other does.
    /// </summary>
    public static FindQuery WithIdentifierAsId(this FindQuery find) => find.WithFieldRenamed("identifier", "_id");

    /// <summary>
    /// The ids <paramref name="find"/> names, or <see langword="null"/> when it is not one to resolve by
    /// id: it names none, names too many, or reads deleted records, which a read by id does not serve.
    /// </summary>
    public static IReadOnlyList<string>? NamedIds(FindQuery find, int maxLookups = MaxLookups) =>
        !find.ReadsDeleted && find.GetEqualityValues("_id") is { } ids && ids.Count <= maxLookups ? ids : null;

    /// <summary>The records <paramref name="ids"/> name that meet the find's other conditions, each once.</summary>
    /// <param name="find">The find.</param>
    /// <param name="ids">Its <see cref="NamedIds"/>.</param>
    /// <param name="read">Reads the record an id names.</param>
    /// <param name="key">The id a record is stored under.</param>
    /// <param name="ct">Cancels the lookups.</param>
    public static async Task<IReadOnlyCollection<T>> ResolveAsync<T>(
        FindQuery find,
        IReadOnlyList<string> ids,
        Func<string, CancellationToken, Task<T?>> read,
        Func<T, string?> key,
        CancellationToken ct) where T : class
    {
        var found = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (await read(id, ct) is { } record && key(record) is { } stored && find.MatchesAs(record, "_id", id))
                found.TryAdd(stored, record);
        }

        return found.Values;
    }
}
