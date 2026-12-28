using FluentAssertions;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>Which reading of a time fits the real UTC time that Glooko stamps beside it.</summary>
public class GlookoClockCheckTests
{
    private readonly ListLogger _log = new();

    private static GlookoSsv2Note Note(string? time, string? created = null, string? synced = null, string? updated = null) =>
        new() { Timestamp = time, CreatedAt = created, SyncTimestamp = synced, UpdatedAt = updated };

    private string Checked(string zone, params GlookoSsv2Note?[] notes)
    {
        var check = new GlookoClockCheck(OneZoneGlookoTime.In(zone));
        check.Add("note timestamp", notes, note => note.Timestamp);
        check.Log(_log, "glooko-connector");
        return _log.Messages.Should().ContainSingle().Which;
    }

    private static string Counts(int local = 0, int utc = 0, int both = 0, int neither = 0, int unstamped = 0) =>
        $"[glooko-connector] Clock of the Glooko note timestamp: {local} fit local time, {utc} fit UTC, "
        + $"{both} fit both, {neither} fit neither, {unstamped} have no upload time";

    [Theory]
    // 12:00 in Brisbane is 02:00 UTC, and 12:00 in New York is 16:00 UTC.
    [InlineData("Australia/Brisbane", "02:02", 1, 0, 0, 0)]
    [InlineData("Australia/Brisbane", "09:00", 1, 0, 0, 0)]
    [InlineData("Australia/Brisbane", "12:02", 0, 1, 0, 0)]
    [InlineData("Australia/Brisbane", "15:00", 0, 0, 1, 0)]
    [InlineData("Australia/Brisbane", "01:00", 0, 0, 0, 1)]
    [InlineData("Australia/Brisbane", "01:56", 1, 0, 0, 0)]
    [InlineData("America/New_York", "12:02", 0, 1, 0, 0)]
    [InlineData("America/New_York", "15:00", 0, 1, 0, 0)]
    [InlineData("America/New_York", "16:02", 1, 0, 0, 0)]
    [InlineData("America/New_York", "19:00", 0, 0, 1, 0)]
    [InlineData("UTC", "12:02", 0, 0, 1, 0)]
    public void A_time_fits_the_reading_its_upload_can_follow(string zone, string uploaded, int local, int utc, int both, int neither) =>
        Checked(zone, Note("2026-07-20T12:00:00.000Z", created: $"2026-07-20T{uploaded}:00.000Z"))
            .Should().Be(Counts(local, utc, both, neither));

    [Theory]
    [InlineData("2026-07-20T02:02:00Z", "2026-07-20T12:02:00Z", "2026-07-21T00:00:00Z")]
    [InlineData("2026-07-20T12:02:00Z", "2026-07-20T02:02:00Z", null)]
    [InlineData(null, "2026-07-21T00:00:00Z", "2026-07-20T02:02:00Z")]
    public void The_earliest_stamp_is_the_one_nearest_to_the_event(string? created, string? synced, string? updated) =>
        Checked("Australia/Brisbane", Note("2026-07-20T12:00:00Z", created, synced, updated)).Should().Be(Counts(local: 1));

    [Fact]
    public void Records_are_added_up_and_those_without_a_stamp_are_counted_apart() =>
        Checked("Australia/Brisbane",
                Note("2026-07-20T12:00:00Z", created: "2026-07-20T02:02:00Z"),
                Note("2026-07-20T13:00:00Z", created: "2026-07-20T03:02:00Z"),
                Note("2026-07-20T12:00:00Z", created: "2026-07-20T12:02:00Z"),
                Note("2026-07-20T12:00:00Z"),
                Note("2026-07-20T12:00:00Z", created: "not a time"),
                Note("not a time", created: "2026-07-20T12:02:00Z"),
                Note(null, created: "2026-07-20T12:02:00Z"),
                null)
            .Should().Be(Counts(local: 2, utc: 1, unstamped: 2));
}
