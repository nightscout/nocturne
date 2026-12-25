using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models.Timezones;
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
    public void A_temp_basal_that_was_cut_short_does_not_move_the_next_one() =>
        Runs(Basal("01:00", 0.5, 120), Basal("01:30", 0.9)).Should().Equal("05:00-07:00 0.5", "05:30-06:30 0.9");

    [Fact]
    public void A_record_that_comes_twice_is_one_basal_with_what_was_sent_last()
    {
        var (first, last) = (Basal("01:00", 0.5), Basal("01:00", 0.6));
        first.Guid = last.Guid = "g";

        Runs(first, last).Should().Equal("05:00-06:00 0.6");
    }

    [Fact]
    public void Two_basals_with_no_length_do_not_show_that_the_hour_came_twice() =>
        Runs(Basal("01:00", 0.5, 0), Basal("01:00", 0.9, 0)).Should().Equal("05:00- 0.5", "05:00- 0.9");

    [Fact]
    public void A_third_basal_at_one_time_fits_neither_hour_and_stays_in_the_first() =>
        Runs(Basal("01:00", 0.5), Basal("01:00", 0.9), Basal("01:00", 0.7))
            .Should().Equal("05:00-06:00 0.5", "06:00-07:00 0.9", "05:00-06:00 0.7");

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

    private static GlookoBasal WithPump(string wall, string pump, string? offset = null)
    {
        var basal = Basal(wall, 0.5, offset: offset);
        basal.PumpTimestamp = $"2026-11-01T{pump}:00.000Z";
        return basal;
    }

    private static GlookoTempBasals MapFull(params GlookoBasal[] basals) =>
        new GlookoTempBasalMapper("glooko-connector", NewYork, NullLogger.Instance)
            .TransformV2ToTempBasals(
                new GlookoBatchData { ScheduledBasals = basals }, new HashSet<string> { GlookoConstants.ScheduledBasalsPath });

    private static GlookoTempBasals MapAll(params GlookoBasal[] basals) =>
        new GlookoTempBasalMapper("glooko-connector", NewYork, NullLogger.Instance)
            .TransformV2ToTempBasals(new GlookoBatchData { ScheduledBasals = basals });

    private static string Id(string wall, bool again = false) => GlookoTempBasalId.V2Scheduled.Of(Raw(wall), again);

    private static string Hour(DateTime at) => at.ToString("HH:mm", CultureInfo.InvariantCulture);

    private static IEnumerable<(string, string?)> Placed(GlookoTempBasals mapped) =>
        mapped.Spans.Select(span => (Hour(span.StartTimestamp), span.LegacyId));

    [Fact]
    public void A_pump_whose_clock_was_not_set_back_keeps_two_basals_under_two_ids_and_says_where_each_was_stored()
    {
        var mapped = MapAll(WithPump("01:00", "01:05"), WithPump("01:00", "02:00"));

        Placed(mapped).Should().Equal(("05:05", Id("01:00")), ("07:00", Id("01:00", again: true)));
        mapped.GeneralStarts.Select(start => (start.Key, Hour(start.Value))).Should().BeEquivalentTo(
            new[] { (Id("01:00"), "05:00"), (Id("01:00", again: true), "06:00") });
    }

    [Fact]
    public void The_pump_clock_places_a_basal_in_the_repeated_hour_and_the_general_time_gives_the_id()
    {
        var mapped = MapFull(WithPump("02:00", "01:00"), WithPump("03:00", "01:00"), WithPump("04:00", "01:30", offset: "-05:00"));

        Placed(mapped).Should().Equal(("05:00", Id("02:00")), ("06:00", Id("03:00")), ("06:30", Id("04:00")));
        mapped.GeneralStarts.Select(start => (start.Key, Hour(start.Value))).Should().BeEquivalentTo(
            new[] { (Id("02:00"), "07:00"), (Id("03:00"), "08:00"), (Id("04:00"), "09:00") });
    }

    /// <summary>The stored span with its id can be that of the first hour, which would move to the second.</summary>
    [Fact]
    public void A_basal_that_is_alone_in_a_repeated_general_hour_moves_no_stored_one()
    {
        var mapped = MapAll(WithPump("01:00", "02:00"));

        Placed(mapped).Should().Equal(("07:00", Id("01:00")));
        mapped.GeneralStarts.Should().BeEmpty();
        MapFull(WithPump("01:00", "02:00")).GeneralStarts.Should().ContainSingle().Which.Value.Hour.Should().Be(5);
    }

    /// <summary>
    ///     The measured clock of the pump repeats no hour, but the general time still does, so the two basals have two ids.
    /// </summary>
    [Fact]
    public void A_measured_pump_clock_does_not_hide_that_the_general_hour_came_twice()
    {
        var time = OneZoneGlookoTime.Unzoned();
        time.UseTimeline(new TimezoneTimeline(
            [new TimezoneTimelineEntry { Timezone = "America/New_York", EffectiveFrom = DateTime.MinValue }],
            deviceClockSegments:
            [
                new DeviceClockSegment { FromUtc = new DateTime(2026, 11, 1, 3, 0, 0, DateTimeKind.Utc), OffsetMinutes = -240 },
            ]));
        var mapper = new GlookoTempBasalMapper("glooko-connector", time, NullLogger.Instance);
        var deleted = WithPump("01:00", "02:00");
        deleted.SoftDeleted = true;

        var mapped = mapper.TransformV2ToTempBasals(
            new GlookoBatchData { ScheduledBasals = [WithPump("01:00", "01:00"), WithPump("01:00", "02:00")] });

        Placed(mapped).Should().Equal(("05:00", Id("01:00")), ("06:00", Id("01:00", again: true)));
        mapped.GeneralStarts.Should().NotContainKey(Id("01:00"));
        mapper.TransformV2ToTempBasals(new GlookoBatchData { ScheduledBasals = [deleted] }).DeletedIds.Should().BeEmpty();
        mapper.UnsettledFrom([WithPump("01:00", "02:00")]).Should().Be(new DateTime(Raw("01:00")));
    }

    [Fact]
    public void Two_basals_with_one_id_and_two_starts_move_no_stored_one() =>
        MapAll(WithPump("04:00", "03:00"), WithPump("04:00", "05:00")).GeneralStarts.Should().BeEmpty();

    [Fact]
    public void A_second_showing_by_one_clock_moves_no_stored_basal() =>
        MapAll(Basal("01:00", 0.5), Basal("01:00", 0.9), Basal("01:30", 0.9, offset: "-05:00")).GeneralStarts.Should().BeEmpty();

    [Theory]
    [InlineData("01:00", "03:00", false, "01:00")]
    [InlineData("03:00", "01:00", false, "01:00")]
    [InlineData("04:00", "03:00", true, "04:00")]
    [InlineData("04:00", "03:00", false, null)]
    public void A_batch_of_changes_is_not_settled_from_the_earlier_time_of_a_repeated_or_deleted_basal(
        string general, string pump, bool deleted, string? from)
    {
        var basal = WithPump(general, pump);
        basal.SoftDeleted = deleted;

        new GlookoTempBasalMapper("glooko-connector", NewYork, NullLogger.Instance).UnsettledFrom([basal])
            .Should().Be(from is null ? null : new DateTime(Raw(from)));
    }

    [Fact]
    public void A_deleted_basal_is_known_by_the_id_of_its_general_time_or_of_the_only_time_it_has()
    {
        var (both, alone) = (WithPump("03:00", "02:00"), WithPump("03:00", "04:00"));
        both.SoftDeleted = alone.SoftDeleted = true;
        alone.Timestamp = "";

        var pumpHourTwice = WithPump("05:00", "01:00");
        pumpHourTwice.SoftDeleted = true;

        MapAll(both, alone, pumpHourTwice).DeletedIds.Should().BeEquivalentTo(Id("03:00"), Id("04:00"));
    }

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
