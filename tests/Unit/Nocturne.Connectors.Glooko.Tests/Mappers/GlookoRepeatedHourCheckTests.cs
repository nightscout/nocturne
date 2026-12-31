using System.Globalization;
using FluentAssertions;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>In New York 01:00 to 02:00 came twice on 1 November 2026: from 05:00 UTC, and from 06:00 UTC.</summary>
public class GlookoRepeatedHourCheckTests
{
    private readonly ListLogger _log = new();

    private sealed record Sent(string Clock, string? Uploaded = null, string? Other = null);

    private static GlookoRepeatedHourCheck Check(string zone = "America/New_York") => new(OneZoneGlookoTime.In(zone));

    private static void Add(GlookoRepeatedHourCheck check, params Sent?[] records) =>
        check.Add("feed", records, sent => At(sent.Clock), sent => sent.Uploaded, sent => sent.Other);

    private static DateTime At(string time) => DateTime.Parse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private IReadOnlyList<string> Logged(GlookoRepeatedHourCheck check)
    {
        check.Log(_log, "glooko-connector");
        return _log.Messages;
    }

    private static string Counts(
        int records, int hourBefore = 0, int shared = 0, int forward = 0, int forwardBy = 0, int same = 0, int back = 0,
        int backBy = 0, int before = 0, int stamped = 0, string other = "unknown") =>
        $"[glooko-connector] Repeated hour in the Glooko feed: {records} records, {hourBefore} in the hour before, {shared} share "
        + $"their time with another. In the order sent, {forward} steps go forward by up to {forwardBy} minutes, {same} stay and "
        + $"{back} go back by up to {backBy} minutes. {before} of {stamped} with an upload time were uploaded before the hour "
        + $"came again. Other time of the record ahead by: {other}";

    private static Sent[] Night(params string[] times) => [.. times.Select(time => new Sent($"2026-11-01T{time}:00Z"))];

    [Fact]
    public void A_feed_in_the_order_of_the_events_goes_back_once()
    {
        var check = Check();
        Add(check, Night("00:00", "00:30", "00:55", "01:00", "01:30", "01:55", "01:00", "01:30", "01:55", "02:00", "02:30"));

        Logged(check).Should().Equal(Counts(6, hourBefore: 3, shared: 6, forward: 4, forwardBy: 30, back: 1, backBy: 55));
    }

    [Fact]
    public void An_hour_that_two_devices_uploaded_holds_no_more_than_the_hour_before()
    {
        var check = Check();
        Add(check, Night("00:00", "00:30", "00:55", "01:00", "01:30", "01:55", "00:00", "00:30", "00:55", "01:00", "01:30", "01:55"));

        Logged(check).Should().Equal(Counts(6, hourBefore: 6, shared: 6, forward: 4, forwardBy: 30, back: 1, backBy: 55));
    }

    [Fact]
    public void A_feed_sent_newest_first_goes_forward_once()
    {
        var check = Check();
        Add(check, Night("02:00", "01:55", "01:30", "01:00", "01:55", "01:30", "01:00", "00:55"));

        Logged(check).Should().Equal(Counts(6, hourBefore: 1, shared: 6, forward: 1, forwardBy: 55, back: 4, backBy: 30));
    }

    [Fact]
    public void A_feed_sorted_by_the_clock_never_goes_back()
    {
        var check = Check();
        Add(check, [.. Night("01:00", "01:00", "01:30"), new Sent("2026-11-01T01:30:20Z")]);

        Logged(check).Should().Equal(Counts(4, shared: 2, forward: 2, forwardBy: 30, same: 1));
    }

    [Fact]
    public void An_upload_before_the_second_showing_is_counted_and_a_missing_one_is_not()
    {
        var check = Check();
        Add(check,
            new Sent("2026-11-01T01:05:00Z", "2026-11-01T06:04:59Z"),
            new Sent("2026-11-01T01:05:00Z", "2026-11-01T06:05:00Z"),
            new Sent("2026-11-01T01:05:00Z"));

        Logged(check).Should().Equal(Counts(3, shared: 3, same: 2, before: 1, stamped: 2));
    }

    [Fact]
    public void The_other_time_shows_each_distance_with_its_count()
    {
        var check = Check();
        Add(check,
            new Sent("2026-11-01T01:05:00Z", Other: "2026-11-01T05:05:00Z"),
            new Sent("2026-11-01T01:05:00Z", Other: "2026-11-01T06:05:00Z"),
            new Sent("2026-11-01T01:10:00Z", Other: "2026-11-01T06:10:00Z"),
            new Sent("2026-11-01T01:15:00Z"));

        Logged(check).Should().Equal(
            Counts(4, shared: 2, forward: 2, forwardBy: 5, same: 1, other: "300 minutes in 2, 240 minutes in 1"));
    }

    [Fact]
    public void Each_night_has_a_line_and_the_fullest_answer_of_a_night_counts()
    {
        var check = Check();
        Add(check, Night("01:00", "01:30"));
        Add(check, [.. Night("01:00", "01:20", "01:40"), new Sent("2025-11-02T01:00:00Z")]);
        Add(check, Night("01:10"));

        Logged(check).Should().Equal(Counts(1), Counts(3, forward: 2, forwardBy: 20));
    }

    [Theory]
    [InlineData("America/Phoenix", "2026-11-01T01:30:00Z")]
    [InlineData("America/New_York", "2026-11-01T02:00:00Z")]
    [InlineData("America/New_York", "2026-11-01T00:59:59Z")]
    [InlineData("America/New_York", "2026-10-31T23:59:59Z")]
    public void An_hour_that_came_once_logs_nothing(string zone, string time)
    {
        var check = Check(zone);
        Add(check, new Sent(time), null);

        Logged(check).Should().BeEmpty();
    }

    [Fact]
    public void A_time_that_cannot_be_read_costs_no_sync()
    {
        var check = Check();
        check.Add("feed", [long.MaxValue.ToString(CultureInfo.InvariantCulture), "0"],
            x => DateTimeOffset.FromUnixTimeSeconds(long.Parse(x, CultureInfo.InvariantCulture)).UtcDateTime);

        Logged(check).Should().BeEmpty();
    }
}
