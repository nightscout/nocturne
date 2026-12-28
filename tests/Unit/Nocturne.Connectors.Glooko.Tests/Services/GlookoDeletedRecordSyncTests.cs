using System.Text.Json;
using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>Readings, notes, activities, health samples and pump events that Glooko deleted after they were stored.</summary>
public class GlookoDeletedRecordSyncTests
{
    private const string Meter = """ "timestamp":"2026-07-20T10:00:00Z","value":12000 """;
    private const string Cgm = """ "display_time":"2026-07-20T10:00:00Z","bg_value":12000 """;

    /// <summary>One record of each feed, by its path, its list, its fields and the type it syncs under.</summary>
    public static TheoryData<string, string, string, SyncDataType> Records => new()
    {
        { GlookoConstants.MeterReadingsPath, "readings", Meter, SyncDataType.ManualBG },
        { GlookoConstants.Ssv2NotesPath, "notes", """ "timestamp":"2026-07-20T10:00:00Z","value":"Felt low" """, SyncDataType.Notes },
        { GlookoConstants.Ssv2ExercisesPath, "exercises", """ "timestamp":"2026-07-20T10:00:00Z","name":"Run","duration":1800 """, SyncDataType.Activity },
        { GlookoConstants.Ssv2ExerciseEventsPath, "exerciseEvents", """ "display_time":"2026-07-20T10:00:00Z","duration":30,"intensity":"light" """, SyncDataType.Activity },
        { GlookoConstants.Ssv2WeightsPath, "weights", """ "timestamp":"2026-07-20T10:00:00Z","value":86700 """, SyncDataType.Activity },
        { GlookoConstants.Ssv2ValidicWeightsPath, "weights", """ "timestamp":"2026-07-20T10:00:00Z","weight":68.5 """, SyncDataType.Activity },
        { GlookoConstants.Ssv2RoutinesPath, "routines", """ "timestamp":"2026-07-20T10:00:00Z","steps":6717.7 """, SyncDataType.Activity },
        { GlookoConstants.Ssv2BiometricMeasurementsPath, "biometricMeasurements", """ "timestamp":"2026-07-20T10:00:00Z","restingHeartrate":61.2 """, SyncDataType.Activity },
        { GlookoConstants.Ssv2PumpEventsPath, "events", """ "pumpTimestamp":"2026-07-20T10:00:00Z","type":"reservoir_change" """, SyncDataType.DeviceEvents },
        { GlookoConstants.Ssv2AlarmsPath, "alarms", """ "pump_timestamp":"2026-07-20T10:00:00Z","value":"raw_occlusion" """, SyncDataType.DeviceEvents },
        { GlookoConstants.Ssv2EgvsPath, "egvs", """ "displayTime":"2026-07-20T10:00:00Z","glucoseValue":12000 """, SyncDataType.Glucose },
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
            IV4Record record => (record as ISyncIdentified)?.SyncIdentifier ?? record.LegacyId!,
            Activity activity => activity.Id,
            BodyWeight weight => weight.Id,
            StepCount steps => steps.Id,
            HeartRate rate => rate.Id,
            SystemEvent systemEvent => systemEvent.OriginalId,
            _ => null,
        }).OfType<string>().Distinct()];

    private static string? CursorOf(GlookoAccount account, string path, SyncDataType type) =>
        account.State.Vendor.GetValueOrDefault(GlookoConstants.Ssv2CursorKey(path, type))?.Deserialize<GlookoSsv2Cursor>()?.LastGuid;

    [Theory]
    [MemberData(nameof(Records))]
    public async Task The_row_of_a_record_that_Glooko_deletes_later_is_removed(string path, string list, string fields, SyncDataType type)
    {
        var account = await ReadOnAsync(
            path, list, [Record(fields, guid: "a"), Record(fields.Replace("T10:", "T11:"), guid: "b")],
            [Record(fields, deleted: true, "a")], """{"message":"x"}""");
        var stored = StoredKeys(account);
        stored.Should().HaveCount(2);
        account.Removed.Should().BeEmpty();

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Removed.Should().Equal(stored[0]);
        StoredKeys(account).Should().BeEquivalentTo(stored, "a deleted record is not stored");
        account.Asked(path, "startDate").Should().OnlyContain(start => start == null, "a guid says which record was deleted");
        CursorOf(account, path, type).Should().Be("c2");
    }

    /// <summary>Glooko can send a deleted record without its values, which must not cost the records beside it.</summary>
    [Theory]
    [MemberData(nameof(Records))]
    public async Task A_deletion_without_values_is_enough(string path, string list, string fields, SyncDataType type)
    {
        const string emptied =
            """
            {"guid":"a","softDeleted":true,"soft_deleted":true,"timestamp":null,"value":null,"name":null,"duration":null,
             "display_time":null,"event_time":null,"displayTime":null,"glucoseValue":null,"calculated":null,"intensity":null,
             "weight":null,"manual":null,"manuallyEnteredText":null,"steps":null,"restingHeartrate":null,"pumpTimestamp":null,
             "pump_timestamp":null,"type":null,"meterMealTag":null}
            """;
        var account = await ReadOnAsync(
            path, list, [Record(fields, guid: "a")], [emptied, Record(fields.Replace("T10:", "T11:"), guid: "b")], """{"message":"x"}""");
        var first = StoredKeys(account).Single();

        (await account.SyncAsync(type)).Success.Should().BeTrue();

        account.Removed.Should().Equal(first);
        StoredKeys(account).Should().HaveCount(2);
    }

    /// <summary>Without a guid the id holds the time, so a live record of that time has the same row.</summary>
    [Theory]
    [MemberData(nameof(Records))]
    public async Task A_deletion_without_a_guid_is_checked_against_the_feed(string path, string list, string fields, SyncDataType type)
    {
        foreach (var twin in new[] { true, false })
        {
            var account = await ReadOnAsync(
                path, list, [Record(fields)], [Record(fields, deleted: true)],
                Page(list, "c2", twin ? [Record(fields, deleted: true), Record(fields)] : [Record(fields, deleted: true)]));
            var stored = StoredKeys(account);

            (await account.SyncAsync()).Success.Should().BeTrue();

            var checkedByTime = path != GlookoConstants.Ssv2EgvsPath;
            account.Removed.Should().Equal(twin || !checkedByTime ? [] : stored);
            if (checkedByTime)
                account.Asked(path, "startDate").Should().Contain("2026-07-19T00:00:00.000Z");
            else
                account.Asked(path, "startDate").Should().OnlyContain(start => start == null, "the feed ignores a start date");
            CursorOf(account, path, type).Should().Be("c2");
        }
    }

    [Theory]
    [MemberData(nameof(Records))]
    public async Task While_its_replacement_is_not_stored_the_deleted_record_stays(string path, string list, string fields, SyncDataType type)
    {
        var account = await ReadOnAsync(
            path, list, [Record(fields, guid: "a")],
            [Record(fields, deleted: true, "a"), Record(fields.Replace("T10:", "T11:"), guid: "b")], """{"message":"x"}""");
        account.Refuses = _ => true;

        await account.SyncAsync();
        account.Removed.Should().BeEmpty();
        CursorOf(account, path, type).Should().Be("c1");

        account.Refuses = _ => false;
        await account.SyncAsync();
        account.Removed.Should().ContainSingle();
        CursorOf(account, path, type).Should().Be("c2");
    }

    /// <summary>The last version of a record that changed while its feed was read holds.</summary>
    [Theory]
    [MemberData(nameof(Records))]
    public async Task A_record_on_two_pages_counts_as_it_was_sent_last(string path, string list, string fields, SyncDataType type)
    {
        foreach (var deletedLast in new[] { true, false })
        {
            var account = Account();
            account.Answers[path] = Page(list, "c1", Record(fields, !deletedLast, "a"), Record(fields, deletedLast, "a"));

            (await account.SyncAsync(type)).Success.Should().BeTrue();

            StoredKeys(account).Should().HaveCount(deletedLast ? 0 : 1);
            account.Removed.Should().HaveCount(deletedLast ? 1 : 0);
        }
    }

    [Theory]
    [InlineData(GlookoConstants.MeterReadingsPath, Meter)]
    [InlineData(GlookoConstants.CgmReadingsPath, Cgm)]
    public async Task On_V2_a_deleted_reading_is_removed_and_a_cut_off_answer_removes_only_one_with_a_guid(string path, string fields)
    {
        var account = Account(ssv2: false);
        var stored = Page("readings", "c1", Record(fields), Record(fields, guid: "a"));
        account.Answers[path] = stored;
        (await account.SyncAsync()).Success.Should().BeTrue();
        var keys = StoredKeys(account);
        keys.Should().HaveCount(2);

        var deleted = Page("readings", "c1", Record(fields, deleted: true), Record(fields, deleted: true, "a"));
        account.Answers[path] = deleted.Replace("\"lastPage\":true", "\"lastPage\":false");
        await account.SyncAsync();
        account.Removed.Distinct().Should().Equal(keys[1]);

        account.Removed.Clear();
        account.Answers[path] = deleted;
        (await account.SyncAsync()).Success.Should().BeTrue();
        account.Removed.Distinct().Should().BeEquivalentTo(keys);

        account.Removed.Clear();
        account.Answers[path] = Page("readings", "c1", Record(fields, deleted: true), Record(fields));
        (await account.SyncAsync()).Success.Should().BeTrue();
        account.Removed.Should().BeEmpty("a live reading has the row");
    }

    [Theory]
    [InlineData(GlookoConstants.MeterReadingsPath, Meter)]
    [InlineData(GlookoConstants.CgmReadingsPath, Cgm)]
    public async Task On_V2_a_deleted_reading_of_a_type_that_is_not_synced_stays(string path, string fields)
    {
        var account = Account(ssv2: false);
        account.Answers[path] = Page("readings", "c1", Record(fields, deleted: true, "a"));

        await account.SyncAsync(SyncDataType.Boluses);

        account.Removed.Should().BeEmpty();
    }
}
