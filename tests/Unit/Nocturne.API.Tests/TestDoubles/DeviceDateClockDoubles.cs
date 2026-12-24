using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Devices;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Models.Timezones;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.TestDoubles;

internal static class DeviceDateClockDoubles
{
    /// <summary>No timeline and no profile zone: every instant resolves to its UTC date.</summary>
    public static DeviceDateClockResolver Utc() => Resolver();

    /// <summary>A timeline whose one entry puts every instant in <paramref name="ianaZone"/>.</summary>
    public static DeviceDateClockResolver Timeline(string ianaZone) =>
        Resolver(timeline: [new TimezoneTimelineEntry { Id = Guid.NewGuid(), EffectiveFrom = DateTime.MinValue, Timezone = ianaZone }]);

    public static DeviceDateClockResolver Resolver(string? profileZone = null, IReadOnlyList<TimezoneTimelineEntry>? timeline = null, CategoryReadContext? readContext = null)
    {
        var therapy = Therapy(profileZone);
        var context = readContext ?? new CategoryReadContext();
        var timelines = Timelines(timeline ?? []);
        var share = new ShareClockDouble(therapy, timelines);
        return new DeviceDateClockResolver(
            timelines,
            new TenantClockResolver(therapy, context, share, NullLogger<TenantClockResolver>.Instance),
            context,
            share);
    }

    public static TenantClockResolver TenantClock(string? profileZone = null)
    {
        var therapy = Therapy(profileZone);
        return new TenantClockResolver(
            therapy, new CategoryReadContext(), new ShareClockDouble(therapy, Timelines([])),
            NullLogger<TenantClockResolver>.Instance);
    }

    private static ITherapySettingsResolver Therapy(string? zone)
    {
        var therapy = new Mock<ITherapySettingsResolver>();
        therapy
            .Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(zone);
        return therapy.Object;
    }

    public static ITimezoneTimelineService Timelines(IReadOnlyList<TimezoneTimelineEntry> entries)
    {
        var timelines = new Mock<ITimezoneTimelineService>();
        timelines
            .Setup(s => s.GetResolverAsync(It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TimezoneTimeline(entries));
        return timelines.Object;
    }
}
