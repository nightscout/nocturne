using System.Net;
using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;
using static Nocturne.Connectors.Glooko.Tests.Services.GlookoAccount;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>What an SSV2 sync reports when its session ends after some feeds are stored, and it signs in again.</summary>
public class GlookoCursorSignInAgainTests
{
    private const string Egvs = GlookoConstants.Ssv2EgvsPath;
    private const string Boluses = GlookoConstants.NormalBolusesPath;
    private const string Foods = GlookoConstants.FoodsPath;
    private const string PenBoluses = GlookoConstants.Ssv2InjectionBolusesPath;
    private const string PenBasals = GlookoConstants.Ssv2InjectionBasalsPath;
    private const string LoggedInsulin = GlookoConstants.Ssv2InsulinEventsPath;
    private const string Notes = GlookoConstants.Ssv2NotesPath;

    private static string Page(string property, params string[] records) =>
        $$"""{"{{property}}":[{{string.Join(",", records)}}],"lastPage":true,"lastUpdatedAt":"2026-07-21T04:00:00.000Z","lastGuid":"last"}""";

    /// <summary>One reading, one bolus with a dose and one without, a food without carbs, and one pen bolus with a dose and one without.</summary>
    private static GlookoAccount Account() => new()
    {
        Config = { UseSsv2Sync = true, UseV3Api = false },
        History = { From("Australia/Brisbane", DateTime.MinValue) },
        Answers =
        {
            [Egvs] = Page("egvs", """{"guid":"g1","displayTime":"2026-07-20T08:00:00.000Z","glucoseValue":12000}"""),
            [Boluses] = Page("normalBoluses",
                """{"guid":"b1","pumpTimestamp":"2026-07-20T08:00:00.000Z","timestamp":"2026-07-20T08:00:00.000Z","insulinDelivered":4}""",
                """{"guid":"b2","pumpTimestamp":"2026-07-20T09:00:00.000Z","timestamp":"2026-07-20T09:00:00.000Z"}"""),
            [Foods] = Page("foods", """{"guid":"f1","timestamp":"2026-07-20T12:00:00.000Z","name":"Rice"}"""),
            [PenBoluses] = Page("injectionBoluses",
                """{"guid":"i1","pumpTimestamp":"2026-07-20T12:30:00.000Z","insulinDelivered":5,"name":"Admelog®"}""",
                """{"guid":"i2","pumpTimestamp":"2026-07-20T13:30:00.000Z","name":"Admelog®"}"""),
            [Notes] = Page("notes", """{"guid":"n1","timestamp":"2026-07-20T09:00:00.000Z","value":"Felt low"}"""),
        },
    };

    private static void ShouldCountEachOnce(SyncResult result)
    {
        result.ItemsSynced[SyncDataType.Glucose].Should().Be(1);
        result.ItemsSynced[SyncDataType.Boluses].Should().Be(2);
        result.ItemsSynced[SyncDataType.Notes].Should().Be(1);
        result.DosesUnreadable.Should().Be(2);
        result.ItemsUnreadable.Should().Be(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(PenBoluses)]
    [InlineData(PenBasals)]
    [InlineData(LoggedInsulin)]
    [InlineData(GlookoConstants.Ssv2PumpSettingsPath)]
    public async Task A_recorrection_counts_a_dose_it_moved_once_wherever_the_session_ends(string? endsAt)
    {
        var account = Account();
        account.SessionEndsAt = endsAt;

        var result = await account.SyncAsync(SyncRequest.Recorrection(GlookoAccount.Now.AddDays(-2), GlookoAccount.Now));

        result.Success.Should().BeTrue();
        account.SessionEndsAt.Should().BeNull();
        (result.DosesUnreadable, result.DosesRedated).Should().Be((2, 1), "the pen bolus has a guid that names its row");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Egvs)]
    [InlineData(Boluses)]
    [InlineData(GlookoConstants.MeterReadingsPath)]
    [InlineData(PenBoluses)]
    [InlineData(PenBasals)]
    [InlineData(LoggedInsulin)]
    [InlineData(Notes)]
    [InlineData(GlookoConstants.Ssv2PumpSettingsPath)]
    [InlineData(Graph)]
    public async Task Every_record_is_counted_once_wherever_the_session_ends(string? endsAt)
    {
        var account = Account();
        account.SessionEndsAt = endsAt;

        var result = await account.SyncAsync();

        result.Success.Should().BeTrue();
        account.SessionEndsAt.Should().BeNull();
        ShouldCountEachOnce(result);
    }

    /// <summary>The run reads the last 48 hours of every feed again, behind the cursors it stored in its first pass.</summary>
    [Fact]
    public async Task Every_record_is_counted_once_while_a_zone_is_new()
    {
        var account = Account();
        account.History.Clear();
        account.ProfileZone = "Australia/Brisbane";
        account.SessionEndsAt = LoggedInsulin;

        ShouldCountEachOnce(await account.SyncAsync());

        account.Of<Bolus>().Should().HaveCount(2);
    }

    [Fact]
    public async Task A_range_is_read_again_whole_and_every_record_is_counted_once()
    {
        var account = Account();
        account.SessionEndsAt = LoggedInsulin;

        ShouldCountEachOnce(await account.SyncAsync(new SyncRequest { From = Now.AddDays(-2), To = Now }));

        account.Asked(Foods, "lastUpdatedAt").Should().HaveCount(2);
    }

    [Fact]
    public async Task A_feed_that_failed_before_the_session_ended_is_read_again_and_the_others_are_not()
    {
        var account = Account();
        account.SessionEndsAt = LoggedInsulin;
        account.Fails[PenBasals] = HttpStatusCode.InternalServerError;

        var result = await account.SyncAsync();

        result.Errors.Should().Equal("Failed to fetch BasalInjections");
        account.Asked(PenBasals, "lastGuid").Should().HaveCount(6, "each pass asks three times");
        account.Asked(PenBoluses, "lastGuid").Should().ContainSingle();
        ShouldCountEachOnce(result);
    }

    [Fact]
    public async Task A_batch_the_store_refused_before_the_session_ended_is_read_again_and_counted_once()
    {
        var account = Account();
        account.SessionEndsAt = Notes;
        var refused = 0;
        account.Refuses = records => records[0] is Bolus && refused++ == 0;

        var result = await account.SyncAsync();

        refused.Should().BeGreaterThan(1);
        result.Success.Should().BeTrue();
        ShouldCountEachOnce(result);
    }

    [Fact]
    public async Task A_feed_read_in_part_before_the_session_ended_is_still_reported()
    {
        var account = Account();
        account.SessionEndsAt = PenBoluses;
        account.Answers[Egvs] = """
            {"egvs":[{"guid":"g1","displayTime":"2026-07-20T08:00:00.000Z","glucoseValue":12000}],"lastPage":false}
            """;

        var result = await account.SyncAsync();

        result.Success.Should().BeFalse();
        result.Errors.Should().Equal("Glooko sent only a part of Glucose");
        ShouldCountEachOnce(result);
    }

    /// <summary>
    /// The first pass could not move the stored insulin of a type that is off, and its feeds are not read again. So
    /// the zone does not count as walked, and the next run moves it.
    /// </summary>
    [Fact]
    public async Task Insulin_the_first_pass_left_at_another_hour_is_moved_by_the_next_run()
    {
        var account = Account();
        account.History.Clear();
        account.ProfileZone = "Australia/Brisbane";
        account.Config.SyncBoluses = false;
        account.Fails[GlookoConstants.ScheduledBasalsPath] = HttpStatusCode.InternalServerError;
        account.SessionEndsAt = PenBoluses;
        account.OnSessionEnd = () => account.Fails.Clear();

        await account.SyncAsync();
        account.State.Vendor.Should().NotContainKey(GlookoConstants.Ssv2ReadZonesKey);

        (await account.SyncAsync()).Success.Should().BeTrue();
        account.Moved.OfType<Bolus>().Should().Contain(b => b.Insulin == 4);
    }
}
