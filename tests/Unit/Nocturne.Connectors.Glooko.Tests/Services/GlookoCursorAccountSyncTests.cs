using System.Linq.Expressions;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Moq;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Xunit;
using static Nocturne.Connectors.Glooko.Tests.Services.GlookoAccount;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>What an SSV2 sync stores of an account, and which records it reads again.</summary>
public class GlookoCursorAccountSyncTests
{
    private const string Egvs = "/api/v2/cgm/egvs";
    private const string Boluses = "/api/v2/pumps/normal_boluses";
    private const string PenBoluses = "/api/v2/pumps/injection_boluses";
    private const string PenBasals = "/api/v2/pumps/injection_basals";
    private const string LoggedInsulin = "/api/v2/cgm/insulin_events";
    private const string ScheduledBasals = "/api/v2/pumps/scheduled_basals";
    private const string TemporaryBasals = "/api/v2/pumps/temporary_basals";
    private const string SuspendBasals = "/api/v2/pumps/suspend_basals";
    private const string ExtendedBoluses = "/api/v2/pumps/extended_boluses";
    private const string CarbsEvents = "/api/v2/cgm/carbs_events";
    private const string ExerciseEvents = "/api/v2/cgm/exercise_events";
    private const string Foods = "/api/v2/foods";
    private const string Notes = "/api/v2/notes";
    private const string Exercises = "/api/v2/exercises";
    private const string Alarms = "/api/v2/pumps/alarms";
    private const string Pumps = "/api/v2/pumps";
    private const string PumpSettings = "/api/v2/pumps/settings";

    private static string Page(string property, params string[] records) =>
        $$"""{"{{property}}":[{{string.Join(",", records)}}],"lastPage":true,"lastUpdatedAt":"2026-07-21T04:00:00.000Z","lastGuid":"last"}""";

    /// <summary>One record or more of every feed. The two feeds of exercise and of weight each have their own unit.</summary>
    private static GlookoAccount Account(string zone) => new()
    {
        Config = { UseSsv2Sync = true, UseV3Api = false },
        LatestStored = Now.AddHours(-1),
        History = { From(zone, DateTime.MinValue) },
        Answers =
        {
            [Egvs] = Page("egvs", """{"guid":"g1","displayTime":"2026-07-20T08:00:00.000Z","glucoseValue":12000,"trendArrow":"FORTY_FIVE_UP"}""",
                """{"guid":"g2","displayTime":"2026-07-20T08:05:00.000Z","glucoseValue":4500,"calculated":true}"""),
            ["/api/v2/readings"] = Page("readings",
                """{"guid":"r1","timestamp":"2026-07-20T07:00:00.000Z","value":11000}""",
                """{"guid":"r2","timestamp":"2026-07-20T07:05:00.000Z","value":0}""",
                """{"guid":"r3","timestamp":"2026-07-20T07:10:00.000Z","value":9000,"softDeleted":true}"""),
            [Boluses] = Page("normalBoluses", """{"pumpTimestamp":"2026-07-20T08:00:00.000Z","timestamp":"2026-07-20T08:00:00.000Z","insulinDelivered":4,"carbsInput":45}"""),
            ["/api/v2/pumps/scheduled_basals"] = Page("scheduledBasals", """{"timestamp":"2026-07-20T00:00:00.000Z","rate":0.85,"duration":3600}"""),
            ["/api/v2/pumps/temporary_basals"] = Page("temporaryBasals", """{"timestamp":"2026-07-20T01:00:00.000Z","rate":1.2,"duration":1800}"""),
            ["/api/v2/pumps/suspend_basals"] = Page("suspendBasals",
                """{"timestamp":"2026-07-20T02:00:00.000Z","duration":1800}""", """{"timestamp":"2026-07-20T23:00:00.000Z"}"""),
            ["/api/v2/foods"] = Page("foods", """
                {"guid":"f1","timestamp":"2026-07-20T12:00:00.000Z","pumpTimestamp":"2026-07-20T12:00:00.000Z","name":"Rice","description":"Lunch","externalId":"x1","brand":"Acme",
                 "carbs":60,"protein":20,"fat":5,"servingQuantity":150,"servingUnit":"g","numberOfServings":1}
                """),
            [PenBoluses] = Page("injectionBoluses", """{"guid":"i1","pumpTimestamp":"2026-07-20T12:30:00.000Z","insulinDelivered":5,"name":"Admelog®"}"""),
            [PenBasals] = Page("injectionBasals", """{"guid":"i2","pumpTimestamp":"2026-07-20T22:00:00.000Z","insulinDelivered":18,"name":"Tresiba®U100"}"""),
            [LoggedInsulin] = Page("insulinEvents",
                """{"guid":"l1","display_time":"2026-07-20T13:00:00.000Z","event_time":"2026-07-20T19:00:00.000Z","insulin":3,"insulin_type":"fast_acting"}""",
                """{"guid":"l2","display_time":"2026-07-20T21:00:00.000Z","event_time":"2026-07-20T19:00:00.000Z","insulin":12,"insulin_type":"long_acting"}"""),
            ["/api/v2/pumps/extended_boluses"] = Page("extendedBoluses",
                """{"guid":"x1","pumpTimestamp":"2026-07-20T18:00:00.000Z","insulinDelivered":5,"initialDelivery":2,"extendedDelivery":3,"extendedBolusDuration":90}"""),
            ["/api/v2/cgm/carbs_events"] = Page("carbsEvents",
                """{"guid":"c1","displayTime":"2026-07-20T16:00:00.000Z","eventTime":"2026-07-20T19:00:00.000Z","carbs":15}"""),
            ["/api/v2/notes"] = Page("notes", """{"guid":"n1","timestamp":"2026-07-20T09:00:00.000Z","value":"Felt low"}"""),
            ["/api/v2/exercises"] = Page("exercises", """{"guid":"e1","timestamp":"2026-07-20T17:00:00.000Z","name":"Run","duration":1800,"intensity":70}"""),
            ["/api/v2/cgm/exercise_events"] = Page("exerciseEvents", """{"guid":"e2","display_time":"2026-07-20T18:30:00.000Z","duration":45,"intensity":"light"}"""),
            ["/api/v2/weights"] = Page("weights", """{"guid":"w1","timestamp":"2026-07-20T06:00:00.000Z","value":86700}"""),
            ["/api/v2/validic/weights"] = Page("weights", """{"guid":"w2","timestamp":"2026-07-20T06:10:00.000Z","weight":68.5}"""),
            ["/api/v2/validic/routines"] = Page("routines", """{"guid":"s1","timestamp":"2026-07-20T00:00:00.000Z","steps":6717.716}"""),
            ["/api/v2/validic/biometric_measurements"] = Page("biometricMeasurements", """{"guid":"h1","timestamp":"2026-07-20T06:20:00.000Z","restingHeartrate":58.4}"""),
            ["/api/v2/pumps/events"] = Page("events", """{"guid":"p1","pumpTimestamp":"2026-07-20T14:00:00.000Z","type":"reservoir_change"}"""),
            ["/api/v2/pumps/alarms"] = Page("alarms",
                """{"guid":"a1","pump_timestamp":"2026-07-20T13:30:00.000Z","value":"raw_occlusion","alarm_severity":"hazard","alarm_type":"pump"}"""),
            [Graph] = $$$"""{"series":{"pumpOp5AutomaticMode":[{"x":{{{X("08:00")}}},"duration":1800}]}}""",
        },
    };

    [Theory]
    [MemberData(nameof(Zones), MemberType = typeof(GlookoAccount))]
    public async Task The_insulin_is_stored_in_units_at_its_instant(string zone, int offset)
    {
        var account = Account(zone);

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Of<Bolus>().Select(b => (b.Timestamp, b.Insulin, b.BolusType, b.Duration, b.Automatic)).Should().BeEquivalentTo(new[]
        {
            (Utc("08:00", offset), 4.0, (BolusType?)BolusType.Normal, (double?)null, false),
            (Utc("12:30", offset), 5.0, BolusType.Normal, null, false),
            (Utc("13:00", offset), 3.0, BolusType.Normal, null, false),
            (Utc("18:00", offset), 5.0, BolusType.Dual, 90, false),
        });
        account.Of<BasalInjection>().Select(b => (b.Timestamp, b.Units)).Should().BeEquivalentTo(new[]
        {
            (Utc("22:00", offset), 18.0), (Utc("21:00", offset), 12.0),
        });
        account.Of<Bolus>().Single(b => b.Timestamp == Utc("12:30", offset)).InsulinContext.Should()
            .BeEquivalentTo(new { InsulinName = "Admelog (Insulin Lispro)", Dia = 4.0, Peak = 75 });
        account.Of<BasalInjection>().Single(b => b.Units == 18).InsulinContext.Should()
            .BeEquivalentTo(new { InsulinName = "Tresiba (Insulin Degludec)", Dia = 42.0, Peak = 660 });
        account.Of<TempBasal>().Select(b => (b.StartTimestamp, b.EndTimestamp, b.Rate, b.ScheduledRate, b.Origin)).Should().BeEquivalentTo(new[]
        {
            (Utc("00:00", offset), (DateTime?)Utc("01:00", offset), (double?)0.85, (double?)null, TempBasalOrigin.Scheduled),
            (Utc("01:00", offset), Utc("01:30", offset), 1.2, null, TempBasalOrigin.Manual),
            (Utc("02:00", offset), Utc("02:30", offset), 0, null, TempBasalOrigin.Suspended),
            (Utc("23:00", offset), null, 0, null, TempBasalOrigin.Suspended),
        });
        account.Of<StateSpan>().Select(s => (s.State, s.StartTimestamp, s.EndTimestamp)).Should().BeEquivalentTo(new[]
        {
            ("Suspended", Utc("02:00", offset), (DateTime?)Utc("02:30", offset)),
            ("Suspended", Utc("23:00", offset), null),
            ("Automatic", Utc("08:00", offset), Utc("08:30", offset)),
        });
    }

    [Theory]
    [MemberData(nameof(Zones), MemberType = typeof(GlookoAccount))]
    public async Task The_glucose_and_carbs_are_stored_in_their_unit_at_their_instant(string zone, int offset)
    {
        var account = Account(zone);

        await account.SyncAsync();

        account.Of<SensorGlucose>().Select(g => (g.Timestamp, g.Mgdl, g.Direction)).Should().Equal(
            (Utc("08:00", offset), 120, GlucoseDirection.FortyFiveUp));
        account.Of<BGCheck>().Select(g => (g.Timestamp, g.Mgdl)).Should().Equal((Utc("07:00", offset), 110));
        account.Of<CarbIntake>().Select(c => (c.Timestamp, c.Carbs)).Should().BeEquivalentTo(new[]
        {
            (Utc("08:00", offset), 45.0), (Utc("12:00", offset), 60.0), (Utc("16:00", offset), 15.0),
        });
        var food = account.Of<ConnectorFoodEntryImport>().Should().ContainSingle().Which;
        food.ConsumedAt.UtcDateTime.Should().Be(Utc("12:00", offset));
        (food.Carbs, food.Protein, food.Fat, food.Servings).Should().Be((60m, 20m, 5m, 1m));
        food.Food.Should().BeEquivalentTo(new
        {
            ExternalId = "x1",
            Name = "Rice",
            BrandName = "Acme",
            Carbs = 60m,
            Protein = 20m,
            Fat = 5m,
            Portion = 150m,
            Unit = "g",
        });
        (food.ExternalFoodId, food.MealName).Should().Be(("x1", "Lunch"));
    }

    [Theory]
    [InlineData("2", 2, "2 x 150 g", 30, 10, 2.5)]
    [InlineData("0.5", 0.5, "0.5 x 150 g", 120, 40, 10)]
    [InlineData("0", 1, "150 g", 60, 20, 5)]
    [InlineData("null", 1, "150 g", 60, 20, 5)]
    public async Task The_portions_of_a_food_are_its_servings_and_not_their_grams(
        string sent, double portions, string description, double carbs, double protein, double fat)
    {
        var account = Account("Australia/Brisbane");
        account.Answers["/api/v2/foods"] = account.Answers["/api/v2/foods"]
            .Replace("\"numberOfServings\":1", $"\"numberOfServings\":{sent}");

        await account.SyncAsync();

        var food = account.Of<ConnectorFoodEntryImport>().Should().ContainSingle().Which;
        food.Servings.Should().Be((decimal)portions);
        food.ServingDescription.Should().Be(description);
        food.Carbs.Should().Be(60);
        food.Food.Should().BeEquivalentTo(new
        {
            Portion = 150m,
            Carbs = carbs.ToDecimal(),
            Protein = protein.ToDecimal(),
            Fat = fat.ToDecimal(),
            IsLoggedSize = true,
        });
        account.Of<CarbIntake>().Should().Contain(c => c.Carbs == 60);
    }

    [Fact]
    public async Task A_serving_of_0_is_an_unknown_size()
    {
        var account = Account("Australia/Brisbane");
        account.Answers["/api/v2/foods"] = account.Answers["/api/v2/foods"].Replace("\"servingQuantity\":150", "\"servingQuantity\":0");

        await account.SyncAsync();

        var food = account.Of<ConnectorFoodEntryImport>().Should().ContainSingle().Which;
        food.Food!.Portion.Should().Be(1);
        food.ServingDescription.Should().Be("g");
    }

    [Theory]
    [MemberData(nameof(Zones), MemberType = typeof(GlookoAccount))]
    public async Task The_logged_events_and_health_data_are_stored_in_their_unit_at_their_instant(string zone, int offset)
    {
        var account = Account(zone);

        await account.SyncAsync();

        account.Of<Note>().Select(n => (n.Timestamp, n.Text)).Should().Equal((Utc("09:00", offset), "Felt low"));
        account.Of<Activity>().Select(a => (a.Mills, a.Name, a.Duration)).Should().BeEquivalentTo(new[]
        {
            (Utc("17:00", offset).ToMills(), (string?)"Run", (double?)30), (Utc("18:30", offset).ToMills(), null, 45),
        });
        account.Of<BodyWeight>().Select(w => (w.Mills, w.WeightKg)).Should().BeEquivalentTo(new[]
        {
            (Utc("06:00", offset).ToMills(), 86.7m), (Utc("06:10", offset).ToMills(), 68.5m),
        });
        account.Of<StepCount>().Select(s => (s.Timestamp, s.Metric)).Should().Equal((Utc("00:00", offset), 6718));
        account.Of<HeartRate>().Select(h => (h.Timestamp, h.Bpm)).Should().Equal((Utc("06:20", offset), 58));
        account.Of<DeviceEvent>().Select(e => (e.Timestamp, e.EventType)).Should().Equal(
            (Utc("14:00", offset), DeviceEventType.ReservoirChange));
        account.Of<SystemEvent>().Select(e => (e.Mills, e.EventType, e.Code)).Should().Equal(
            (Utc("13:30", offset).ToMills(), SystemEventType.Hazard, "raw_occlusion"));
    }

    /// <summary>
    /// A cursor that passes a dose the store did not take loses it, and insulin on board is too low. The run asks for
    /// the refused type alone, so the types that are off do not hide the refusal.
    /// </summary>
    [Theory]
    [InlineData(Boluses, typeof(Bolus), SyncDataType.Boluses)]
    [InlineData(Boluses, typeof(CarbIntake), SyncDataType.CarbIntake)]
    [InlineData(TemporaryBasals, typeof(TempBasal), SyncDataType.TempBasals)]
    [InlineData(SuspendBasals, typeof(StateSpan), SyncDataType.StateSpans)]
    [InlineData(Foods, typeof(ConnectorFoodEntryImport), SyncDataType.Food)]
    [InlineData(PenBoluses, typeof(Bolus), SyncDataType.Boluses)]
    [InlineData(PenBasals, typeof(BasalInjection), SyncDataType.BasalInjections)]
    [InlineData(LoggedInsulin, typeof(Bolus), SyncDataType.Boluses)]
    [InlineData(LoggedInsulin, typeof(BasalInjection), SyncDataType.BasalInjections)]
    [InlineData(ExtendedBoluses, typeof(Bolus), SyncDataType.Boluses)]
    [InlineData(CarbsEvents, typeof(CarbIntake), SyncDataType.CarbIntake)]
    [InlineData(Notes, typeof(Note), SyncDataType.Notes)]
    [InlineData(Exercises, typeof(Activity), SyncDataType.Activity)]
    [InlineData(ExerciseEvents, typeof(Activity), SyncDataType.Activity)]
    public async Task A_record_the_store_refuses_is_read_again_and_stored_by_the_next_run(string feed, Type refused, SyncDataType type)
    {
        var account = Account("Australia/Brisbane");
        foreach (var other in account.Answers.Keys.Where(path => path != feed).ToList())
            account.Answers.Remove(other);
        account.Refuses = records => records[0].GetType() == refused;

        (await account.SyncAsync(type)).Success.Should().BeFalse();
        account.Published.Should().NotContain(p => p.Record.GetType() == refused);

        account.Refuses = _ => false;
        (await account.SyncAsync(type)).Success.Should().BeTrue();

        account.Published.Should().Contain(p => p.Record.GetType() == refused);
    }

    /// <summary>Most runs find new records in one feed only.</summary>
    [Fact]
    public async Task A_feed_with_new_records_moves_its_cursor_when_the_other_feeds_have_none()
    {
        var account = Account("Australia/Brisbane");
        account.Answers[PumpSettings] = Page("settings", """
            {"guid":"s1","pump_guid":"pump-1","pump_timestamp":"2026-07-20T05:00:00.000Z",
             "basal_settings":[{"is_current":true,"profile_name":"Weekday","segments":[{"start":0,"end":86400,"rate":0.8}]}]}
            """);
        account.Answers.Remove(Graph);
        var all = account.Answers.ToList();

        foreach (var (feed, page) in all)
        {
            account.Answers.Clear();
            account.Answers[feed] = page;
            (await account.SyncAsync()).Success.Should().BeTrue();
        }

        account.State.Vendor.Keys.Select(key => key.Split('#')[0]).Should().Contain(all.Select(answer => answer.Key));
    }

    /// <summary>The bolus has carbs too, and nobody asked for them.</summary>
    [Fact]
    public async Task Records_of_a_type_that_is_off_keep_no_cursor_back()
    {
        var account = Account("Australia/Brisbane");

        (await account.SyncAsync(SyncDataType.Boluses)).Success.Should().BeTrue();

        account.State.Vendor.Should().ContainKey(GlookoConstants.Ssv2CursorKey(Boluses, SyncDataType.Boluses))
            .And.NotContainKey(GlookoConstants.Ssv2CursorKey(Boluses, SyncDataType.CarbIntake), "the carbs are read when their type is on");
        account.Of<CarbIntake>().Should().BeEmpty();
    }

    /// <summary>The catalog holds the entries by then, and a match that is not made can be made later.</summary>
    [Theory]
    [InlineData(ConnectorFoodEntryStatus.Matched, false, false, 0)]
    [InlineData(ConnectorFoodEntryStatus.Pending, false, false, 1)]
    [InlineData(ConnectorFoodEntryStatus.Pending, true, false, 0)]
    [InlineData(ConnectorFoodEntryStatus.Pending, false, true, 1)]
    public async Task Foods_the_catalog_took_are_not_read_again_whatever_their_match_does(
        ConnectorFoodEntryStatus status, bool lookupFails, bool linkFails, int links)
    {
        var account = Account("Australia/Brisbane");
        account.FoodStatus = status;
        account.CarbLookupFails = lookupFails;
        if (linkFails)
            account.Linker.Setup(LinkOfAnyFood).ThrowsAsync(new TimeoutException());

        // A run that writes carbs reads the stored ones too, and fails without them, so a failed lookup is tried with food alone.
        var result = lookupFails ? await account.SyncAsync(SyncDataType.Food) : await account.SyncAsync();

        result.Success.Should().BeTrue();

        account.State.Vendor.Should().ContainKey(GlookoConstants.Ssv2CursorKey(Foods, SyncDataType.Food));
        account.Linker.Verify(LinkOfAnyFood, Times.Exactly(links));
    }

    private static readonly Expression<Func<IMealMatchLinker, Task<AcceptMatchOutcome>>> LinkOfAnyFood = linker =>
        linker.LinkAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<decimal>(), It.IsAny<int>(), It.IsAny<CancellationToken>());

    public static TheoryData<string, SyncDataType[]> FeedTypes => new()
    {
        { Egvs, [SyncDataType.Glucose] },
        { Boluses, [SyncDataType.Boluses, SyncDataType.CarbIntake] },
        { ScheduledBasals, [SyncDataType.TempBasals] },
        { TemporaryBasals, [SyncDataType.TempBasals] },
        { SuspendBasals, [SyncDataType.StateSpans, SyncDataType.TempBasals] },
        { "/api/v2/readings", [SyncDataType.ManualBG] },
        { Foods, [SyncDataType.CarbIntake, SyncDataType.Food] },
        { PenBoluses, [SyncDataType.Boluses] },
        { PenBasals, [SyncDataType.BasalInjections] },
        { LoggedInsulin, [SyncDataType.Boluses, SyncDataType.BasalInjections] },
        { ExtendedBoluses, [SyncDataType.Boluses] },
        { CarbsEvents, [SyncDataType.CarbIntake] },
        { Notes, [SyncDataType.Notes] },
        { Exercises, [SyncDataType.Activity] },
        { ExerciseEvents, [SyncDataType.Activity] },
        { "/api/v2/weights", [SyncDataType.Activity] },
        { "/api/v2/validic/weights", [SyncDataType.Activity] },
        { "/api/v2/validic/routines", [SyncDataType.Activity] },
        { "/api/v2/validic/biometric_measurements", [SyncDataType.Activity] },
        { "/api/v2/pumps/events", [SyncDataType.DeviceEvents] },
        { Alarms, [SyncDataType.DeviceEvents] },
        { Pumps, [SyncDataType.DeviceEvents] },
        { "/api/v2/cgm_devices", [SyncDataType.DeviceEvents] },
        { PumpSettings, [SyncDataType.Profiles] },
    };

    [Theory]
    [MemberData(nameof(FeedTypes))]
    public async Task A_feed_that_fails_fails_the_run_of_each_type_it_carries(string feed, SyncDataType[] types)
    {
        foreach (var type in types)
        {
            var account = Account("Australia/Brisbane");
            account.Fails[feed] = HttpStatusCode.InternalServerError;

            var result = await account.SyncAsync(type);

            result.Success.Should().BeFalse();
            result.Errors.Should().Equal($"Failed to fetch {type}");
        }
    }

    [Theory]
    [InlineData(Graph, typeof(StateSpan), SyncDataType.StateSpans)]
    [InlineData(Alarms, typeof(SystemEvent), SyncDataType.DeviceEvents)]
    public async Task Pump_modes_or_alarms_the_store_refuses_fail_the_run_under_their_type(string feed, Type refused, SyncDataType type)
    {
        var account = Account("Australia/Brisbane");
        foreach (var other in account.Answers.Keys.Where(path => path != feed).ToList())
            account.Answers.Remove(other);
        account.Refuses = records => records[0].GetType() == refused;

        var result = await account.SyncAsync(type);

        result.Success.Should().BeFalse();
        result.Errors.Should().Equal($"{type} publish failed");
        result.ItemsSynced[type].Should().Be(0);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_pump_mode_read_that_fails_costs_no_dose(HttpStatusCode status)
    {
        var account = Account("Australia/Brisbane");
        account.Fails[Graph] = status;

        await account.SyncAsync();

        account.Of<Bolus>().Select(b => b.Timestamp).Should().Contain([Utc("12:30", 600), Utc("13:00", 600), Utc("18:00", 600)]);
        account.Of<BasalInjection>().Select(b => b.Timestamp).Should().Contain([Utc("22:00", 600), Utc("21:00", 600)]);
    }

    /// <summary>Some feeds name the mark in camel case and some in snake case. The models of the basal feeds do not read it.</summary>
    [Fact]
    public async Task A_record_Glooko_marks_as_deleted_is_not_stored()
    {
        var account = Account("Australia/Brisbane");
        account.Answers[PumpSettings] = Page("settings", """
            {"guid":"s1","pump_guid":"pump-1","pump_timestamp":"2026-07-20T05:00:00.000Z",
             "basal_settings":[{"is_current":true,"profile_name":"Old","segments":[{"start":0,"end":86400,"rate":0.8}]}]}
            """);
        foreach (var unmarked in new[] { ScheduledBasals, TemporaryBasals, SuspendBasals, Graph })
            account.Answers.Remove(unmarked);
        (await account.SyncAsync()).Success.Should().BeTrue();
        account.Published.Should().NotBeEmpty();
        account.Published.Clear();
        account.State.Vendor.Clear();

        string[] snakeCase = [LoggedInsulin, ExerciseEvents, Alarms, PumpSettings];
        foreach (var (feed, page) in account.Answers.ToList())
        {
            var marked = JsonNode.Parse(page)!.AsObject();
            foreach (var record in marked.Select(property => property.Value).OfType<JsonArray>().Single())
                record![snakeCase.Contains(feed) ? "soft_deleted" : "softDeleted"] = true;
            account.Answers[feed] = marked.ToJsonString();
        }

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Published.Select(p => p.Record).Should().BeEmpty();
    }

    /// <summary>The store knows a record by its id, so another id for the same entry is a second row.</summary>
    [Fact]
    public async Task An_entry_whose_time_a_person_corrects_at_Glooko_keeps_its_id()
    {
        var account = Account("Australia/Brisbane");
        foreach (var withoutGuid in new[] { Boluses, ScheduledBasals, TemporaryBasals, SuspendBasals, Graph })
            account.Answers.Remove(withoutGuid);
        await account.SyncAsync();
        var before = Ids();

        account.Published.Clear();
        account.State.Vendor.Clear();
        foreach (var (feed, page) in account.Answers.ToList())
            account.Answers[feed] = page.Replace("2026-07-20T", "2026-07-19T");
        await account.SyncAsync();

        before.Should().HaveCountGreaterThanOrEqualTo(account.Answers.Count);
        before.Should().NotContain(record => record.Id == null);
        Ids().Should().BeEquivalentTo(before);

        List<(string Type, string? Id)> Ids() => [.. account.Published.Select(p => (p.Record.GetType().Name, p.Record switch
        {
            SystemEvent alarm => alarm.OriginalId,
            ConnectorFoodEntryImport food => food.ExternalEntryId,
            Activity activity => activity.Id,
            BodyWeight weight => weight.Id,
            StepCount steps => steps.Id,
            HeartRate rate => rate.Id,
            IV4Record record => record.LegacyId,
            _ => null,
        }))];
    }

    [Fact]
    public async Task An_entry_with_only_an_event_time_is_stored_at_it()
    {
        var account = Account("Australia/Brisbane");
        account.Answers.Clear();
        account.Answers[LoggedInsulin] = Page("insulinEvents", """{"guid":"l1","event_time":"2026-07-20T13:00:00.000Z","insulin":3,"insulin_type":"fast_acting"}""");
        account.Answers[CarbsEvents] = Page("carbsEvents", """{"guid":"c1","eventTime":"2026-07-20T16:00:00.000Z","carbs":15}""");
        account.Answers[ExerciseEvents] = Page("exerciseEvents", """{"guid":"e1","event_time":"2026-07-20T18:30:00.000Z","duration":45}""");

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Of<Bolus>().Select(b => b.Timestamp).Should().Equal(Utc("13:00", 600));
        account.Of<CarbIntake>().Select(c => c.Timestamp).Should().Equal(Utc("16:00", 600));
        account.Of<Activity>().Select(a => a.Mills).Should().Equal(Utc("18:30", 600).ToMills());
    }

    [Fact]
    public async Task The_pump_that_uploads_is_the_current_one()
    {
        var account = Account("Australia/Brisbane");
        account.Answers[Pumps] = Page("pumps",
            """{"guid":"p-old","brand":"Tandem","model":"Older pump","activelyUploaded":false}""",
            """{"guid":"p-new","brand":"Tandem","model":"Newer pump","activelyUploaded":true}""");

        await account.SyncAsync(SyncDataType.DeviceEvents);

        account.Of<PatientDevice>().Select(d => (d.Model, d.IsCurrent)).Should()
            .BeEquivalentTo([("Older pump", false), ("Newer pump", true)]);
    }

    /// <summary>A program with no name is known by its id.</summary>
    [Theory]
    [InlineData("profile_name")]
    [InlineData("profile_id")]
    public async Task Each_insulin_program_keeps_its_own_carb_ratio(string name)
    {
        var account = Account("Australia/Brisbane");
        account.Answers[PumpSettings] = Page("settings", $$$"""
            {"guid":"s1","pump_guid":"pump-1","pump_timestamp":"2026-07-20T05:00:00.000Z",
             "basal_settings":[{"is_current":true,"{{{name}}}":"Weekday","segments":[{"start":0,"end":86400,"rate":0.8}]},
                               {"{{{name}}}":"Sport","segments":[{"start":0,"end":86400,"rate":0.5}]}],
             "bolus_settings":[{"current":true,"{{{name}}}":"Weekday","insulin_to_carb_ratio_segments":[{"start":0,"end":86400,"insulin_to_carbs_ratio":10}]},
                               {"{{{name}}}":"Sport","insulin_to_carb_ratio_segments":[{"start":0,"end":86400,"insulin_to_carbs_ratio":20}]}]}
            """);

        await account.SyncAsync(SyncDataType.Profiles);

        account.Of<Profile>().Should().ContainSingle().Which.Store
            .Select(program => (program.Key, program.Value.CarbRatio.Single().Value)).Should()
            .BeEquivalentTo([("Weekday", 10.0), ("Sport", 20.0)]);
    }

    /// <summary>These feeds have no count of their own, so only the failure shows that their records are missing.</summary>
    [Theory]
    [InlineData("/api/v2/weights", typeof(BodyWeight), "Activity")]
    [InlineData("/api/v2/validic/routines", typeof(StepCount), "Activity")]
    [InlineData("/api/v2/validic/biometric_measurements", typeof(HeartRate), "Activity")]
    [InlineData("/api/v2/cgm_devices", typeof(PatientDevice), "DeviceEvents")]
    public async Task An_uncounted_record_the_store_refuses_fails_the_run_and_one_it_takes_is_not_counted(
        string feed, Type refused, string type)
    {
        var account = Account("Australia/Brisbane");
        account.Answers["/api/v2/cgm_devices"] = Page("cgmDevices", """{"guid":"d1","brand":"Dexcom","model":"G7"}""");
        foreach (var other in account.Answers.Keys.Where(path => path != feed).ToList())
            account.Answers.Remove(other);
        account.Refuses = records => records[0].GetType() == refused;

        var result = await account.SyncAsync();

        result.Success.Should().BeFalse();
        result.Errors.Should().Equal($"{type} publish failed");
        result.Reason.Should().Be(ConnectorSyncReason.PublishFailed);
        account.State.Vendor.Keys.Should().NotContain(key => key.Split('#')[0] == feed);

        account.Refuses = _ => false;
        result = await account.SyncAsync();

        result.Success.Should().BeTrue();
        result.ItemsSynced.Values.Should().OnlyContain(count => count == 0);
        account.Published.Should().ContainSingle(p => p.Record.GetType() == refused);
    }

    [Fact]
    public async Task An_open_ended_request_reads_on_from_the_stored_record_with_no_date_floor()
    {
        var account = Account("Australia/Brisbane");
        await account.SyncAsync();
        var first = account.Requests.Count;

        await account.SyncAsync();

        account.Asked(PenBoluses, "lastUpdatedAt", first).Should().Equal("2026-07-21T04:00:00.000Z");
        account.Asked(PenBoluses, "lastGuid", first).Should().Equal("last");
        account.Asked(PenBoluses, "startDate", first).Should().Equal([null], "late pump data is older than the newest reading");
        account.Asked(PenBoluses, "limit", first).Should().Equal("500");
        account.Asked(PenBoluses, "sendSoftDeleted", first).Should().Equal("true");
        account.Asked(PenBoluses, "allDevicesFlag", first).Should().Equal("true");
    }

    [Fact]
    public async Task A_reset_reads_its_range_again_and_not_on_from_the_stored_record()
    {
        var account = Account("Australia/Brisbane");
        await account.SyncAsync();
        var first = account.Requests.Count;
        var from = new DateTime(2024, 7, 1, 0, 0, 0, DateTimeKind.Utc);
        var stored = JsonSerializer.SerializeToNode(new GlookoSsv2Cursor("2026-07-01T00:00:00.000Z", "stored"))!;
        account.State.Vendor[GlookoConstants.Ssv2CursorKey(PenBoluses, SyncDataType.Boluses)] = stored;

        await account.SyncAsync(new SyncRequest { From = from, To = Now });

        account.Asked(PenBoluses, "lastUpdatedAt", first).Should().Equal("1970-01-01T00:00:00.000Z");
        account.Asked(PenBoluses, "startDate", first).Should().Equal("2024-06-30T10:00:00.000Z");
        account.Asked(Graph, "startDate", first).Min().Should().Be("2024-06-30T10:00:00.000Z");
        account.State.Vendor[GlookoConstants.Ssv2CursorKey(PenBoluses, SyncDataType.Boluses)].ToJsonString().Should().Be(
            stored.ToJsonString(), "Glooko may hold an update between that record and the start of the range");
    }

    /// <summary>
    /// The profile zone is new, so stored rows may be at another hour. A reader would find the doses of the feed
    /// that did not answer on another clock than the others.
    /// </summary>
    [Theory]
    [InlineData(ScheduledBasals, SyncDataType.TempBasals)]
    [InlineData(TemporaryBasals, SyncDataType.TempBasals)]
    [InlineData(SuspendBasals, null)]
    [InlineData(Boluses, SyncDataType.Boluses)]
    [InlineData(PenBoluses, null)]
    [InlineData(PenBoluses, SyncDataType.Boluses)]
    [InlineData(PenBasals, null)]
    [InlineData(PenBasals, SyncDataType.BasalInjections)]
    [InlineData(LoggedInsulin, null)]
    [InlineData(LoggedInsulin, SyncDataType.Boluses)]
    [InlineData(LoggedInsulin, SyncDataType.BasalInjections)]
    public async Task While_a_zone_is_new_an_insulin_feed_that_fails_holds_the_insulin_after_it(string feed, SyncDataType? only)
    {
        var account = InAProfileZone();
        account.Fails[feed] = HttpStatusCode.InternalServerError;

        var result = await account.SyncAsync(only is { } type ? [type] : []);

        result.Reason.Should().Be(ConnectorSyncReason.GlookoInsulinHeld);
        account.Of<Bolus>().Should().NotContain(b => b.BolusType == BolusType.Dual, "the extended boluses are stored last");
        account.Moved.OfType<BasalInjection>().Should().NotContain(
            b => b.Timestamp == Utc("21:00", 600), "the logged doses come after the feed that failed, or are of it");
        if (only is SyncDataType.TempBasals)
            account.Of<TempBasal>().Should().BeEmpty();
    }

    /// <summary>A history made from the account profile an hour ago is as new to the stored rows as a new profile zone.</summary>
    [Fact]
    public async Task While_a_zone_history_is_new_an_insulin_feed_that_fails_holds_the_insulin()
    {
        var account = Account("Australia/Brisbane");
        account.History[0].CreatedAt = Now.AddHours(-1);
        account.State.Vendor[ConnectorVendorStateKeys.ProfileZones] =
            JsonSerializer.SerializeToNode(new[] { new ConnectorProfileZone("America/New_York", Now.AddDays(-90)) })!;
        account.Fails[SuspendBasals] = HttpStatusCode.InternalServerError;

        var result = await account.SyncAsync();

        result.Reason.Should().Be(ConnectorSyncReason.GlookoInsulinHeld);
        account.Of<Bolus>().Should().BeEmpty();
    }

    /// <summary>The first sign-in ends at the pen basals, after the pass has held its insulin back.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Insulin_held_back_before_a_new_sign_in_is_stored_after_it(bool storeRefuses)
    {
        var account = InAProfileZone();
        account.Fails[PenBasals] = HttpStatusCode.Forbidden;
        if (storeRefuses)
            account.Refuses = records => account.Fails.Count > 0 && records[0] is TempBasal;
        else
            account.Fails[SuspendBasals] = HttpStatusCode.InternalServerError;
        account.AfterForbidden = account.Fails.Clear;

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Of<Bolus>().Select(b => b.Timestamp).Should()
            .Contain([Utc("08:00", 600), Utc("12:30", 600), Utc("13:00", 600), Utc("18:00", 600)]);
    }

    /// <summary>The cursor route reads 48 hours again, so the older rows are at the hour they had.</summary>
    [Fact]
    public async Task A_new_zone_the_cursor_route_has_read_is_still_new_to_the_windowed_route()
    {
        var account = InAProfileZone();
        (await account.SyncAsync()).Success.Should().BeTrue();
        account.Moved.Clear();

        account.Config.UseSsv2Sync = false;
        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Moved.OfType<Bolus>().Should().NotBeEmpty();
    }

    [Fact]
    public async Task While_a_zone_is_new_the_stored_pen_and_logged_doses_are_moved_to_it()
    {
        var account = InAProfileZone();

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Moved.OfType<BasalInjection>().Select(b => b.Timestamp).Distinct().Should()
            .BeEquivalentTo([Utc("22:00", 600), Utc("21:00", 600)]);
        account.Moved.OfType<Bolus>().Select(b => b.Timestamp).Should()
            .Contain([Utc("12:30", 600), Utc("13:00", 600)]);
    }

    private static GlookoAccount InAProfileZone()
    {
        var account = Account("Australia/Brisbane");
        account.History.Clear();
        account.ProfileZone = "Australia/Brisbane";
        return account;
    }

    /// <summary>The reading of 08:00 on 20 July is 32 hours old, and the other is new.</summary>
    [Theory]
    [InlineData(true, WriteOrigin.Backfill)]
    [InlineData(false, WriteOrigin.Live)]
    public async Task Only_a_run_that_may_move_readings_writes_the_older_ones_as_a_backfill(bool newZone, WriteOrigin older)
    {
        var account = newZone ? InAProfileZone() : Account("Australia/Brisbane");
        account.Answers[Egvs] = Page("egvs",
            """{"guid":"new","displayTime":"2026-07-21T15:00:00.000Z","glucoseValue":12000}""",
            """{"guid":"old","displayTime":"2026-07-20T08:00:00.000Z","glucoseValue":12000}""");

        await account.SyncAsync(SyncDataType.Glucose);

        account.Published.Select(p => (((SensorGlucose)p.Record).SyncIdentifier, p.Origin)).Should().BeEquivalentTo(
            [("glooko_egv_new", (WriteOrigin?)WriteOrigin.Live), ("glooko_egv_old", older)]);
    }

    [Fact]
    public async Task A_reading_that_arrives_late_after_the_zone_is_read_is_written_live()
    {
        var account = InAProfileZone();
        var late = account.Answers[Egvs];
        account.Answers.Remove(Egvs);
        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Answers[Egvs] = late;
        await account.SyncAsync(SyncDataType.Glucose);

        account.Published.Where(p => p.Record is SensorGlucose).Select(p => p.Origin).Should().Equal(WriteOrigin.Live);
    }

    [Theory]
    [InlineData("old", "new")]
    [InlineData("new", "old")]
    public async Task A_run_that_stores_only_some_of_the_readings_reads_all_of_them_again(string refused, string stored)
    {
        var account = InAProfileZone();
        account.Answers[Egvs] = Page("egvs",
            """{"guid":"new","displayTime":"2026-07-21T15:00:00.000Z","glucoseValue":12000}""",
            """{"guid":"old","displayTime":"2026-07-20T08:00:00.000Z","glucoseValue":12000}""");
        account.Refuses = records => records.OfType<SensorGlucose>().Any(g => g.LegacyId!.EndsWith(refused));

        (await account.SyncAsync(SyncDataType.Glucose)).Success.Should().BeFalse();

        account.Of<SensorGlucose>().Should().ContainSingle().Which.LegacyId.Should().EndWith(stored);
        account.State.Vendor.Should().NotContainKey(Egvs);
    }
}
