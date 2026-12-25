using System.Collections.Concurrent;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Profiles.Resolvers;

/// <summary>
/// Resolves each timezone id once for the lifetime of one lookup closure. A failed resolution is costly
/// (exceptions, conversions, a scan of the system zones), so a closure called once per reading must not repeat it.
/// </summary>
/// <param name="logger">Told once of each id that names no zone.</param>
internal sealed class ZoneCache(ILogger? logger = null)
{
    private readonly ConcurrentDictionary<string, TimeZoneInfo?> _zones = new(StringComparer.Ordinal);

    /// <returns>The zone, or null for an empty id or one that names no zone, which a lookup reads as UTC.</returns>
    public TimeZoneInfo? Of(string? id) => string.IsNullOrEmpty(id) ? null : _zones.GetOrAdd(id, Resolve);

    // TimeZoneHelper resolves IANA/Windows IDs and mis-cased IANA IDs (e.g. "ETC/GMT-2").
    private TimeZoneInfo? Resolve(string id)
    {
        if (TimeZoneHelper.TryGetTimeZoneInfoFromId(id, out var zone))
            return zone;

        logger?.LogWarning("Timezone '{Timezone}' could not be resolved", id);
        return null;
    }
}
