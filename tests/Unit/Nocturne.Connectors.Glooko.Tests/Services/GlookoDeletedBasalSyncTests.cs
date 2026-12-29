using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>A basal Glooko deleted is not stored, and one stored before is removed.</summary>
public class GlookoDeletedBasalSyncTests
{
    private const string Night = "2025-11-02T01:10:00.000Z";

    private static readonly long Ten = GlookoAccount.Utc("10:00", 0).Ticks;

    private static string Key(string feed, SyncDataType type) => GlookoConstants.Ssv2CursorKey(feed, type);

    private static readonly string[] BasalIds =
        [GlookoTempBasalId.V2Scheduled.Of(Ten), GlookoTempBasalId.V2Temporary.Of(Ten), GlookoTempBasalId.V2Suspend.Of(Ten)];

    private static readonly string SuspensionId = $"glooko_v2_suspend_{Ten}";

    private static string Record(bool deleted, string at = "2026-07-20T10:00:00.000Z", double rate = 1) =>
        JsonSerializer.Serialize(new { timestamp = at, rate, duration = 3600, softDeleted = deleted });

    private static string Page(string list, params string[] records) =>
        $$"""{"{{list}}":[{{string.Join(',', records)}}],"lastPage":true,"lastUpdatedAt":"2026-07-20T12:00:00Z","lastGuid":"last"}""";

    private static GlookoAccount Account(bool ssv2, params string[] records)
    {
        var account = new GlookoAccount
        {
            LatestStored = GlookoAccount.Now,
            History = { GlookoAccount.From("America/New_York", DateTime.MinValue) },
            Answers =
            {
                [GlookoConstants.ScheduledBasalsPath] = Page("scheduledBasals", records),
                [GlookoConstants.TemporaryBasalsPath] = Page("temporaryBasals", records),
                [GlookoConstants.SuspendBasalsPath] = Page("suspendBasals", records),
            },
        };
        account.Config.UseV3Api = false;
        account.Config.UseSsv2Sync = ssv2;
        return account;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deleted_basal_is_not_stored_and_its_stored_rows_are_removed(bool ssv2)
    {
        var account = Account(ssv2, Record(deleted: true));

        var result = await account.SyncAsync();

        result.Success.Should().BeTrue();
        account.Of<TempBasal>().Should().BeEmpty();
        account.Of<StateSpan>().Should().BeEmpty();
        account.Removed.Distinct().Should().BeEquivalentTo([.. BasalIds, SuspensionId]);
    }

    [Fact]
    public async Task A_windowed_read_keeps_the_stored_row_of_a_time_with_a_deleted_and_a_live_basal()
    {
        var account = Account(ssv2: false, Record(deleted: true), Record(deleted: false));

        await account.SyncAsync();

        account.Of<TempBasal>().Select(span => span.LegacyId).Distinct().Should().BeEquivalentTo(BasalIds);
        account.Removed.Should().BeEmpty();
    }

    /// <summary>Its id can be the one of the basal of the other hour.</summary>
    [Fact]
    public async Task A_deleted_basal_of_the_repeated_hour_removes_nothing()
    {
        var account = Account(ssv2: true, Record(deleted: true, Night));

        await account.SyncAsync();

        account.Of<TempBasal>().Should().BeEmpty();
        account.Removed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_deleted_basal_whose_time_cannot_be_read_does_not_count_as_a_record_that_was_missed()
    {
        var account = Account(ssv2: false, Record(deleted: true, at: ""));

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Removed.Should().BeEmpty();
        new GlookoTempBasalMapper("glooko-connector", OneZoneGlookoTime.Unzoned(), NullLogger.Instance)
            .TransformV2ToTempBasals(new GlookoBatchData { TempBasals = [new GlookoTempBasal { SoftDeleted = true }] })
            .SkippedRecords.Should().Be(0);
    }

    [Fact]
    public async Task Only_the_types_a_run_syncs_lose_rows()
    {
        var basals = Account(ssv2: true, Record(deleted: true));
        await basals.SyncAsync(SyncDataType.TempBasals);
        basals.Removed.Should().BeEquivalentTo(BasalIds);

        var modes = Account(ssv2: true, Record(deleted: true));
        await modes.SyncAsync(SyncDataType.StateSpans);
        modes.Removed.Should().Equal(SuspensionId);
    }

    [Fact]
    public async Task While_insulin_is_held_no_basal_is_removed_and_the_deletion_is_read_again()
    {
        var account = Account(ssv2: true, Record(deleted: true));
        account.History.Clear();
        account.ProfileZone = "America/New_York";
        account.Fails[GlookoConstants.NormalBolusesPath] = HttpStatusCode.InternalServerError;

        await account.SyncAsync();

        account.Removed.Should().Equal(SuspensionId);
        account.State.Vendor.Should().NotContainKey(Key(GlookoConstants.ScheduledBasalsPath, SyncDataType.TempBasals));

        account.Fails.Clear();
        await account.SyncAsync();
        account.Removed.Should().Contain(BasalIds);
    }

    [Fact]
    public async Task Only_the_feeds_whose_deletions_are_followed_are_asked_for_deleted_records()
    {
        var account = Account(ssv2: true, Record(deleted: false));

        await account.SyncAsync();

        account.Requests.Where(uri => uri.Query.Contains("sendSoftDeleted=true")).Select(uri => uri.AbsolutePath).Distinct()
            .Should().BeEquivalentTo(
                [
                    GlookoConstants.ScheduledBasalsPath, GlookoConstants.TemporaryBasalsPath, GlookoConstants.SuspendBasalsPath,
                    GlookoConstants.NormalBolusesPath, GlookoConstants.FoodsPath, GlookoConstants.Ssv2ExtendedBolusesPath,
                    GlookoConstants.Ssv2InjectionBolusesPath, GlookoConstants.Ssv2InjectionBasalsPath,
                    GlookoConstants.Ssv2InsulinEventsPath, GlookoConstants.Ssv2CarbsEventsPath,
                    .. GlookoDeletedRecordSyncTests.Records.Select(row => (string)row[0]),
                ]);
        account.Requests.Should().Contain(uri => uri.Query.Contains("sendSoftDeleted=false"));
    }

    [Theory]
    [InlineData(SyncDataType.CarbIntake, 0, 1)]
    [InlineData(SyncDataType.Boluses, 1, 0)]
    public async Task The_carbs_of_an_extended_bolus_are_stored_whichever_of_the_two_types_is_on(
        SyncDataType only, int boluses, int carbs)
    {
        var account = Account(ssv2: true);
        account.Answers[GlookoConstants.Ssv2ExtendedBolusesPath] = Page("extendedBoluses",
            """{"guid":"x1","pumpTimestamp":"2026-07-20T18:00:00.000Z","insulinDelivered":5,"carbsInput":45}""");

        (await account.SyncAsync(only)).Success.Should().BeTrue();

        account.Of<Bolus>().Should().HaveCount(boluses);
        account.Of<CarbIntake>().Select(intake => intake.Carbs).Should().Equal(Enumerable.Repeat(45.0, carbs));
        account.State.Vendor.ContainsKey(Key(GlookoConstants.Ssv2ExtendedBolusesPath, SyncDataType.Boluses)).Should().Be(boluses > 0);
        account.State.Vendor.ContainsKey(Key(GlookoConstants.Ssv2ExtendedBolusesPath, SyncDataType.CarbIntake)).Should().Be(carbs > 0);

        await account.SyncAsync(only);
        (account.Of<Bolus>().Count, account.Of<CarbIntake>().Count).Should().Be((boluses, carbs), "the feed is read on from its cursor");

        await account.SyncAsync();
        account.Of<Bolus>().Should().NotBeEmpty();
        account.Of<CarbIntake>().Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(SyncDataType.CarbIntake)]
    [InlineData(SyncDataType.Boluses)]
    public async Task An_extended_bolus_whose_dose_or_carbs_were_refused_is_read_again(SyncDataType refused)
    {
        var account = Account(ssv2: true);
        account.Answers[GlookoConstants.Ssv2ExtendedBolusesPath] = Page("extendedBoluses",
            """{"guid":"x1","pumpTimestamp":"2026-07-20T18:00:00.000Z","insulinDelivered":5,"carbsInput":45}""");
        account.Refuses = records => records[0] is Bolus && refused == SyncDataType.Boluses
            || records[0] is CarbIntake && refused == SyncDataType.CarbIntake;

        (await account.SyncAsync()).Success.Should().BeFalse();

        account.State.Vendor.Should().NotContainKeys(
            Key(GlookoConstants.Ssv2ExtendedBolusesPath, SyncDataType.Boluses), Key(GlookoConstants.Ssv2ExtendedBolusesPath, SyncDataType.CarbIntake));
    }

    private static string PageAt(string guid, params string[] records) =>
        $$"""{"scheduledBasals":[{{string.Join(',', records)}}],"lastPage":true,"lastUpdatedAt":"2026-07-20T12:00:00Z","lastGuid":"{{guid}}"}""";

    /// <summary>An SSV2 account whose cursor stands at "c1", with what is changed since and what the feed holds in all.</summary>
    private static async Task<GlookoAccount> ReadOnAsync(string first, string changed, string all)
    {
        var account = Account(ssv2: true);
        account.Answers[GlookoConstants.ScheduledBasalsPath] = PageAt("c1", first);
        await account.SyncAsync(SyncDataType.TempBasals);
        account.Published.Clear();

        account.NextPages[(GlookoConstants.ScheduledBasalsPath, "c1")] = PageAt("c2", changed);
        account.Answers[GlookoConstants.ScheduledBasalsPath] = all;
        return account;
    }

    [Fact]
    public async Task A_deletion_read_alone_puts_the_live_basal_Glooko_has_at_its_time_in_place_of_the_stored_one()
    {
        var account = await ReadOnAsync(
            Record(deleted: false), changed: Record(deleted: true), all: PageAt("c2", Record(deleted: false, rate: 3), Record(deleted: true)));

        (await account.SyncAsync(SyncDataType.TempBasals)).Success.Should().BeTrue();

        account.Removed.Should().BeEmpty();
        account.Corrected.Select(span => (span.LegacyId, span.Rate)).Last().Should().Be((BasalIds[0], 3));
    }

    /// <summary>A basal of an hour that came twice can have the id of the one before it that was not read.</summary>
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task A_cut_off_read_corrects_no_stored_basal_of_the_repeated_hour(bool inFull, int corrected)
    {
        var account = Account(ssv2: false);
        account.Answers[GlookoConstants.ScheduledBasalsPath] =
            Page("scheduledBasals", Record(deleted: false, Night), Record(deleted: false, "2025-11-02T09:00:00.000Z"))
                .Replace("\"lastPage\":true", $"\"lastPage\":{(inFull ? "true" : "false")}");

        await account.SyncAsync(new SyncRequest
        {
            From = new DateTime(2025, 11, 1, 0, 0, 0, DateTimeKind.Utc),
            To = new DateTime(2025, 11, 4, 0, 0, 0, DateTimeKind.Utc),
            DataTypes = [SyncDataType.TempBasals],
        });

        account.Corrected.Should().HaveCount(corrected);
    }

    /// <summary>
    /// The basal of an hour ends a day after the end of the request, up to where a read goes, and Glooko may cut it off.
    /// </summary>
    [Theory]
    [InlineData(30, 0)]
    [InlineData(60, 0)]
    [InlineData(90, 1)]
    public async Task A_basal_that_comes_up_to_the_end_of_the_window_corrects_no_stored_one(int secondsLeft, int corrected)
    {
        var account = Account(ssv2: false);
        account.Answers[GlookoConstants.ScheduledBasalsPath] = Page("scheduledBasals", Record(deleted: false, "2025-10-21T10:00:00.000Z"));
        var end = new DateTime(2025, 10, 20, 15, 0, 0, DateTimeKind.Utc);

        await account.SyncAsync(new SyncRequest
        {
            From = end.AddDays(-2),
            To = end.AddSeconds(secondsLeft),
            DataTypes = [SyncDataType.TempBasals],
        });

        account.Of<TempBasal>().Should().ContainSingle();
        account.Corrected.Should().HaveCount(corrected);
    }

    [Fact]
    public async Task A_correction_the_store_refused_fails_the_run_and_the_feed_is_read_again()
    {
        var account = Account(ssv2: true, Record(deleted: false));
        account.RefusesCorrections = true;

        (await account.SyncAsync(SyncDataType.TempBasals)).Success.Should().BeFalse();

        account.Of<TempBasal>().Should().NotBeEmpty();
        account.State.Vendor.Should().NotContainKey(Key(GlookoConstants.ScheduledBasalsPath, SyncDataType.TempBasals));
    }

    [Fact]
    public async Task A_deletion_read_alone_does_not_replace_what_an_earlier_run_replaced()
    {
        const string noon = "2026-07-20T12:00:00.000Z";
        var account = await ReadOnAsync(
            Record(deleted: false), changed: Record(deleted: true),
            all: PageAt("c2", Record(deleted: true), Record(deleted: true, noon), Record(deleted: false, noon)));

        await account.SyncAsync(SyncDataType.TempBasals);

        account.Removed.Should().Equal(BasalIds[0]);
    }

    /// <summary>The first answer holds a new basal too, which the second read does not get to.</summary>
    [Theory]
    [InlineData("""{"message":"x"}""")]
    [InlineData("""{"lastPage":true}""")]
    [InlineData("""{"scheduledBasals":[],"lastPage":false}""")]
    public async Task A_second_read_that_ends_early_loses_no_basal_of_the_first(string all)
    {
        var account = await ReadOnAsync(
            Record(deleted: false), changed: $"{Record(deleted: true)},{Record(deleted: false, "2026-07-20T14:00:00.000Z", 0.9)}", all);

        await account.SyncAsync(SyncDataType.TempBasals);

        account.Of<TempBasal>().Select(span => span.Rate).Should().Equal(0.9);
        account.Removed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_deletion_read_alone_removes_the_stored_basal_when_Glooko_has_no_live_one_at_its_time()
    {
        var account = await ReadOnAsync(Record(deleted: false), changed: Record(deleted: true), all: PageAt("c2", Record(deleted: true)));

        (await account.SyncAsync(SyncDataType.TempBasals)).Success.Should().BeTrue();

        account.Removed.Should().Equal(BasalIds[0]);
        account.Asked(GlookoConstants.ScheduledBasalsPath, "startDate")[^1].Should().Be("2026-07-19T00:00:00.000Z");
        account.State.Vendor[Key(GlookoConstants.ScheduledBasalsPath, SyncDataType.TempBasals)].Deserialize<GlookoSsv2Cursor>()!.LastGuid.Should().Be("c2");
    }

    [Theory]
    [InlineData("""{"message":"x"}""")]
    [InlineData("""{"scheduledBasals":[{"timestamp":"2026-07-20T10:00:00.000Z","softDeleted":true}],"lastPage":false}""")]
    public async Task A_deletion_that_cannot_be_checked_removes_nothing(string all)
    {
        var account = await ReadOnAsync(Record(deleted: false), changed: Record(deleted: true), all);

        (await account.SyncAsync(SyncDataType.TempBasals)).Success.Should().BeFalse();

        account.Removed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_windowed_read_that_was_cut_off_removes_nothing()
    {
        var account = Account(ssv2: false);
        account.Answers[GlookoConstants.ScheduledBasalsPath] =
            $$"""{"scheduledBasals":[{{Record(deleted: true)}}],"lastPage":false}""";

        await account.SyncAsync(SyncDataType.TempBasals);

        account.Removed.Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"guid\":\"a\",", "\"guid\":\"b\",")]
    [InlineData("", "")]
    public async Task The_second_hour_of_the_night_is_stored_when_it_comes_in_a_later_run(string firstGuid, string secondGuid)
    {
        var first = $$"""{{{firstGuid}}"timestamp":"2025-11-02T01:00:00.000Z","rate":0.5,"duration":3600}""";
        var second = $$"""{{{secondGuid}}"timestamp":"2025-11-02T01:00:00.000Z","rate":0.9,"duration":3600}""";
        var account = await ReadOnAsync(first, changed: second, all: PageAt("c2", first, second));

        await account.SyncAsync(SyncDataType.TempBasals);

        var raw = new DateTime(2025, 11, 2, 1, 0, 0).Ticks;
        account.Of<TempBasal>().Select(span => (span.LegacyId, span.Rate, span.StartTimestamp.Hour)).Should().Equal(
            (GlookoTempBasalId.V2Scheduled.Of(raw), 0.5, 5), (GlookoTempBasalId.V2Scheduled.Of(raw, again: true), 0.9, 6));
    }

    [Fact]
    public async Task A_deleted_record_with_nothing_but_its_guid_does_not_stop_the_feed()
    {
        var account = Account(ssv2: true, """{"guid":"g","softDeleted":true,"timestamp":null,"duration":null,"rate":null}""", Record(deleted: false));

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Of<TempBasal>().Should().HaveCount(3);
    }

    [Fact]
    public async Task On_V3_foods_without_their_list_only_leave_out_the_extra_food_data()
    {
        var account = new GlookoAccount
        {
            Answers =
            {
                [GlookoAccount.Graph] = """{"series":{"scheduledBasal":[]}}""",
                [GlookoAccount.Histories] =
                    """{"histories":[{"type":"meals","item":{"guid":"m1","timestamp":"2026-07-20T10:00:00.000Z","carbs":30,"foods":[{"guid":"f1","name":"Toast","carbs":30}]}}]}""",
                [GlookoConstants.FoodsPath] = """{"message":"x"}""",
            },
        };
        account.Config.UseV3Api = true;

        var result = await account.SyncAsync(SyncDataType.Food);

        account.Requests.Should().Contain(uri => uri.AbsolutePath == GlookoConstants.FoodsPath);
        result.Errors.Should().BeEmpty();
    }

    /// <summary>An update from a version that stored no carbs, and a time with carbs switched off, both leave them out.</summary>
    [Fact]
    public async Task The_carbs_of_extended_boluses_read_without_them_are_read_once_from_the_start()
    {
        const string path = GlookoConstants.Ssv2ExtendedBolusesPath;
        var account = Account(ssv2: true);
        account.Answers[path] = Page("extendedBoluses",
            """{"guid":"old","pumpTimestamp":"2026-07-10T18:00:00.000Z","insulinDelivered":5,"carbsInput":45}""",
            """{"guid":"new","pumpTimestamp":"2026-07-20T18:00:00.000Z","insulinDelivered":5,"carbsInput":30}""");
        await account.SyncAsync(SyncDataType.Boluses);
        account.Of<CarbIntake>().Should().BeEmpty();

        await account.SyncAsync();
        await account.SyncAsync();

        account.Published.Where(p => p.Record is CarbIntake).Select(p => (((CarbIntake)p.Record).Carbs, p.Origin)).Should().Equal(
            (45.0, (WriteOrigin?)WriteOrigin.Backfill), (30.0, WriteOrigin.Live));
        account.Asked(path, "lastGuid")[^1].Should().Be(GlookoAccount.LastGuid);
        account.Asked(path, "lastGuid").Count(guid => guid != GlookoAccount.LastGuid).Should().Be(2);
    }

    [Theory]
    [InlineData("""{"message":"x"}""")]
    [InlineData("""{"scheduledBasals":[],"lastPage":false}""")]
    [InlineData("""{"lastPage":true}""")]
    public async Task A_second_read_cut_off_after_its_first_page_keeps_the_cursor_and_is_reported(string nextPage)
    {
        var account = await ReadOnAsync(
            Record(deleted: false), changed: Record(deleted: true),
            all: $$"""{"scheduledBasals":[{{Record(deleted: false, "2026-07-20T09:00:00.000Z")}}],"lastPage":false,"lastUpdatedAt":"2026-07-20T12:00:00Z","lastGuid":"p1"}""");
        account.NextPages[(GlookoConstants.ScheduledBasalsPath, "p1")] = nextPage;

        var result = await account.SyncAsync(SyncDataType.TempBasals);

        result.Errors.Should().Equal("Glooko sent only a part of TempBasals");
        account.Removed.Should().BeEmpty();
        account.State.Vendor[Key(GlookoConstants.ScheduledBasalsPath, SyncDataType.TempBasals)].Deserialize<GlookoSsv2Cursor>()!.LastGuid.Should().Be("c1");
    }

    [Fact]
    public async Task A_suspension_deleted_later_goes_as_a_basal_and_as_a_pump_mode()
    {
        string Suspensions(string guid, bool deleted) => PageAt(guid, Record(deleted)).Replace("scheduledBasals", "suspendBasals");
        var account = Account(ssv2: true);
        account.Answers[GlookoConstants.SuspendBasalsPath] = Suspensions("c1", deleted: false);
        await account.SyncAsync();

        account.Answers[GlookoConstants.SuspendBasalsPath] = Suspensions("c2", deleted: true);
        account.NextPages[(GlookoConstants.SuspendBasalsPath, "c1")] = Suspensions("c2", deleted: true);
        await account.SyncAsync();

        account.Removed.Should().BeEquivalentTo([BasalIds[2], SuspensionId]);
    }
}
