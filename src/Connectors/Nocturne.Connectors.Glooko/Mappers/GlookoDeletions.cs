using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Models;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>Which stored rows the deleted records of an answer name.</summary>
internal static class GlookoDeletions
{
    /// <summary>
    /// The ids of the rows of the deleted ones of <paramref name="records"/>, without those a live record of the answer
    /// has too, because the row is then the live one's.
    /// </summary>
    public static HashSet<string> RowIds<T>(IReadOnlyCollection<T?> records, Func<T, string> idOf)
        where T : class, IGlookoDeletable =>
        [.. Ids(records, idOf, deleted: true).Except(Ids(records, idOf, deleted: false), StringComparer.Ordinal)];

    /// <summary>The ids of the deleted records, or of the live ones. A record whose id cannot be made names no row.</summary>
    public static List<string> Ids<T>(IEnumerable<T?> records, Func<T, string> idOf, bool deleted)
        where T : class, IGlookoDeletable
    {
        var ids = new List<string>();
        foreach (var record in records.Where(record => record is not null && record.IsDeleted == deleted))
        {
            try
            {
                ids.Add(idOf(record!));
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                // Without its guid and its time the record names no row.
            }
        }

        return ids;
    }

    /// <summary>
    /// The earliest raw time of the deleted ones of <paramref name="records"/> whose rows a live record can have too
    /// (<see cref="IGlookoDeletable.IsNamedByGuid"/>), or null when there is none.
    /// </summary>
    public static DateTime? UnsettledFrom<T>(IEnumerable<T?> records, Func<T, DateTime> rawTime)
        where T : class, IGlookoDeletable
    {
        DateTime? earliest = null;
        foreach (var record in records.Where(record => record is { IsDeleted: true, IsNamedByGuid: false }))
        {
            try
            {
                var raw = rawTime(record!);
                if (earliest is null || raw < earliest)
                    earliest = raw;
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                // It names no row, so nothing is removed for it.
            }
        }

        return earliest;
    }
}
