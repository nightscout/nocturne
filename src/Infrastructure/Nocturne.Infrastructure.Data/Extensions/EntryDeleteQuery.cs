using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Extensions;

internal static class EntryDeleteQuery
{
    /// <summary>Legacy dateString has millisecond precision even when the stored instant has more.</summary>
    public static IQueryable<TEntity> MatchingEntry<TEntity>(
        this IQueryable<TEntity> entries, string clientId, DateTime timestamp)
        where TEntity : V4TimeSeriesEntityBase
    {
        var match = JsonSerializer.Serialize(new Dictionary<string, string> { [EntryUploadedFields.ClientId] = clientId });
        var end = timestamp.AddTicks(TimeSpan.TicksPerMillisecond - 1);
        return entries.Where(e => (e.Timestamp >= timestamp && e.Timestamp <= end)
            || EF.Functions.JsonContains(e.AdditionalPropertiesJson!, match));
    }
}
