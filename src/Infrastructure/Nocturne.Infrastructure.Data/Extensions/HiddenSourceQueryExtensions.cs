using Nocturne.Core.Contracts.Health;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>Leaves out the records whose source does not own their day.</summary>
internal static class HiddenSourceQueryExtensions
{
    /// <remarks>
    /// A record is in a span when more spans of its source have started by its time than have ended, as in
    /// <see cref="StatisticsExclusions"/>.
    /// </remarks>
    public static IQueryable<T> ExceptHidden<T>(this IQueryable<T> query, HiddenSourceSpans hidden)
        where T : class, IObservationTimestamped, ISyncDedupable
    {
        foreach (var (source, starts, ends) in hidden.Sources)
        {
            query = source is null
                ? query.Where(e => e.DataSource != null
                    || StatisticsExclusions.AtOrBefore(e.Timestamp, starts) <= StatisticsExclusions.AtOrBefore(e.Timestamp, ends))
                : query.Where(e => e.DataSource != source
                    || StatisticsExclusions.AtOrBefore(e.Timestamp, starts) <= StatisticsExclusions.AtOrBefore(e.Timestamp, ends));
        }

        return query;
    }
}
