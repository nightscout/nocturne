using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

public class GlookoStateSpanMapperPumpModeTests
{
    private const string ConnectorSource = "glooko_test";
    private readonly GlookoStateSpanMapper _mapper;

    public GlookoStateSpanMapperPumpModeTests()
    {
        var config = new GlookoConnectorConfiguration { TimezoneOffset = 0 };
        var timeMapper = OneZoneGlookoTime.Unzoned(config);
        _mapper = new GlookoStateSpanMapper(ConnectorSource, timeMapper, NullLogger.Instance);
    }

    [Fact]
    public void TransformV3PumpModeToStateSpans_SkipsInterpolatedPoints()
    {
        var series = new GlookoV3Series();
        SetSeriesProperty(series, "PumpCamapsAutomaticMode", [
            new GlookoV3PumpModeDataPoint { X = 1000, Type = "automatic", Duration = 3600, Interpolated = true },
            new GlookoV3PumpModeDataPoint { X = 2000, Type = "automatic", Duration = 3600, Interpolated = false },
            new GlookoV3PumpModeDataPoint { X = 3000, Type = "automatic", Duration = 3600, Interpolated = true },
        ]);

        var spans = _mapper.TransformV3PumpModeToStateSpans(new GlookoV3GraphResponse { Series = series });

        spans.Should().HaveCount(1);
        spans[0].OriginalId.Should().Contain("2000");
    }

    [Fact]
    public void A_time_without_sensor_data_is_no_state_of_the_pump()
    {
        const string point = "[{\"x\":1779230416,\"duration\":600}]";
        var response = JsonSerializer.Deserialize<GlookoV3GraphResponse>(
            $"{{\"series\":{{\"pumpCamapsNoCgmMode\":{point},\"pumpCamapsNoPumpConnectivityMode\":{point}}}}}")!;

        var spans = _mapper.TransformV3ToStateSpans(response)
            .Concat(_mapper.TransformV3PumpModeToStateSpans(response));

        spans.Should().ContainSingle().Which.Metadata!["glookoType"].Should().Be("camaps_no_pump");
    }

    [Fact]
    public void TransformV3PumpModeToStateSpans_NullSeriesReturnsEmpty()
    {
        var response = new GlookoV3GraphResponse { Series = null };

        var spans = _mapper.TransformV3PumpModeToStateSpans(response);

        spans.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public void TransformV3PumpModeToStateSpans_NullOrZeroDuration_ProducesNullEndTimestamp(int? duration)
    {
        var response = BuildResponse("PumpCamapsAutomaticMode", "automatic", duration);

        var spans = _mapper.TransformV3PumpModeToStateSpans(response);

        spans.Should().HaveCount(1);
        spans[0].EndTimestamp.Should().BeNull(
            because: "a null or zero duration means the span has no known end");
    }

    [Theory]
    [InlineData("PumpCamapsNoPumpConnectivityMode")]
    [InlineData("PumpCamapsBluetoothTurnedOffMode")]
    public void TransformV3PumpModeToStateSpans_ConnectivityOfNoLength_EndsAtItsStart(string series)
    {
        var span = _mapper.TransformV3PumpModeToStateSpans(BuildResponse(series, "connectivity", 0)).Should().ContainSingle().Subject;

        span.EndTimestamp.Should().Be(span.StartTimestamp);
    }

    [Fact]
    public void TransformV3PumpModeToStateSpans_ConnectivityWithNoDuration_StaysOpen()
    {
        _mapper.TransformV3PumpModeToStateSpans(BuildResponse("PumpCamapsNoPumpConnectivityMode", "connectivity", null))
            .Should().ContainSingle().Which.EndTimestamp.Should().BeNull();
    }

    [Fact]
    public void A_suspension_and_a_pump_mode_of_one_second_have_an_end()
    {
        var graph = JsonSerializer.Deserialize<GlookoV3GraphResponse>(
            """
            {"series":{"suspendBasal":[{"x":1779230416,"duration":1}],"lgsPlgs":[{"x":1779230416,"duration":1}],
              "pumpCamapsAutomaticMode":[{"x":1779230416,"duration":1}]}}
            """)!;

        StateSpan[] spans =
        [
            .. _mapper.TransformV3ToStateSpans(graph), .. _mapper.TransformV3PumpModeToStateSpans(graph), .. V2Suspension(duration: 1),
        ];

        spans.Should().HaveCount(4).And.OnlyContain(span => span.EndTimestamp == span.StartTimestamp.AddSeconds(1));
    }

    [Fact]
    public void A_v2_suspension_is_a_mode_of_the_pump()
    {
        var span = V2Suspension(duration: 1800).Should().ContainSingle().Subject;

        (span.Category, span.State).Should().Be((StateSpanCategory.PumpMode, "Suspended"));
    }

    [Fact]
    public void A_v3_profile_change_is_the_running_profile_under_its_name_or_its_label()
    {
        var graph = JsonSerializer.Deserialize<GlookoV3GraphResponse>(
            """
            {"series":{"profileChange":[{"x":1779230416,"label":"Profile change","profileName":"Weekday"},
              {"x":1779234016,"label":"Weekend"}]}}
            """)!;

        _mapper.TransformV3ToProfileActivations(graph).Select(a => (a.Phase, a.Origin, a.BaseProfileName)).Should().Equal(
            (ProfileActivationPhase.Effective, ProfileActivationOrigin.Connector, "Weekday"),
            (ProfileActivationPhase.Effective, ProfileActivationOrigin.Connector, "Weekend"));
    }

    private List<StateSpan> V2Suspension(int duration) => _mapper.TransformV2ToStateSpans(new GlookoBatchData
    {
        SuspendBasals = [new GlookoSuspendBasal { Timestamp = "2026-07-20T02:00:00.000Z", Duration = duration }],
    });

    private static GlookoV3GraphResponse BuildResponse(string seriesProperty, string type, int? duration)
    {
        var series = new GlookoV3Series();
        SetSeriesProperty(series, seriesProperty, [
            new GlookoV3PumpModeDataPoint
            {
                X = 1779230416,
                Type = type,
                Duration = duration,
                Interpolated = false,
            }
        ]);
        return new GlookoV3GraphResponse { Series = series };
    }

    private static void SetSeriesProperty(GlookoV3Series series, string name, GlookoV3PumpModeDataPoint[] value)
    {
        var prop = typeof(GlookoV3Series).GetProperty(name)
            ?? throw new ArgumentException($"No property {name} on GlookoV3Series");
        prop.SetValue(series, value);
    }
}
