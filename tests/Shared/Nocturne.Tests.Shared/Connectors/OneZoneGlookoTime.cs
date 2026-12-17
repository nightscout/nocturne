using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Core.Models.Timezones;

namespace Nocturne.Tests.Shared.Connectors;

/// <summary>Glooko's time conversion for a tenant whose time zone history is one zone from the start.</summary>
public static class OneZoneGlookoTime
{
    public static GlookoTimeMapper In(string zone)
    {
        var time = new GlookoTimeMapper(new GlookoConnectorConfiguration(), NullLogger.Instance);
        time.UseTimeline(new TimezoneTimeline([new TimezoneTimelineEntry { Timezone = zone, EffectiveFrom = DateTime.MinValue }]));
        return time;
    }
}
