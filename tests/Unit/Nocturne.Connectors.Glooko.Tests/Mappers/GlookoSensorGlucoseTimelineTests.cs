using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Timezones;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>
/// Verifies the Glooko sensor-glucose mapper converts fake-UTC timestamps via the timezone timeline
/// (DST-aware) and stamps a stable SyncIdentifier so re-correction upserts in place.
/// </summary>
public class GlookoSensorGlucoseTimelineTests
{
    private const string ConnectorSource = "glooko_test";

    private static long Unix(DateTime fakeUtcWallClock) =>
        new DateTimeOffset(DateTime.SpecifyKind(fakeUtcWallClock, DateTimeKind.Utc)).ToUnixTimeSeconds();

    private static GlookoSensorGlucoseMapper MapperWithTimeline(TimezoneTimeline? timeline, double offset = 0)
    {
        var config = new GlookoConnectorConfiguration { TimezoneOffset = offset };
        var timeMapper = OneZoneGlookoTime.Unzoned(config);
        if (timeline is not null)
            timeMapper.UseTimeline(timeline);
        return new GlookoSensorGlucoseMapper(config, ConnectorSource, timeMapper, NullLogger.Instance);
    }

    private static GlookoV3GraphResponse CgmResponse(long x, double y) =>
        new()
        {
            Series = new GlookoV3Series
            {
                CgmNormal = [new GlookoV3GlucoseDataPoint { X = x, Y = y, Value = (long)(y * 100), Calculated = false }],
            },
        };

    [Theory]
    [InlineData("mmoll", 5.0 * GlucoseConstants.MgdlPerMmol)]
    [InlineData("mmol", 5.0 * GlucoseConstants.MgdlPerMmol)]
    [InlineData("mmol/L", 5.0 * GlucoseConstants.MgdlPerMmol)]
    [InlineData("MMOL", 5.0 * GlucoseConstants.MgdlPerMmol)]
    [InlineData("mgdl", 5.0)]
    [InlineData("mg/dL", 5.0)]
    public void V3Cgm_ReadsTheMeterUnitsSpelling(string? meterUnits, double expectedMgdl)
    {
        var mapper = MapperWithTimeline(null);

        var result = mapper.TransformV3ToSensorGlucose(CgmResponse(Unix(new DateTime(2026, 1, 15, 12, 0, 0)), 5.0), meterUnits).Readings.Single();

        result.Mgdl.Should().Be(expectedMgdl);
    }

    private static GlookoV3GraphResponse CgmAnswer(params (double Y, long Value)[] readings) =>
        new()
        {
            Series = new GlookoV3Series
            {
                CgmNormal = [.. readings.Select((reading, i) => new GlookoV3GlucoseDataPoint
                {
                    X = 1_779_230_416 + i * 300, Y = reading.Y, Value = reading.Value,
                })],
            },
        };

    /// <summary>
    /// That value is mg/dL × 100 is an assumption no captured answer confirms. Two equal figures of 30 can both be
    /// mmol/L, and the readings beside them show that they are not.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("an unknown unit")]
    public void V3Cgm_WithNoReadableUnit_ReadsEveryReadingInTheUnitTheAnswerProves(string? meterUnits)
    {
        var mapper = MapperWithTimeline(null);

        var mgdl = mapper.TransformV3ToSensorGlucose(CgmAnswer((80, 8000), (45, 4500), (30, 3000)), meterUnits);
        mgdl.Readings.Select(reading => reading.Mgdl).Should().Equal(80, 45, 30);
        mgdl.WithoutUnit.Should().Be(0);

        var mmol = mapper.TransformV3ToSensorGlucose(CgmAnswer((6.7, 12000), (1.7, 0)), meterUnits);
        mmol.Readings.Select(reading => reading.Mgdl).Should()
            .Equal(6.7 * GlucoseConstants.MgdlPerMmol, 1.7 * GlucoseConstants.MgdlPerMmol);
    }

    [Fact]
    public void V3Cgm_WithNoReadableUnit_TakesAWholeNumberForItsRoundedValue()
    {
        var cgm = MapperWithTimeline(null).TransformV3ToSensorGlucose(CgmAnswer((121, 12071)), null);

        cgm.Readings.Should().ContainSingle().Which.Mgdl.Should().Be(121);
    }

    [Fact]
    public void V3Cgm_WithNoReadableUnit_LeavesOutOnlyTheReadingThatProvesTheOtherUnit()
    {
        var cgm = MapperWithTimeline(null).TransformV3ToSensorGlucose(
            CgmAnswer((6.7, 12000), (400, 40000), (5.5, 9900), (8.3, 15000)), null);

        cgm.Readings.Select(reading => reading.Mgdl).Should().Equal(
            6.7 * GlucoseConstants.MgdlPerMmol, 5.5 * GlucoseConstants.MgdlPerMmol, 8.3 * GlucoseConstants.MgdlPerMmol);
        cgm.WithoutUnit.Should().Be(0);
    }

    /// <summary>In the last answer the error code alone proves a unit, and 5.6 mmol/L must not become 5.6 mg/dL.</summary>
    [Fact]
    public void V3Cgm_WithNoReadableUnit_LeavesOutAnAnswerWithNoUnitThatMostReadingsProve()
    {
        (double Y, long Value)[][] answers =
        [
            [(30, 3000)],
            [(6.7, 670), (6.7, 15000), (6.8, 0)],
            [(150, 15000), (6.7, 12000)],
            [(5.6, 560), (5.6, 560), (5.6, 560), (400, 40000)],
        ];

        foreach (var answer in answers)
        {
            var cgm = MapperWithTimeline(null).TransformV3ToSensorGlucose(CgmAnswer(answer), null);

            cgm.Readings.Should().BeEmpty();
            cgm.WithoutUnit.Should().Be(answer.Length);
        }
    }

    [Fact]
    public void V3Cgm_WithSydneyTimeline_ConvertsUsingDstOffsetForTheDate()
    {
        var timeline = new TimezoneTimeline(
        [
            new TimezoneTimelineEntry { Timezone = "Australia/Sydney", EffectiveFrom = DateTime.MinValue },
        ]);
        var mapper = MapperWithTimeline(timeline);

        // Fake-UTC midnight on 2026-01-10 = local midnight Sydney (AEDT +11) -> 2026-01-09 13:00Z.
        var x = Unix(new DateTime(2026, 1, 10, 0, 0, 0));
        var result = mapper.TransformV3ToSensorGlucose(CgmResponse(x, 120), meterUnits: null).Readings.Single();

        result.Timestamp.Should().Be(new DateTime(2026, 1, 9, 13, 0, 0, DateTimeKind.Utc));
        result.Timestamp.Kind.Should().Be(DateTimeKind.Utc);
        result.SyncIdentifier.Should().Be($"glooko_v3_{x}");
    }

    [Fact]
    public void V3Cgm_NoTimeline_FallsBackToStaticOffset()
    {
        var mapper = MapperWithTimeline(timeline: null, offset: 0);

        var x = Unix(new DateTime(2026, 1, 10, 0, 0, 0));
        var result = mapper.TransformV3ToSensorGlucose(CgmResponse(x, 120), meterUnits: null).Readings.Single();

        // Offset 0, no timeline: the fake-UTC value is taken as-is.
        result.Timestamp.Should().Be(new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void V2Cgm_WithTimeline_ConvertsAndUsesStableGuidSyncIdentifier()
    {
        var timeline = new TimezoneTimeline(
        [
            new TimezoneTimelineEntry { Timezone = "America/Toronto", EffectiveFrom = DateTime.MinValue },
        ]);
        var mapper = MapperWithTimeline(timeline);

        var batch = new GlookoBatchData
        {
            Readings =
            [
                new GlookoCgmReading { Timestamp = "2026-03-09T07:00:00.000Z", Value = 12000, Guid = "abc-123" },
            ],
        };

        var result = mapper.TransformBatchDataToSensorGlucose(batch).Single();

        // 07:00 local Toronto on Mar 9 (EDT -4) -> 11:00Z.
        result.Timestamp.Should().Be(new DateTime(2026, 3, 9, 11, 0, 0, DateTimeKind.Utc));
        result.SyncIdentifier.Should().Be("glooko_cgm_abc-123");
    }

    [Fact]
    public void V2Cgm_NoGuid_UsesRawTimestampSyncIdentifier_StableAcrossCorrection()
    {
        var mapper = MapperWithTimeline(
            new TimezoneTimeline([new TimezoneTimelineEntry { Timezone = "America/Toronto", EffectiveFrom = DateTime.MinValue }]));

        var batch = new GlookoBatchData
        {
            Readings = [new GlookoCgmReading { Timestamp = "2026-03-09T07:00:00.000Z", Value = 12000 }],
        };

        var result = mapper.TransformBatchDataToSensorGlucose(batch).Single();

        // Keyed on the RAW fake-UTC string, not the corrected timestamp.
        result.SyncIdentifier.Should().Be("glooko_cgm_raw_2026-03-09T07:00:00.000Z");
    }
}
