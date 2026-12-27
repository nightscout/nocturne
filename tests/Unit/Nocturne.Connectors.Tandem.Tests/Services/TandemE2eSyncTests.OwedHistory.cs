using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Services;

public partial class TandemE2eSyncTests
{
    private const string OwedKey = "owed:e2e-device-assignment-id";

    private static SyncRequest FromMayTenth => new() { From = Utc(2026, 5, 10, 0, 0, 0), To = SyncedAt };

    /// <summary>A pump with a reading every ten days from January on, all stored up to <paramref name="storedUpTo"/>.</summary>
    private static Fixture ReadingsSinceJanuary(
        DateTime storedUpTo, TimeProvider? clock = null, string? leavesUnanswered = null, SyncDataType[]? only = null,
        Action<CancellationToken>? stateOnWrite = null, HttpStatusCode? unansweredWith = null,
        Action? beforeAnswer = null) => new(
        PumperUpTo("2026-05-20T10:00:00", first: "2026-01-01T00:00:00"),
        PumpLogsOf([
            .. ReadingDays.Select((day, i) => Logs.Cgm(1000 + (10 * i), $"{day}T08:00:00", $"{day}T08:00:00", 120)),
            Logs.Basal(1201, "2026-05-15T08:00:00"), Logs.Basal(1202, "2026-05-15T09:00:00"),
            Logs.Event(64, 1203, "2026-05-15T09:00:00", """{"bolusId": 7, "bolusType": 3, "correctionBolusIncluded": 0, "carbAmount": 20, "bg": 120, "iob": 0, "carbRatio": 0}"""),
            Completed(20, 1204, "2026-05-15T09:01:00", 1),
        ]),
        latestEntry: storedUpTo, latestTreatment: storedUpTo, clock: clock ?? At(5, 20, 15),
        watermarksFollowPublishes: true, leavesUnanswered: leavesUnanswered, only: only, stateOnWrite: stateOnWrite,
        unansweredWith: unansweredWith, beforeAnswer: beforeAnswer);

    private static string[] ReadingDays =>
        [.. Enumerable.Range(0, 14).Select(i => new DateTime(2026, 1, 5).AddDays(10 * i).ToString("yyyy-MM-dd"))];

    private static string[] Read(Fixture fixture) =>
        [.. fixture.Publisher.SensorGlucoses.Select(r => r.Timestamp.ToString("yyyy-MM-dd")).Distinct().Order()];

    private static TandemOwedHistory? Owed(Fixture fixture) =>
        fixture.State.Vendor.TryGetValue(OwedKey, out var stored) ? stored.Deserialize<TandemOwedHistory>() : null;

    [Fact]
    public async Task A_range_above_the_resume_point_reads_what_was_asked_and_owes_the_days_before_it()
    {
        var fixture = ReadingsSinceJanuary(Utc(2026, 4, 1, 0, 0, 0));

        var result = await fixture.RunAsync(FromMayTenth);

        result.Success.Should().BeTrue();
        Read(fixture).Should().Equal("2026-05-15");
        Owed(fixture).Should().Be(new TandemOwedHistory(Utc(2026, 3, 31, 23, 55, 0), Utc(2026, 5, 10, 0, 0, 0)));
        result.HistoryToCome.Should().Be(new HistoryStretch(Utc(2026, 3, 31, 23, 55, 0), Utc(2026, 5, 10, 0, 0, 0)));
    }

    [Fact]
    public async Task Each_scheduled_sync_reads_one_window_of_the_owed_days_the_newest_first_until_none_is_left()
    {
        var fixture = ReadingsSinceJanuary(Utc(2026, 1, 1, 12, 0, 0));
        await fixture.RunAsync(FromMayTenth);
        var positionBefore = fixture.State.Vendor[PositionKey].ToJsonString();
        List<int> read = [];

        while (Owed(fixture) is { } owed && read.Count < 20)
        {
            fixture.Requests.Clear();
            var result = await fixture.RunScheduledAsync();

            result.Success.Should().BeTrue();
            result.HistoryToCome.Should().BeNull();
            PumpLogReads(fixture).Should().HaveCount(2, "one window for the new records and one for the owed days");
            if (Owed(fixture) is { } left)
                left.To.Should().BeBefore(owed.To);
            read.Add(Read(fixture).Length);
        }

        read.Should().HaveCount(6).And.BeInAscendingOrder();
        Read(fixture).Should().Equal(ReadingDays);
        fixture.State.Vendor[PositionKey].ToJsonString().Should().Be(positionBefore);

        fixture.Requests.Clear();
        await fixture.RunScheduledAsync();
        PumpLogReads(fixture).Should().ContainSingle();
    }

    [Fact]
    public async Task The_owed_days_are_recorded_before_the_range_stores_anything()
    {
        var refuses = false;
        var fixture = ReadingsSinceJanuary(Utc(2026, 4, 1, 0, 0, 0), stateOnWrite: _ =>
        {
            if (refuses)
                throw new Nocturne.Connectors.Core.Interfaces.ConnectorStoreUnavailableException("down", new IOException());
        });
        fixture.State.Vendor["bare-key-pump"] = JsonSerializer.SerializeToNode("e2e-device-assignment-id")!;
        refuses = true;

        (await fixture.RunAsync(FromMayTenth)).Success.Should().BeFalse();

        fixture.Publisher.SensorGlucoses.Should().BeEmpty();
        fixture.Publisher.TempBasals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_first_sync_of_a_range_owes_what_a_first_scheduled_sync_reads()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2026-04-01T00:00:00"),
            PumpLogsOf(Logs.Cgm(1, "2026-05-15T08:00:00", "2026-05-15T08:00:00", 120)),
            clock: At(5, 20, 15), publisher: new Nocturne.Tests.Shared.Connectors.StoringConnectorPublisher());

        var result = await fixture.RunAsync(FromMayTenth);

        result.HistoryToCome.Should().Be(new HistoryStretch(Utc(2026, 4, 1, 4, 0, 0), Utc(2026, 5, 10, 0, 0, 0)));
    }

    [Fact]
    public async Task A_range_at_the_resume_point_owes_nothing()
    {
        var fixture = ReadingsSinceJanuary(Utc(2026, 5, 10, 0, 5, 0));

        (await fixture.RunAsync(FromMayTenth)).HistoryToCome.Should().BeNull();

        Owed(fixture).Should().BeNull();
    }

    [Fact]
    public async Task A_second_stretch_joins_the_one_still_owed()
    {
        var fixture = ReadingsSinceJanuary(Utc(2026, 3, 1, 0, 0, 0));
        await fixture.RunAsync(new SyncRequest { From = Utc(2026, 4, 1, 0, 0, 0), To = Utc(2026, 4, 10, 0, 0, 0) });

        await fixture.RunAsync(FromMayTenth);

        Owed(fixture).Should().Be(new TandemOwedHistory(Utc(2026, 2, 28, 23, 55, 0), Utc(2026, 5, 10, 0, 0, 0)));
    }

    [Fact]
    public async Task A_range_over_the_newest_owed_days_takes_them_off()
    {
        var fixture = ReadingsSinceJanuary(Utc(2026, 1, 1, 12, 0, 0));
        await fixture.RunAsync(FromMayTenth);

        await fixture.RunAsync(new SyncRequest { From = Utc(2026, 4, 1, 0, 0, 0), To = Utc(2026, 5, 10, 0, 0, 0) });
        Owed(fixture)!.To.Should().Be(Utc(2026, 4, 1, 0, 0, 0));

        await fixture.RunAsync(new SyncRequest { From = Utc(2026, 2, 1, 0, 0, 0), To = Utc(2026, 3, 1, 0, 0, 0) });
        Owed(fixture)!.To.Should().Be(Utc(2026, 4, 1, 0, 0, 0), "the days above the range are still unread");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task Owed_days_the_source_never_answers_fail_no_sync_and_are_given_up(HttpStatusCode answer)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(SyncedAt));
        var fixture = ReadingsSinceJanuary(
            Utc(2026, 1, 1, 12, 0, 0), clock, leavesUnanswered: "startDate=2026-04-14", unansweredWith: answer);
        await fixture.RunAsync(FromMayTenth);

        for (var sync = 1; sync < TandemFailedSyncs.Limit; sync++)
        {
            (await fixture.RunScheduledAsync()).Success.Should().BeTrue();
            Owed(fixture)!.To.Should().Be(Utc(2026, 5, 10, 0, 0, 0));
            Owed(fixture)!.Unanswered!.Count.Should().Be(sync);
            clock.Advance(SpreadOverADay);
        }

        await fixture.RunScheduledAsync();
        Owed(fixture).Should().Be(new TandemOwedHistory(Utc(2026, 1, 1, 11, 55, 0), Utc(2026, 4, 15, 0, 0, 0)));

        await fixture.RunScheduledAsync();
        Read(fixture).Should().Contain("2026-04-05");
    }

    /// <summary>
    /// The window of the owed days would be answered, but later than the run has time for. When the main read used
    /// half of that time, they are not asked for, and no failed sync is counted.
    /// </summary>
    [Theory]
    [InlineData("startDate=2026-04-14", 100, 2, 1)]
    [InlineData("startDate=2026-05-15", 50, 1, null)]
    public async Task Owed_days_get_only_the_time_the_backfill_budget_leaves(string slow, int seconds, int requests, int? unanswered)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(SyncedAt));
        var fixture = ReadingsSinceJanuary(
            Utc(2026, 1, 1, 12, 0, 0), clock, leavesUnanswered: slow, beforeAnswer: () => clock.Advance(TimeSpan.FromSeconds(seconds)));
        await fixture.RunAsync(FromMayTenth);
        fixture.Requests.Clear();

        (await fixture.RunScheduledAsync()).Success.Should().BeTrue();

        PumpLogReads(fixture).Should().HaveCount(requests);
        Owed(fixture)!.To.Should().Be(Utc(2026, 5, 10, 0, 0, 0));
        Owed(fixture)!.Unanswered?.Count.Should().Be(unanswered);
        (Owed(fixture)!.Unanswered is null).Should().Be(unanswered is null);
    }

    [Fact]
    public async Task Owed_days_the_store_does_not_take_fail_the_sync_and_stay_owed()
    {
        var fixture = ReadingsSinceJanuary(Utc(2026, 1, 1, 12, 0, 0));
        await fixture.RunAsync(FromMayTenth);
        var owed = Owed(fixture);
        fixture.Publisher.FailGlucoseBefore = Utc(2026, 5, 10, 0, 0, 0);

        (await fixture.RunScheduledAsync()).Success.Should().BeFalse();

        Owed(fixture).Should().Be(owed);
    }

    /// <summary>A range stores whole days, so what its first day holds is not owed.</summary>
    [Fact]
    public async Task A_range_later_on_the_day_of_the_resume_point_owes_nothing()
    {
        var fixture = ReadingsSinceJanuary(Utc(2026, 5, 15, 8, 0, 0));

        var result = await fixture.RunAsync(new SyncRequest { From = Utc(2026, 5, 15, 11, 0, 0), To = SyncedAt });

        result.HistoryToCome.Should().BeNull();
        Owed(fixture).Should().BeNull();
        Read(fixture).Should().Equal("2026-05-15");
    }

    /// <summary>All types share the log and the resume point, so a run of one stores the others from that point on.</summary>
    [Theory]
    [InlineData(4, 20)]
    [InlineData(5, 14)]
    public async Task A_range_of_one_type_stores_the_other_types_from_the_resume_point_on(int month, int day)
    {
        var fixture = ReadingsSinceJanuary(Utc(2026, 5, 12, 0, 0, 0));

        await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, month, day, 0, 0, 0),
            To = Utc(2026, 5, 17, 0, 0, 0),
            DataTypes = [SyncDataType.TempBasals],
        });

        fixture.Publisher.TempBasals.Should().NotBeEmpty();
        Read(fixture).Should().Equal(["2026-05-15"], "readings before the resume point were not asked for");
    }

    [Theory]
    [InlineData("2026-05-15T09:01:00", 1)]
    [InlineData("2026-05-05T09:01:00", 0)]
    public async Task A_range_of_one_type_counts_the_boluses_with_no_amount_from_the_resume_point_on(string at, int counted)
    {
        var storedUpTo = Utc(2026, 5, 12, 0, 0, 0);
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2026-01-01T00:00:00"),
            PumpLogsOf(
                Logs.Basal(1201, "2026-05-15T08:00:00"), Logs.Basal(1202, "2026-05-15T09:00:00"),
                Completed(20, 1204, at, 1).Replace("\"insulinDelivered\"", "\"unknown\"")),
            latestEntry: storedUpTo, latestTreatment: storedUpTo, clock: At(5, 20, 15));

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, 4, 20, 0, 0, 0),
            To = Utc(2026, 5, 17, 0, 0, 0),
            DataTypes = [SyncDataType.TempBasals],
        });

        (result.Success, result.DosesUnreadable).Should().Be((true, counted));
        fixture.Publisher.Boluses.Should().BeEmpty();
    }

    [Fact]
    public async Task A_range_of_one_type_below_the_resume_point_stores_that_type_alone()
    {
        var fixture = ReadingsSinceJanuary(Utc(2026, 5, 18, 0, 0, 0));

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, 5, 10, 0, 0, 0),
            To = Utc(2026, 5, 16, 0, 0, 0),
            DataTypes = [SyncDataType.Glucose],
        });

        result.ItemsSynced.Keys.Should().Equal(SyncDataType.Glucose);
        fixture.Publisher.TempBasals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sync_of_the_pump_settings_alone_stores_and_owes_nothing_of_the_log()
    {
        var fixture = ReadingsSinceJanuary(Utc(2026, 4, 1, 0, 0, 0));

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = FromMayTenth.From,
            To = FromMayTenth.To,
            DataTypes = [SyncDataType.Profiles],
        });

        result.HistoryToCome.Should().BeNull();
        Owed(fixture).Should().BeNull();
        fixture.Publisher.SensorGlucoses.Should().BeEmpty();
    }
}
