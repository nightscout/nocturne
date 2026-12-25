using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Core.Models.Timezones;

namespace Nocturne.Tests.Shared.Connectors;

/// <summary>Glooko's time conversion as a test builds it: for one zone, or with no timeline at all.</summary>
public static class OneZoneGlookoTime
{
    /// <summary>A tenant whose time zone history is one zone from the start.</summary>
    public static GlookoTimeMapper In(string zone)
    {
        var time = Unzoned();
        time.UseTimeline(new TimezoneTimeline([new TimezoneTimelineEntry { Timezone = zone, EffectiveFrom = DateTime.MinValue }]));
        return time;
    }

    /// <summary>
    /// A mapper with no timeline, which converts by the configuration's
    /// <see cref="GlookoConnectorConfiguration.TimezoneOffset"/>.
    /// </summary>
    public static GlookoTimeMapper Unzoned(GlookoConnectorConfiguration? config = null, ILogger? logger = null) =>
        new(config ?? new GlookoConnectorConfiguration(), logger ?? NullLogger.Instance);
}
