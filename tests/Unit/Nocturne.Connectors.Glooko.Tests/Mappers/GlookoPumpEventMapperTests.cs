using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Timezones;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>
/// Verifies the SSV2 pumps/events → DeviceEvent mapping: known types map to the strongly-typed enum,
/// unrecognised/soft-deleted events are dropped, timestamps are fake-UTC corrected, and the
/// SyncIdentifier is guid-stable for upserts.
/// </summary>
public class GlookoPumpEventMapperTests
{
    private const string ConnectorSource = "glooko_test";

    private static GlookoPumpEventMapper Mapper(TimezoneTimeline? timeline = null, double offset = 0)
    {
        var config = new GlookoConnectorConfiguration { TimezoneOffset = offset };
        var timeMapper = OneZoneGlookoTime.Unzoned(config);
        if (timeline is not null)
            timeMapper.UseTimeline(timeline);
        return new GlookoPumpEventMapper(ConnectorSource, timeMapper, NullLogger.Instance);
    }

    private static GlookoPumpEvent Evt(string? type, string? ts = "2026-03-18T00:03:12.000Z",
        string? guid = "g1", bool softDeleted = false) =>
        new() { Type = type, PumpTimestamp = ts, Guid = guid, SoftDeleted = softDeleted };

    [Fact]
    public void MapsKnownTypeToDeviceEventTypeAndKeysOnGuid()
    {
        var result = Mapper().TransformPumpEventsToDeviceEvents([Evt("reservoir_change", guid: "abc")]).Single();

        result.EventType.Should().Be(DeviceEventType.ReservoirChange);
        result.SyncIdentifier.Should().Be("glooko_event_abc");
        result.LegacyId.Should().Be("glooko_event_abc");
        result.Notes.Should().Be("reservoir_change");
    }

    [Theory]
    [InlineData("set_site_change", DeviceEventType.SiteChange)]
    [InlineData("cannula_change", DeviceEventType.CannulaChange)]
    [InlineData("pod_change", DeviceEventType.PodChange)]
    [InlineData("rewind", DeviceEventType.Rewind)]
    [InlineData("pump_suspend", DeviceEventType.PumpSuspend)]
    [InlineData("pump_resume", DeviceEventType.PumpResume)]
    [InlineData("pod_activated", DeviceEventType.PodActivated)]
    [InlineData("pod_deactivated", DeviceEventType.PodDeactivated)]
    [InlineData("insulin_change", DeviceEventType.InsulinChange)]
    [InlineData("time_changed", DeviceEventType.TimeChanged)]
    [InlineData("site_change", DeviceEventType.SiteChange)]
    [InlineData("infusion_set_change", DeviceEventType.SiteChange)]
    [InlineData("cannula_fill", DeviceEventType.CannulaChange)]
    [InlineData("battery_change", DeviceEventType.PumpBatteryChange)]
    [InlineData("pump_battery_change", DeviceEventType.PumpBatteryChange)]
    [InlineData("prime", DeviceEventType.TubePriming)]
    [InlineData("tube_prime", DeviceEventType.TubePriming)]
    [InlineData("tube_priming", DeviceEventType.TubePriming)]
    [InlineData("needle_prime", DeviceEventType.NeedlePriming)]
    [InlineData("needle_priming", DeviceEventType.NeedlePriming)]
    [InlineData("suspend", DeviceEventType.PumpSuspend)]
    [InlineData("resume", DeviceEventType.PumpResume)]
    [InlineData("date_changed", DeviceEventType.DateChanged)]
    [InlineData("profile_switch", DeviceEventType.ProfileSwitch)]
    public void MapsVariousKnownTypes(string type, DeviceEventType expected)
    {
        Mapper().TransformPumpEventsToDeviceEvents([Evt(type)]).Single().EventType.Should().Be(expected);
    }

    [Fact]
    public void SkipsUnrecognisedAndSoftDeletedEvents()
    {
        var input = new[]
        {
            Evt("reservoir_change", guid: "keep"),
            Evt("some_future_event_kind", guid: "unknown"),
            Evt("reservoir_change", guid: "deleted", softDeleted: true),
            Evt(null, guid: "nulltype"),
        };

        var result = Mapper().TransformPumpEventsToDeviceEvents(input).ToList();

        result.Should().ContainSingle().Which.SyncIdentifier.Should().Be("glooko_event_keep");
    }

    [Fact]
    public void NullCollection_ReturnsEmpty()
    {
        Mapper().TransformPumpEventsToDeviceEvents(null).Should().BeEmpty();
    }

    [Fact]
    public void WithoutGuid_FallsBackToRawTypeAndTimestampKey()
    {
        var result = Mapper().TransformPumpEventsToDeviceEvents(
            [Evt("reservoir_change", ts: "2026-03-18T00:03:12.000Z", guid: null)]).Single();

        result.SyncIdentifier.Should().Be("glooko_event_raw_reservoir_change_2026-03-18T00:03:12.000Z");
    }

    [Fact]
    public void CorrectsFakeUtcUsingSydneyTimeline()
    {
        var timeline = new TimezoneTimeline(
        [
            new TimezoneTimelineEntry { Timezone = "Australia/Sydney", EffectiveFrom = DateTime.MinValue },
        ]);

        // Fake-UTC midnight 2026-01-10 = local midnight Sydney (AEDT +11) -> 2026-01-09 13:00Z.
        var result = Mapper(timeline).TransformPumpEventsToDeviceEvents(
            [Evt("reservoir_change", ts: "2026-01-10T00:00:00.000Z")]).Single();

        result.Timestamp.Should().Be(new DateTime(2026, 1, 9, 13, 0, 0, DateTimeKind.Utc));
    }
}
