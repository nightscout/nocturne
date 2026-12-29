using System.Net;
using System.Text.Json;
using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>Doses, carbs and foods that Glooko deleted after they were stored.</summary>
public class GlookoDeletedDoseSyncTests
{
    private const string Boluses = GlookoConstants.NormalBolusesPath;
    private const string Bolus = """ "timestamp":"2026-07-20T10:00:00Z","insulinDelivered":10,"carbsInput":40 """;
    private const string Other = """ "timestamp":"2026-07-20T11:00:00Z","insulinDelivered":3,"carbsInput":0 """;

    /// <summary>One record of each feed, by its path, its list, its fields and how many rows it has.</summary>
    public static TheoryData<string, string, string, int> Records => new()
    {
        { Boluses, "normalBoluses", Bolus, 2 },
        { GlookoConstants.Ssv2ExtendedBolusesPath, "extendedBoluses", """ "pumpTimestamp":"2026-07-20T10:00:00Z","insulinDelivered":5,"carbsInput":45.5 """, 2 },
        { GlookoConstants.Ssv2InjectionBolusesPath, "injectionBoluses", """ "timestamp":"2026-07-20T10:00:00Z","insulinDelivered":4.5,"name":"Admelog" """, 1 },
        { GlookoConstants.Ssv2InjectionBasalsPath, "injectionBasals", """ "timestamp":"2026-07-20T10:00:00Z","insulinDelivered":20,"name":"Tresiba" """, 1 },
        { GlookoConstants.Ssv2InsulinEventsPath, "insulinEvents", """ "display_time":"2026-07-20T10:00:00Z","insulin":4,"insulin_type":"fast_acting" """, 1 },
        { GlookoConstants.Ssv2InsulinEventsPath, "insulinEvents", """ "display_time":"2026-07-20T10:00:00Z","insulin":14,"insulin_type":"long_acting" """, 1 },
        { GlookoConstants.Ssv2CarbsEventsPath, "carbsEvents", """ "displayTime":"2026-07-20T10:00:00Z","carbs":25.5 """, 1 },
        { GlookoConstants.FoodsPath, "foods", """ "timestamp":"2026-07-20T10:00:00Z","carbs":30,"name":"Toast" """, 2 },
    };

    private static string Guid(string? guid) => guid is null ? "" : $$""" "guid":"{{guid}}", """;

    private static string Record(string fields, bool deleted = false, string? guid = null) =>
        $$"""{ {{Guid(guid)}} {{fields}}, "softDeleted":{{(deleted ? "true" : "false")}}, "soft_deleted":{{(deleted ? "true" : "false")}} }""";

    private static string Page(string list, string lastGuid, params string[] records) =>
        $$"""{"{{list}}":[{{string.Join(',', records)}}],"lastPage":true,"lastUpdatedAt":"2026-07-20T12:00:00Z","lastGuid":"{{lastGuid}}"}""";

    private static GlookoAccount Account(bool ssv2 = true)
    {
        var account = new GlookoAccount
        {
            LatestStored = GlookoAccount.Now,
            History = { GlookoAccount.From("America/New_York", DateTime.MinValue) },
        };
        account.Config.UseV3Api = false;
        account.Config.UseSsv2Sync = ssv2;
        return account;
    }

    /// <summary>An SSV2 account that stored <paramref name="first"/>, with what changed since and what the feed holds in all.</summary>
    private static async Task<GlookoAccount> ReadOnAsync(string path, string list, string[] first, string[] changed, string all)
    {
        var account = Account();
        account.Answers[path] = Page(list, "c1", first);
        (await account.SyncAsync()).Success.Should().BeTrue();
        account.NextPages[(path, "c1")] = Page(list, "c2", changed);
        account.Answers[path] = all;
        return account;
    }

    private static List<string> StoredKeys(GlookoAccount account) =>
        [.. account.Published.Select(p => p.Record switch
        {
            ConnectorFoodEntryImport entry => entry.ExternalEntryId,
            IV4Record record => (record as ISyncIdentified)?.SyncIdentifier ?? record.LegacyId!,
            _ => null,
        }).OfType<string>().Distinct()];

    private static string? CursorOf(GlookoAccount account, string path, SyncDataType type) =>
        account.State.Vendor.GetValueOrDefault(GlookoConstants.Ssv2CursorKey(path, type))?.Deserialize<GlookoSsv2Cursor>()?.LastGuid;

    [Theory]
    [MemberData(nameof(Records))]
    public async Task Every_row_of_a_record_that_Glooko_deletes_later_is_removed(string path, string list, string fields, int rows)
    {
        foreach (var guid in new[] { null, "0b7b0a1c-guid" })
        {
            var account = await ReadOnAsync(
                path, list, [Record(fields, guid: guid)], [Record(fields, deleted: true, guid)],
                Page(list, "c2", Record(fields, deleted: true, guid)));
            var stored = StoredKeys(account);
            stored.Should().HaveCount(rows);
            account.Removed.Should().BeEmpty();

            (await account.SyncAsync()).Success.Should().BeTrue();

            account.Removed.Should().Contain(stored);
            StoredKeys(account).Should().BeEquivalentTo(stored, "a deleted record is not stored");
        }
    }

    /// <summary>A guid says which record was deleted, so nothing has to be read again.</summary>
    [Fact]
    public async Task A_deletion_that_names_only_its_guid_is_enough()
    {
        var account = await ReadOnAsync(
            GlookoConstants.Ssv2ExtendedBolusesPath, "extendedBoluses",
            [Record(""" "timestamp":"2026-07-20T10:00:00Z","insulinDelivered":5,"carbsInput":45 """, guid: "x")],
            ["""{"guid":"x","softDeleted":true,"timestamp":null,"pumpTimestamp":null,"insulinDelivered":null,"carbsInput":null,"extendedBolusDuration":null}"""],
            """{"message":"x"}""");

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Removed.Should().BeEquivalentTo(StoredKeys(account));
        account.Asked(GlookoConstants.Ssv2ExtendedBolusesPath, "startDate").Should().OnlyContain(start => start == null);
    }

    [Theory]
    [InlineData("""{"softDeleted":true,"timestamp":null,"insulinDelivered":null,"carbsInput":null,"deliveredUnits":null,"programmedUnits":null}""")]
    [InlineData("""{"softDeleted":true,"timestamp":"not a time","insulinDelivered":10}""")]
    public async Task A_deleted_bolus_that_names_no_row_removes_nothing_and_does_not_stop_the_feed(string nameless)
    {
        var account = await ReadOnAsync(Boluses, "normalBoluses", [Record(Bolus)], [nameless, Record(Other)], """{"message":"x"}""");

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Removed.Should().BeEmpty();
        account.Of<Bolus>().Select(bolus => bolus.Insulin).Should().Equal(10, 3);
    }

    /// <summary>Two equal boluses at one time have one id, so the deletion of one says nothing of the other.</summary>
    [Fact]
    public async Task A_deletion_read_alone_keeps_the_row_of_an_equal_bolus_Glooko_still_has()
    {
        var account = await ReadOnAsync(
            Boluses, "normalBoluses", [Record(Bolus)], [Record(Bolus, deleted: true)],
            Page("normalBoluses", "c2", Record(Bolus, deleted: true), Record(Bolus)));

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Removed.Should().BeEmpty();
        account.Asked(Boluses, "startDate").Should().Contain("2026-07-19T00:00:00.000Z");
        CursorOf(account, Boluses, SyncDataType.Boluses).Should().Be("c2");
    }

    [Theory]
    [InlineData("""{"message":"x"}""")]
    [InlineData("""{"normalBoluses":[{"timestamp":"2026-07-20T09:00:00Z","insulinDelivered":1}],"lastPage":false}""")]
    public async Task A_deletion_that_cannot_be_checked_removes_nothing_and_is_read_again(string all)
    {
        var account = await ReadOnAsync(Boluses, "normalBoluses", [Record(Bolus)], [Record(Bolus, deleted: true)], all);

        (await account.SyncAsync()).Success.Should().BeFalse();
        account.Removed.Should().BeEmpty();
        CursorOf(account, Boluses, SyncDataType.Boluses).Should().Be("c1");

        account.Answers[Boluses] = Page("normalBoluses", "c2", Record(Bolus, deleted: true));
        (await account.SyncAsync()).Success.Should().BeTrue();
        account.Removed.Should().HaveCount(2);
    }

    [Fact]
    public async Task Of_two_equal_foods_the_deleted_one_loses_the_row_that_the_live_one_does_not_need()
    {
        const string food = """ "timestamp":"2026-07-20T10:00:00Z","carbs":30,"name":"Toast" """;
        var account = await ReadOnAsync(
            GlookoConstants.FoodsPath, "foods", [Record(food), Record(food)], [Record(food, deleted: true)],
            Page("foods", "c2", Record(food), Record(food, deleted: true)));
        var second = account.Of<CarbIntake>()[1].LegacyId;
        var secondEntry = account.Of<ConnectorFoodEntryImport>()[1].ExternalEntryId;

        await account.SyncAsync();

        account.Removed.Should().BeEquivalentTo([second, secondEntry]);
    }

    /// <summary>Without a guid the two share all but their name, and an answer that lacks one does not say that it is gone.</summary>
    [Fact]
    public async Task A_food_sent_again_without_its_twin_removes_nothing()
    {
        const string toast = """ "timestamp":"2026-07-20T10:00:00Z","carbs":30,"name":"Toast" """;
        const string jam = """ "timestamp":"2026-07-20T10:00:00Z","carbs":30,"name":"Jam" """;
        var account = await ReadOnAsync(
            GlookoConstants.FoodsPath, "foods", [Record(toast), Record(jam)], [Record(toast)],
            Page("foods", "c2", Record(toast), Record(jam)));
        StoredKeys(account).Should().HaveCount(4);

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Removed.Should().BeEmpty();
        StoredKeys(account).Should().HaveCount(4);
    }

    /// <summary>The last version of a record that changed while its feed was read holds.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_record_on_two_pages_counts_as_it_was_sent_last(bool ssv2)
    {
        const string first = """ "timestamp":"2026-07-20T10:00:00Z","insulinDelivered":10,"carbsInput":40 """;
        var account = Account(ssv2);
        account.Answers[Boluses] = Page("normalBoluses", "c1", Record(first, guid: "b"), Record(first, deleted: true, "b"));
        account.Answers[GlookoConstants.ScheduledBasalsPath] = Page("scheduledBasals", "c1",
            Record(""" "timestamp":"2026-07-20T10:00:00Z","rate":0.5,"duration":3600 """, guid: "s"),
            Record(""" "timestamp":"2026-07-20T10:00:00Z","rate":0.6,"duration":3600 """, guid: "s"));

        await account.SyncAsync();

        account.Of<Bolus>().Should().BeEmpty();
        account.Of<TempBasal>().Select(basal => basal.Rate).Distinct().Should().Equal(0.6);
        account.Removed.Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task On_V2_a_deleted_bolus_and_food_are_removed_and_a_cut_off_answer_removes_only_what_has_a_guid()
    {
        const string food = """ "timestamp":"2026-07-20T10:00:00Z","carbs":30,"name":"Toast" """;
        var account = Account(ssv2: false);
        account.Answers[Boluses] = Page("normalBoluses", "c1", Record(Bolus, deleted: true)).Replace("\"lastPage\":true", "\"lastPage\":false");
        account.Answers[GlookoConstants.FoodsPath] =
            Page("foods", "c1", Record(food, deleted: true), Record(food, deleted: true, "f")).Replace("\"lastPage\":true", "\"lastPage\":false");
        await account.SyncAsync();
        account.Removed.Distinct().Should().HaveCount(2).And.OnlyContain(id => id.EndsWith('f'));

        account.Removed.Clear();
        account.Answers[Boluses] = Page("normalBoluses", "c1", Record(Bolus, deleted: true));
        account.Answers[GlookoConstants.FoodsPath] = Page("foods", "c1", Record(food, deleted: true, "f"));
        (await account.SyncAsync()).Success.Should().BeTrue();
        account.Removed.Distinct().Should().HaveCount(4);
    }

    [Fact]
    public async Task Only_the_types_a_run_syncs_lose_rows_and_a_type_switched_on_later_loses_them_then()
    {
        var account = await ReadOnAsync(
            Boluses, "normalBoluses", [Record(Bolus)], [Record(Bolus, deleted: true)],
            Page("normalBoluses", "c2", Record(Bolus, deleted: true)));

        await account.SyncAsync(SyncDataType.CarbIntake);
        account.Removed.Should().Equal(account.Of<CarbIntake>().Select(intake => intake.LegacyId));

        await account.SyncAsync();
        account.Removed.Should().Contain(account.Of<Bolus>().Select(bolus => bolus.LegacyId));
    }

    /// <summary>Each record is deleted and sent again an hour later under another guid.</summary>
    [Theory]
    [MemberData(nameof(Records))]
    public async Task While_the_replacement_is_not_stored_no_feed_loses_the_deleted_record(string path, string list, string fields, int rows)
    {
        var later = fields.Replace("T10:", "T11:");
        var account = await ReadOnAsync(
            path, list, [Record(fields, guid: "a")], [Record(fields, deleted: true, "a"), Record(later, guid: "b")],
            Page(list, "c2", Record(fields, deleted: true, "a"), Record(later, guid: "b")));
        account.Refuses = _ => true;

        await account.SyncAsync();
        account.Removed.Should().BeEmpty();

        account.Refuses = _ => false;
        await account.SyncAsync();
        account.Removed.Distinct().Count().Should().BeGreaterThanOrEqualTo(rows);
    }

    [Fact]
    public async Task While_the_replacement_of_a_deleted_dose_is_not_stored_the_deleted_one_stays()
    {
        var account = await ReadOnAsync(
            Boluses, "normalBoluses", [Record(Bolus)], [Record(Bolus, deleted: true), Record(Other)],
            Page("normalBoluses", "c2", Record(Bolus, deleted: true), Record(Other)));
        account.Refuses = records => records[0] is Bolus;

        (await account.SyncAsync()).Success.Should().BeFalse();
        account.Removed.Should().BeEmpty();

        account.Refuses = _ => false;
        await account.SyncAsync();
        account.Removed.Should().HaveCount(2);
    }

    [Fact]
    public async Task While_insulin_is_held_no_dose_is_removed_and_the_deletion_is_read_again()
    {
        var account = Account();
        account.Answers[Boluses] = Page("normalBoluses", "c1", Record(""" "timestamp":"2026-07-20T10:00:00Z","insulinDelivered":10 """, deleted: true));
        account.History.Clear();
        account.ProfileZone = "America/New_York";
        account.Fails[GlookoConstants.ScheduledBasalsPath] = HttpStatusCode.InternalServerError;

        await account.SyncAsync();
        account.Removed.Should().BeEmpty();
        CursorOf(account, Boluses, SyncDataType.Boluses).Should().BeNull();

        account.Fails.Clear();
        await account.SyncAsync();
        account.Removed.Should().ContainSingle();
    }

    /// <summary>What the clock check reads tells when a device uploaded, which a deleted record does not need to.</summary>
    [Fact]
    public async Task The_clock_check_asks_for_no_deleted_records()
    {
        var account = Account();

        await account.SyncAsync();

        account.Asked(Boluses, "sendSoftDeleted").Should().Equal("false", "true");
    }
}
