using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>In New York the clocks show 01:00 to 02:00 twice on 1 November 2026: from 05:00Z and from 06:00Z.</summary>
public class GlookoRepeatedHourTests
{
    private static readonly GlookoTimeMapper NewYork = OneZoneGlookoTime.In("America/New_York");

    private static GlookoBasal Basal(string wall, double rate, int minutes = 60, string? offset = null) => new()
    {
        Timestamp = $"2026-11-01T{wall}:00.000Z",
        Rate = rate,
        Duration = minutes * 60,
        PumpTimestampUtcOffset = offset,
    };

    private static List<TempBasal> Map(GlookoBatchData batch, GlookoTimeMapper? time = null) =>
        new GlookoTempBasalMapper("glooko-connector", time ?? NewYork, NullLogger.Instance).TransformV2ToTempBasals(batch).Spans;

    private static IEnumerable<string> Runs(params GlookoBasal[] basals) =>
        Map(new GlookoBatchData { ScheduledBasals = basals })
            .Select(span => string.Create(CultureInfo.InvariantCulture, $"{span.StartTimestamp:HH:mm}-{span.EndTimestamp:HH:mm} {span.Rate}"));

    private static long Raw(string wall) =>
        DateTime.Parse($"2026-11-01T{wall}:00", CultureInfo.InvariantCulture).Ticks;

    [Fact]
    public void Each_of_the_two_hours_has_its_own_basal_under_its_own_id()
    {
        var spans = Map(new GlookoBatchData
        {
            ScheduledBasals = [Basal("00:00", 0.3), Basal("01:00", 0.5), Basal("01:00", 0.9), Basal("02:00", 0.7)],
        });

        spans.Select(span => (span.StartTimestamp.ToString("HH:mm", CultureInfo.InvariantCulture), span.Rate, span.LegacyId)).Should().Equal(
            ("04:00", 0.3, GlookoTempBasalId.V2Scheduled.Of(Raw("00:00"))),
            ("05:00", 0.5, GlookoTempBasalId.V2Scheduled.Of(Raw("01:00"))),
            ("06:00", 0.9, GlookoTempBasalId.V2Scheduled.Of(Raw("01:00")) + "_again"),
            ("07:00", 0.7, GlookoTempBasalId.V2Scheduled.Of(Raw("02:00"))));
        spans.Should().OnlyContain(span => span.EndTimestamp == span.StartTimestamp.AddHours(1));
        GlookoTempBasalId.PositionOf(spans[2].LegacyId!).Should().Be(new SourcePosition(string.Empty, Raw("01:00")));
    }

    [Theory]
    [InlineData("-05:00", "-04:00")]
    [InlineData("-0500", null)]
    [InlineData(null, "-04:00")]
    public void The_offset_of_the_pump_says_which_hour_a_basal_ran_in(string? first, string? second) =>
        Runs(Basal("01:00", 0.9, offset: first), Basal("01:00", 0.5, offset: second))
            .Should().Equal("06:00-07:00 0.9", "05:00-06:00 0.5");

    [Fact]
    public void A_basal_that_is_alone_in_its_hour_keeps_its_id_at_the_hour_its_offset_gives()
    {
        var span = Map(new GlookoBatchData { ScheduledBasals = [Basal("01:30", 0.9, 30, "-05:00")] }).Single();

        span.StartTimestamp.Should().Be(new DateTime(2026, 11, 1, 6, 30, 0, DateTimeKind.Utc));
        span.LegacyId.Should().Be(GlookoTempBasalId.V2Scheduled.Of(Raw("01:30")));
    }

    [Theory]
    [InlineData("+01:00")]
    [InlineData("-08:00")]
    [InlineData("soon")]
    [InlineData("")]
    public void An_offset_the_zone_does_not_have_in_that_hour_says_nothing(string offset) =>
        Runs(Basal("01:00", 0.5, offset: offset), Basal("01:00", 0.9, offset: offset))
            .Should().Equal("05:00-06:00 0.5", "06:00-07:00 0.9");

    [Fact]
    public void Short_basals_of_both_hours_are_told_apart_whatever_order_they_come_in() =>
        Runs(Basal("01:30", 0.3, 30), Basal("01:01", 0.4, 29), Basal("01:00", 0.1, 30), Basal("01:31", 0.6, 29))
            .Order().Should().Equal("05:00-05:30 0.1", "05:30-06:00 0.3", "06:01-06:30 0.4", "06:31-07:00 0.6");

    [Fact]
    public void A_basal_from_before_the_hour_that_runs_through_it_leaves_the_second_showing_to_the_next() =>
        Runs(Basal("01:30", 0.9, 30), Basal("00:30", 0.3, 120)).Should().Equal("06:30-07:00 0.9", "04:30-06:30 0.3");

    [Fact]
    public void A_third_basal_at_one_time_fits_neither_hour_and_stays_in_the_first() =>
        Runs(Basal("01:00", 0.5), Basal("01:00", 0.9), Basal("01:00", 0.7))
            .Should().Equal("05:00-06:00 0.5", "06:00-07:00 0.9", "05:00-06:00 0.7");

    /// <summary>The clocks of the Azores go back from 01:00 to 00:00, so the basal before comes from the day before.</summary>
    [Fact]
    public void A_basal_of_the_day_before_that_runs_through_the_hour_counts_too()
    {
        var spans = Map(
            new GlookoBatchData
            {
                ScheduledBasals =
                [
                    new GlookoBasal { Timestamp = "2026-10-24T23:30:00.000Z", Rate = 0.3, Duration = 7200 },
                    new GlookoBasal { Timestamp = "2026-10-25T00:45:00.000Z", Rate = 0.9, Duration = 900 },
                ],
            },
            OneZoneGlookoTime.In("Atlantic/Azores"));

        spans.Select(span => span.StartTimestamp).Should().Equal(
            new DateTime(2026, 10, 24, 23, 30, 0, DateTimeKind.Utc), new DateTime(2026, 10, 25, 1, 45, 0, DateTimeKind.Utc));
    }

    [Theory]
    [InlineData("+01:00", 0)]
    [InlineData("01:00", 0)]
    [InlineData("+00:00", 1)]
    [InlineData("-01:00", 1)]
    public void An_offset_east_of_UTC_is_read_with_its_sign(string offset, int utcHour)
    {
        GlookoBasal At(string? pumpOffset, double rate) => new()
        {
            Timestamp = "2026-10-25T01:00:00.000Z",
            Rate = rate,
            Duration = 3600,
            PumpTimestampUtcOffset = pumpOffset,
        };

        var spans = Map(new GlookoBatchData { ScheduledBasals = [At(null, 0.9), At(offset, 0.5)] }, OneZoneGlookoTime.In("Europe/London"));

        spans.Select(span => span.StartTimestamp.Hour).Should().Equal(1 - utcHour, utcHour);
    }

    /// <summary>A pump whose lengths are a few seconds long does not run two basals at a time.</summary>
    [Fact]
    public void Basals_that_only_touch_stay_in_the_first_hour() =>
        Runs(Basal("01:00", 0.5, 31), Basal("01:30", 0.9, 31)).Should().Equal("05:00-05:31 0.5", "05:30-06:01 0.9");

    [Fact]
    public void Two_basals_at_one_time_of_an_ordinary_hour_keep_one_id() =>
        Map(new GlookoBatchData { ScheduledBasals = [Basal("03:00", 0.5), Basal("03:00", 0.9)] })
            .Select(span => span.LegacyId).Distinct().Should().ContainSingle();

    [Fact]
    public void A_temp_basal_runs_over_a_scheduled_one_in_the_same_hour()
    {
        var spans = Map(new GlookoBatchData
        {
            ScheduledBasals = [Basal("01:00", 0.5)],
            TempBasals = [new GlookoTempBasal { Timestamp = "2026-11-01T01:00:00.000Z", Rate = 2, Duration = 3600 }],
        });

        spans.Should().HaveCount(2).And.OnlyContain(span => span.StartTimestamp.Hour == 5);
    }

    [Fact]
    public void A_fixed_offset_repeats_no_hour() =>
        Map(new GlookoBatchData { ScheduledBasals = [Basal("01:00", 0.5), Basal("01:00", 0.9)] }, OneZoneGlookoTime.Unzoned())
            .Should().OnlyContain(span => span.StartTimestamp.Hour == 1);

    [Fact]
    public void A_suspension_is_the_same_time_as_a_temp_basal_and_as_a_pump_mode()
    {
        var batch = new GlookoBatchData
        {
            SuspendBasals =
            [
                new GlookoSuspendBasal { Timestamp = "2026-11-01T01:10:00.000Z", Duration = 1200 },
                new GlookoSuspendBasal { Timestamp = "2026-11-01T01:10:00.000Z", Duration = 600 },
            ],
        };

        var modes = new GlookoStateSpanMapper("glooko-connector", NewYork, NullLogger.Instance).TransformV2ToStateSpans(batch);

        modes.Select(mode => (mode.StartTimestamp, mode.EndTimestamp)).Should()
            .Equal(Map(batch).Select(span => (span.StartTimestamp, span.EndTimestamp)));
        modes.Select(mode => mode.StartTimestamp.Hour).Should().Equal(5, 6);
        modes.Select(mode => mode.OriginalId).Should().OnlyHaveUniqueItems()
            .And.StartWith($"glooko_v2_suspend_{Raw("01:10")}");
    }
}
