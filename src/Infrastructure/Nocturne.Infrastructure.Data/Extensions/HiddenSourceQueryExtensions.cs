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
        where T : class, IObservationTimestamped, ISyncDedupable, IOriginSourced
    {
        foreach (var (name, starts, ends) in hidden.Sources)
        {
            var parts = HealthSourceName.Parse(name);
            var (source, origin) = parts;
            if (parts.IsCopied)
            {
                query = query.Where(e => e.DataSource != source || e.OriginSource != origin
                    || StatisticsExclusions.AtOrBefore(e.Timestamp, starts) <= StatisticsExclusions.AtOrBefore(e.Timestamp, ends));
                continue;
            }

            query = source is null
                ? query.Where(e => e.DataSource != null
                    || StatisticsExclusions.AtOrBefore(e.Timestamp, starts) <= StatisticsExclusions.AtOrBefore(e.Timestamp, ends))
                : query.Where(e => e.DataSource != source
                    || StatisticsExclusions.AtOrBefore(e.Timestamp, starts) <= StatisticsExclusions.AtOrBefore(e.Timestamp, ends));
        }

        return query;
    }
}
