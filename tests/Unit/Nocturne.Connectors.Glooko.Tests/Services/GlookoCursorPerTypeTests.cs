using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>A type that is switched on gets the SSV2 records that were read while it was off.</summary>
public class GlookoCursorPerTypeTests
{
    /// <summary>One feed with a record of a type that is on and one of a type that is switched on later.</summary>
    public static TheoryData<string, string, string, SyncDataType, SyncDataType> Feeds => new()
    {
        { GlookoConstants.NormalBolusesPath, "normalBoluses", """ "timestamp":"2026-07-01T10:00:00Z","insulinDelivered":5,"carbsInput":40 """, SyncDataType.CarbIntake, SyncDataType.Boluses },
        { GlookoConstants.NormalBolusesPath, "normalBoluses", """ "timestamp":"2026-07-01T10:00:00Z","insulinDelivered":5,"carbsInput":40 """, SyncDataType.Boluses, SyncDataType.CarbIntake },
        { GlookoConstants.Ssv2ExtendedBolusesPath, "extendedBoluses", """ "timestamp":"2026-07-01T10:00:00Z","insulinDelivered":5,"carbsInput":40 """, SyncDataType.CarbIntake, SyncDataType.Boluses },
        { GlookoConstants.SuspendBasalsPath, "suspendBasals", """ "timestamp":"2026-07-01T10:00:00Z","duration":600 """, SyncDataType.StateSpans, SyncDataType.TempBasals },
        { GlookoConstants.SuspendBasalsPath, "suspendBasals", """ "timestamp":"2026-07-01T10:00:00Z","duration":600 """, SyncDataType.TempBasals, SyncDataType.StateSpans },
        { GlookoConstants.ScheduledBasalsPath, "scheduledBasals", """ "timestamp":"2026-07-01T10:00:00Z","duration":600,"rate":1 """, SyncDataType.Boluses, SyncDataType.TempBasals },
        { GlookoConstants.TemporaryBasalsPath, "temporaryBasals", """ "timestamp":"2026-07-01T10:00:00Z","duration":600,"rate":1 """, SyncDataType.Boluses, SyncDataType.TempBasals },
        { GlookoConstants.FoodsPath, "foods", """ "timestamp":"2026-07-01T10:00:00Z","carbs":30,"name":"Toast" """, SyncDataType.Food, SyncDataType.CarbIntake },
        { GlookoConstants.FoodsPath, "foods", """ "timestamp":"2026-07-01T10:00:00Z","carbs":30,"name":"Toast" """, SyncDataType.CarbIntake, SyncDataType.Food },
        { GlookoConstants.MeterReadingsPath, "readings", """ "timestamp":"2026-07-01T10:00:00Z","value":10000 """, SyncDataType.Boluses, SyncDataType.ManualBG },
        { GlookoConstants.Ssv2InjectionBolusesPath, "injectionBoluses", """ "timestamp":"2026-07-01T10:00:00Z","insulinDelivered":4 """, SyncDataType.BasalInjections, SyncDataType.Boluses },
        { GlookoConstants.Ssv2InjectionBasalsPath, "injectionBasals", """ "timestamp":"2026-07-01T10:00:00Z","insulinDelivered":20 """, SyncDataType.Boluses, SyncDataType.BasalInjections },
        { GlookoConstants.Ssv2InsulinEventsPath, "insulinEvents", """ "display_time":"2026-07-01T10:00:00Z","insulin":4,"insulin_type":"fast_acting" """, SyncDataType.BasalInjections, SyncDataType.Boluses },
        { GlookoConstants.Ssv2InsulinEventsPath, "insulinEvents", """ "display_time":"2026-07-01T10:00:00Z","insulin":14,"insulin_type":"long_acting" """, SyncDataType.Boluses, SyncDataType.BasalInjections },
    };

    private static int Stored(GlookoAccount account, SyncDataType type) => account.Published.Count(p => type switch
    {
        SyncDataType.Boluses => p.Record is Bolus,
        SyncDataType.CarbIntake => p.Record is CarbIntake,
        SyncDataType.TempBasals => p.Record is TempBasal,
        SyncDataType.StateSpans => p.Record is StateSpan,
        SyncDataType.Food => p.Record is ConnectorFoodEntryImport,
        SyncDataType.ManualBG => p.Record is BGCheck,
        _ => p.Record is BasalInjection,
    });

    private static GlookoAccount Account(string path, string list, string fields)
    {
        var account = new GlookoAccount
        {
            LatestStored = GlookoAccount.Now,
            History = { GlookoAccount.From("America/New_York", DateTime.MinValue) },
            Answers =
            {
                [path] = $$"""{"{{list}}":[{ {{fields}} }],"lastPage":true,"lastUpdatedAt":"2026-07-20T12:00:00Z","lastGuid":"{{GlookoAccount.LastGuid}}"}""",
            },
        };
        account.Config.UseV3Api = false;
        account.Config.UseSsv2Sync = true;
        return account;
    }

    [Theory]
    [MemberData(nameof(Feeds))]
    public async Task A_type_switched_on_later_gets_what_was_read_without_it(
        string path, string list, string fields, SyncDataType first, SyncDataType later)
    {
        var account = Account(path, list, fields);
        await account.SyncAsync(first);
        await account.SyncAsync(first);
        Stored(account, later).Should().Be(0);

        (await account.SyncAsync(first, later)).Success.Should().BeTrue();
        Stored(account, later).Should().Be(1);

        var stored = account.Published.Count;
        await account.SyncAsync(first, later);
        account.Published.Should().HaveCount(stored, "both types are read on from the cursor");
    }

    [Theory]
    [MemberData(nameof(Feeds))]
    public async Task What_a_type_missed_long_ago_is_no_news(
        string path, string list, string fields, SyncDataType first, SyncDataType later)
    {
        var account = Account(path, list, fields);
        await account.SyncAsync(first);
        account.Published.Clear();

        await account.SyncAsync(first, later);

        account.Published.Where(p => p.Record is not ConnectorFoodEntryImport).Select(p => p.Origin)
            .Should().OnlyContain(origin => origin == WriteOrigin.Backfill);
    }

    /// <summary>Carbs were off for the second page of the feed, so they go on from the first one.</summary>
    [Fact]
    public async Task A_type_that_was_off_for_a_while_goes_on_from_where_it_stopped()
    {
        const string path = GlookoConstants.NormalBolusesPath;
        static string Page(string guid, string updated, string day) =>
            $$"""{"normalBoluses":[{"timestamp":"{{day}}T10:00:00Z","insulinDelivered":5,"carbsInput":40}],"lastPage":true,"lastUpdatedAt":"{{updated}}","lastGuid":"{{guid}}"}""";
        var account = Account(path, "normalBoluses", "");
        account.Answers[path] = Page("c1", "2026-07-05T12:00:00Z", "2026-07-01");
        account.NextPages[(path, "c1")] = Page(GlookoAccount.LastGuid, "2026-07-10T12:00:00Z", "2026-07-02");
        await account.SyncAsync(SyncDataType.Boluses, SyncDataType.CarbIntake);
        await account.SyncAsync(SyncDataType.Boluses);
        account.Published.Clear();

        await account.SyncAsync(SyncDataType.Boluses, SyncDataType.CarbIntake);

        var intake = account.Published.Where(p => p.Record is CarbIntake).Should().ContainSingle().Subject;
        ((CarbIntake)intake.Record).Timestamp.Day.Should().Be(2);
        intake.Origin.Should().Be(WriteOrigin.Backfill);
    }

    /// <summary>The account logs no foods, so their feed never gets a cursor.</summary>
    [Fact]
    public async Task A_record_that_comes_late_while_no_type_is_behind_is_news()
    {
        const string path = GlookoConstants.NormalBolusesPath;
        var account = Account(path, "normalBoluses", """ "timestamp":"2026-07-01T10:00:00Z","insulinDelivered":5 """);
        account.Answers[path] = account.Answers[path].Replace(GlookoAccount.LastGuid + "\"", "c1\"");
        await account.SyncAsync();
        account.Published.Clear();
        account.NextPages[(path, "c1")] =
            """{"normalBoluses":[{"timestamp":"2026-07-02T10:00:00Z","insulinDelivered":3,"carbsInput":20}],"lastPage":true,"lastUpdatedAt":"2026-07-20T12:00:00Z","lastGuid":"c2"}""";

        await account.SyncAsync();

        account.Published.Select(p => p.Origin).Should().Equal(WriteOrigin.Live, WriteOrigin.Live);
    }

    [Fact]
    public async Task A_feed_of_which_no_type_is_on_is_not_read()
    {
        var account = Account(GlookoConstants.FoodsPath, "foods", """ "timestamp":"2026-07-01T10:00:00Z","carbs":30 """);

        await account.SyncAsync(SyncDataType.TempBasals);

        account.Requests.Select(uri => uri.AbsolutePath).Should().NotContain(
            [GlookoConstants.FoodsPath, GlookoConstants.MeterReadingsPath, GlookoConstants.Ssv2InsulinEventsPath]);
        account.State.Vendor.Keys.Should().NotContain(key => key.StartsWith(GlookoConstants.FoodsPath));
    }

    /// <summary>A stored bolus moves to a new zone with the basals, whether or not boluses are synced now.</summary>
    [Fact]
    public async Task In_a_new_zone_the_recent_records_of_a_type_that_is_off_are_read_to_move_their_rows()
    {
        var account = Account(GlookoConstants.NormalBolusesPath, "normalBoluses", """ "timestamp":"2026-07-20T10:00:00Z","insulinDelivered":5 """);
        account.History.Clear();
        account.ProfileZone = "America/New_York";

        await account.SyncAsync(SyncDataType.TempBasals);

        account.Moved.OfType<Bolus>().Should().ContainSingle();
        account.Of<Bolus>().Should().BeEmpty();
        account.Asked(GlookoConstants.NormalBolusesPath, "lastUpdatedAt")[^1].Should().StartWith("2026-07-19T06:00:00");
        account.State.Vendor.Keys.Should().NotContain(key => key.StartsWith(GlookoConstants.NormalBolusesPath));
    }
}
