using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Extensions;

public static class EntryDeleteQuery
{
    /// <summary>Legacy dateString has millisecond precision even when the stored instant has more.</summary>
    public static IQueryable<TEntity> MatchingEntry<TEntity>(
        this IQueryable<TEntity> entries, string clientId, DateTime timestamp, Guid? onlyId = null)
        where TEntity : V4TimeSeriesEntityBase
    {
        if (onlyId is { } id)
            entries = entries.Where(e => e.Id == id);

        var end = timestamp.AddTicks(TimeSpan.TicksPerMillisecond - TimeSpan.TicksPerMicrosecond);
        // The length predicate also selects the partial index on uploader ids.
        return entries.Where(e => (e.Timestamp >= timestamp && e.Timestamp <= end)
            || (Jsonb.Text(e.AdditionalPropertiesJson, EntryUploadedFields.ClientId)!.Length == 36
                && Jsonb.Text(e.AdditionalPropertiesJson, EntryUploadedFields.ClientId) == clientId));
    }
}
