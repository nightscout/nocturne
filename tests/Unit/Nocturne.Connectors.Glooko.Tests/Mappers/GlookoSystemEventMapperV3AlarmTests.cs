using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>
/// Covers <see cref="GlookoSystemEventMapper.TransformV3ToSystemEvents"/> — the v3 graph
/// <c>pumpAlarm</c> series → <see cref="SystemEvent"/>. Glooko populates the point's <c>name</c>
/// and <c>alarmSeverity</c> (not the older <c>alarmType</c>/<c>data.alarmCode</c>/<c>label</c>
/// fields), so an alarm must carry its real name and severity through rather than collapsing to an
/// Info "Unknown alarm".
/// </summary>
[Trait("Category", "Unit")]
public class GlookoSystemEventMapperV3AlarmTests
{
    private readonly GlookoSystemEventMapper _mapper;

    public GlookoSystemEventMapperV3AlarmTests()
    {
        var logger = Mock.Of<ILogger>();
        var timeMapper = OneZoneGlookoTime.Unzoned(logger: logger);
        _mapper = new GlookoSystemEventMapper("glooko-connector", timeMapper, logger);
    }

    private static GlookoV3GraphResponse Response(params GlookoV3AlarmDataPoint[] alarms) => new()
    {
        Series = new GlookoV3Series { PumpAlarm = alarms },
    };

    private static GlookoV3AlarmDataPoint Alarm(string? name, string? severity, long x = 1_783_982_636) => new()
    {
        X = x,
        Name = name,
        AlarmSeverity = severity,
    };

    [Fact]
    public void Transform_CarriesNameAndSeverity_NotUnknownAlarm()
    {
        var events = _mapper.TransformV3ToSystemEvents(Response(Alarm("Occlusion", "hazard")));

        events.Should().ContainSingle();
        var e = events[0];
        e.Code.Should().Be("Occlusion");
        e.Description.Should().Be("Occlusion");
        e.Category.Should().Be(SystemEventCategory.Pump);
        e.EventType.Should().Be(SystemEventType.Hazard);
        e.Mills.Should().BeGreaterThan(0);
        e.Metadata!["severity"].Should().Be("hazard");
    }

    [Theory]
    [InlineData("hazard", SystemEventType.Hazard)]
    [InlineData("HAZARD", SystemEventType.Hazard)]
    [InlineData("warning", SystemEventType.Warning)]
    [InlineData("info", SystemEventType.Info)]
    [InlineData("information", SystemEventType.Info)]
    [InlineData("informational", SystemEventType.Info)]
    [InlineData("critical", SystemEventType.Alarm)] // unknown severity string → most severe default
    public void Transform_MapsSeverityToEventType(string severity, SystemEventType expected)
    {
        var events = _mapper.TransformV3ToSystemEvents(Response(Alarm("Low Battery", severity)));

        events.Should().ContainSingle();
        events[0].EventType.Should().Be(expected);
    }

    [Fact]
    public void Transform_WithoutSeverity_FallsBackToNameKeywordHeuristic()
    {
        // A payload missing alarmSeverity still classifies by the alarm name: an occlusion is an
        // Alarm, a low battery a Warning.
        var events = _mapper.TransformV3ToSystemEvents(Response(
            Alarm("Occlusion", severity: null, x: 100),
            Alarm("Low Battery", severity: null, x: 200)));

        events.Should().HaveCount(2);
        events.Single(e => e.Code == "Occlusion").EventType.Should().Be(SystemEventType.Alarm);
        events.Single(e => e.Code == "Low Battery").EventType.Should().Be(SystemEventType.Warning);
    }

    [Theory]
    [InlineData("Cartridge Empty", SystemEventType.Alarm)]
    [InlineData("Low Reservoir", SystemEventType.Warning)]
    [InlineData("Sensor expired", SystemEventType.Warning)]
    [InlineData("Replace battery", SystemEventType.Warning)]
    [InlineData("Pump paired", SystemEventType.Info)]
    public void Transform_WithoutSeverity_TheNameTellsTheKind(string name, SystemEventType expected)
    {
        var events = _mapper.TransformV3ToSystemEvents(Response(Alarm(name, severity: null)));

        events.Should().ContainSingle().Which.EventType.Should().Be(expected);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("label")]
    [InlineData("alarmType")]
    [InlineData("alarmDescription")]
    public void Transform_WithoutSeverity_TheKindComesFromTheTextThatIsStored(string field)
    {
        var alarm = Alarm(field == "name" ? "Occlusion" : " ", severity: null);
        alarm.Label = field == "label" ? "Occlusion" : null;
        alarm.AlarmType = field == "alarmType" ? "Occlusion" : null;
        alarm.Data = field == "alarmDescription" ? new GlookoV3AlarmData { AlarmDescription = "Occlusion" } : null;

        var stored = _mapper.TransformV3ToSystemEvents(Response(alarm)).Should().ContainSingle().Which;

        (stored.Description, stored.EventType).Should().Be(("Occlusion", SystemEventType.Alarm));
    }

    [Fact]
    public void Transform_TwoAlarmsInOneSecond_AreTwoEventsWhateverTheirOrder()
    {
        GlookoV3AlarmDataPoint[] alarms =
        [
            Alarm("Occlusion", "hazard", x: 100), Alarm("Low Battery", "warning", x: 100),
            Alarm("Low Battery", "hazard", x: 100), Alarm("Low Battery", "warning", x: 100), Alarm("Occlusion", "hazard", x: 101),
        ];
        (string?, string?, SystemEventType)[] expected =
        [
            ("glooko_alarm_100", "Low Battery", SystemEventType.Hazard),
            ("glooko_alarm_100_1", "Low Battery", SystemEventType.Warning),
            ("glooko_alarm_100_2", "Occlusion", SystemEventType.Hazard),
            ("glooko_alarm_101", "Occlusion", SystemEventType.Hazard),
        ];

        foreach (var sent in new[] { alarms, [.. alarms.Reverse()] })
            _mapper.TransformV3ToSystemEvents(Response(sent)).Select(e => (e.OriginalId, e.Code, e.EventType))
                .Should().BeEquivalentTo(expected);
    }

    [Fact]
    public void Transform_FallsBackToLegacyFields_WhenNameAbsent()
    {
        // Older/other payload shapes that only carry data.alarmCode + alarmDescription still map.
        var events = _mapper.TransformV3ToSystemEvents(Response(new GlookoV3AlarmDataPoint
        {
            X = 1_783_982_636,
            Data = new GlookoV3AlarmData { AlarmCode = "occlusion", AlarmDescription = "Pump occluded" },
        }));

        events.Should().ContainSingle();
        var e = events[0];
        e.Code.Should().Be("occlusion");
        e.Description.Should().Be("Pump occluded");
        e.EventType.Should().Be(SystemEventType.Alarm);
    }

    [Theory]
    [InlineData("OCCLUSION", null, "OCCLUSION", SystemEventType.Alarm)]
    [InlineData(null, "CARTRIDGE_EMPTY", "CARTRIDGE_EMPTY", SystemEventType.Alarm)]
    [InlineData(null, "LOW_INSULIN", "LOW_INSULIN", SystemEventType.Warning)]
    [InlineData(null, "SENSOR_FAILED", "SENSOR_FAILED", SystemEventType.Warning)]
    public void Transform_WithoutNameAndSeverity_ReadsTheTypeOrTheCode(
        string? type, string? code, string expectedCode, SystemEventType expected)
    {
        var alarm = _mapper.TransformV3ToSystemEvents(Response(new GlookoV3AlarmDataPoint
        {
            X = 1_783_982_636, AlarmType = type, Data = new GlookoV3AlarmData { AlarmCode = code },
        })).Should().ContainSingle().Subject;

        (alarm.Code, alarm.EventType).Should().Be((expectedCode, expected));
    }

    [Fact]
    public void Transform_WithoutAName_TakesTheLabelAsTheCode()
    {
        _mapper.TransformV3ToSystemEvents(Response(new GlookoV3AlarmDataPoint { X = 1_783_982_636, Label = "Occlusion" }))
            .Should().ContainSingle().Which.Code.Should().Be("Occlusion");
    }
}
