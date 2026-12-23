using System.Text.RegularExpressions;
using Nocturne.Core.Contracts;
using Nocturne.Core.Models.Queries;

namespace Nocturne.API.Helpers;

/// <summary>
/// The order a v1 read asks for: <c>sort[field]=1</c>, <c>sort[field]=-1</c> or <c>sort=field</c>, with the
/// directions the MongoDB driver reads. No <c>sort</c> is newest first.
/// </summary>
/// <remarks>
/// NIGHTSCOUT-COMPAT: Nightscout sorts by any field. The stores here order by a record's time, which every
/// name in <see cref="FindQuery.TimeFields"/> and a profile's <c>startDate</c> stand for, and entries by
/// <c>sgv</c> too. Another field is refused, since a page of the wrong records would look like the right ones. Only the first field orders;
/// a later one would decide between records of the same time.
/// </remarks>
/// <param name="Field">The field a page is cut by.</param>
/// <param name="Descending">Whether the greatest value comes first.</param>
public sealed partial record LegacyReadSort(ReadSortField Field, bool Descending)
{
    /// <summary>Newest first, the order of a read that names none.</summary>
    public static readonly LegacyReadSort Default = new(ReadSortField.Time, Descending: true);

    /// <summary>
    /// The sort <paramref name="request"/> asks of <paramref name="collection"/>, or <see cref="Default"/>
    /// when it asks for none or for one <see cref="Refusal"/> refuses.
    /// </summary>
    public static LegacyReadSort Of(HttpRequest? request, string collection) => Read(request, collection).Sort ?? Default;

    /// <summary>Why the sort <paramref name="request"/> asks for cannot be served, or <c>null</c> when it can.</summary>
    /// <param name="request">The request.</param>
    /// <param name="collection">The v1 collection it reads.</param>
    public static string? Refusal(HttpRequest request, string collection) =>
        Read(request, collection).Refusal;

    private static (LegacyReadSort? Sort, string? Refusal) Read(HttpRequest? request, string collection)
    {
        var parameter = request?.Query.FirstOrDefault(p =>
            (p.Key == "sort" || p.Key.StartsWith("sort[", StringComparison.Ordinal)) && !string.IsNullOrEmpty(p.Value));
        if (parameter is not { Key: { } key } found)
            return (null, null);

        var (field, direction) = key == "sort"
            ? (found.Value.ToString(), "1")
            : (SortKey().Match(key).Groups[1].Value, found.Value.ToString());

        var ownField = collection.ToLowerInvariant() switch
        {
            "entries" => "sgv",
            "profile" => "startDate",
            _ => null,
        };
        if (!FindQuery.TimeFields.Contains(field) && (ownField is null || field != ownField))
        {
            var supported = string.Join(", ", FindQuery.TimeFields.Append(ownField).OfType<string>());
            return (null, $"Sorting by '{field}' is not supported. Supported fields: {supported}.");
        }

        bool? descending = direction.ToLowerInvariant() switch
        {
            "1" or "asc" or "ascending" => false,
            "-1" or "desc" or "descending" => true,
            _ => null,
        };
        return descending is { } isDescending
            ? (new LegacyReadSort(field == "sgv" ? ReadSortField.Sgv : ReadSortField.Time, isDescending), null)
            : (null, $"Invalid sort direction: {direction}. Use 1 for ascending or -1 for descending.");
    }

    [GeneratedRegex(@"^sort\[([^\[\]]+)\]$")]
    private static partial Regex SortKey();
}
