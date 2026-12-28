using System.Net;
using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Xunit;
using static Nocturne.Connectors.Glooko.Tests.Services.GlookoAccount;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>What a V3 sync stores of an account: each amount in its unit, at the instant the local wall clock names.</summary>
public class GlookoV3AccountSyncTests
{
    private static readonly string Series = $$$"""
        {"series":{
          "cgmHigh":[{"x":{{{X("08:00")}}},"y":13.9,"value":25045}],
          "cgmNormal":[{"x":{{{X("08:05")}}},"y":6.7,"value":12072},{"x":{{{X("08:06")}}},"y":6.8,"value":12200,"calculated":true}],
          "cgmLow":[{"x":{{{X("08:10")}}},"y":3.1,"value":5586}],
          "bgHigh":[{"x":{{{X("07:00")}}},"y":13.9,"value":25045,"type":"meter"}],
          "bgNormal":[{"x":{{{X("07:10")}}},"y":6.7,"value":12072},{"x":{{{X("07:15")}}},"y":0,"value":0}],
          "bgLow":[{"x":{{{X("07:20")}}},"y":3.0,"value":5405}],
          "deliveredBolus":[{"x":{{{X("08:00")}}},"y":6.5,"data":{"programmedUnits":6.5,"deliveredUnits":6.5,"carbsInput":45}}],
          "automaticBolus":[{"x":{{{X("09:00")}}},"y":0.35,"data":{"programmedUnits":0.35,"deliveredUnits":0.35}}],
          "injectionBolus":[{"x":{{{X("10:00")}}},"y":4,"data":{"deliveredUnits":4}}],
          "gkInsulinBasal":[{"x":{{{X("22:00")}}},"y":18,"value":18,"label":"Tresiba®U100"}],
          "gkInsulinBolus":[{"x":{{{X("12:30")}}},"y":5,"value":5,"name":"Admelog®"}],
          "carbAll":[{"x":{{{X("12:00")}}},"y":50,"yOrig":60}],
          "scheduledBasal":[{"x":{{{X("00:00")}}},"y":0.85,"duration":3600},{"x":{{{X("00:30")}}},"y":0.85,"duration":3600,"interpolated":true}],
          "temporaryBasal":[{"x":{{{X("01:00")}}},"y":1.2,"duration":1800}],
          "suspendBasal":[{"x":{{{X("02:00")}}},"duration":1800}],
          "lgsPlgs":[{"x":{{{X("04:00")}}},"eventType":"LGS","duration":1200},{"x":{{{X("05:00")}}},"eventType":"PLGS","duration":1200},
                     {"x":{{{X("06:00")}}},"eventType":"SUSPEND","duration":1200}],
          "pumpAlarm":[{"x":{{{X("13:00")}}},"name":"Occlusion","alarmSeverity":"hazard"}],
          "reservoirChange":[{"x":{{{X("14:00")}}}}],
          "setSiteChange":[{"x":{{{X("14:10")}}}}],
          "cgmSensorChange":[{"x":{{{X("14:20")}}}}],
          "profileChange":[{"x":{{{X("18:00")}}},"label":"Profile change","profileName":"Weekend"},
                           {"x":{{{X("06:00")}}},"label":"Profile change","profileName":"Weekday"}]
        }}
        """;

    /// <summary>The lunch is in the carbAll series too, as Glooko draws it on the graph.</summary>
    private const string Meals = """
        {"histories":[
          {"type":"meals","guid":"m1","item":{"guid":"m1","timestamp":"2026-07-20T12:00:00.000Z","type":"lunch","carbs":60,
            "foods":[{"guid":"f1","name":"Rice","carbs":60,"protein":20,"fat":5,"servingQuantity":150,"servingUnit":"g","numberOfServings":1}]}},
          {"type":"meals","guid":"m2","softDeleted":true,"item":{"guid":"m2","timestamp":"2026-07-20T13:00:00.000Z","carbs":70,
            "foods":[{"guid":"f2","name":"Deleted","carbs":70}]}},
          {"type":"meals","guid":"m3","item":{"guid":"m3","softDeleted":true,"timestamp":"2026-07-20T14:00:00.000Z","carbs":80,
            "foods":[{"guid":"f3","name":"Deleted","carbs":80}]}}]}
        """;

    private static GlookoAccount Account(string zone) => new()
    {
        History = { From(zone, DateTime.MinValue) },
        Answers =
        {
            [Users] = """{"currentUser":{"meterUnits":"mmoll"},"currentPatient":{"meterUnits":"mmoll"}}""",
            [Graph] = Series,
            [Histories] = Meals,
        },
    };

    [Theory]
    [MemberData(nameof(Zones), MemberType = typeof(GlookoAccount))]
    public async Task The_insulin_is_stored_in_units_with_who_gave_it(string zone, int offset)
    {
        var account = Account(zone);

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Of<Bolus>().Select(b => (b.Timestamp, b.Insulin, b.BolusType, b.Automatic)).Should().BeEquivalentTo(new[]
        {
            (Utc("08:00", offset), 6.5, (BolusType?)BolusType.Normal, false),
            (Utc("09:00", offset), 0.35, BolusType.Normal, true),
            (Utc("10:00", offset), 4.0, BolusType.Normal, false),
            (Utc("12:30", offset), 5.0, BolusType.Normal, false),
        });
        account.Of<Bolus>().Single(b => b.Insulin == 5).InsulinContext.Should()
            .BeEquivalentTo(new { InsulinName = "Admelog (Insulin Lispro)", Dia = 4.0, Peak = 75 });

        var pen = account.Of<BasalInjection>().Should().ContainSingle().Which;
        (pen.Timestamp, pen.Units).Should().Be((Utc("22:00", offset), 18));
        pen.InsulinContext.Should().BeEquivalentTo(new { InsulinName = "Tresiba (Insulin Degludec)", Dia = 42.0, Peak = 660 });
    }

    [Theory]
    [MemberData(nameof(Zones), MemberType = typeof(GlookoAccount))]
    public async Task The_basals_run_for_their_seconds_at_the_delivered_rate_and_claim_no_programmed_one(string zone, int offset)
    {
        var account = Account(zone);

        await account.SyncAsync();

        account.Of<TempBasal>().Select(b => (b.StartTimestamp, b.EndTimestamp, b.Rate, b.Origin)).Should().BeEquivalentTo(new[]
        {
            (Utc("00:00", offset), (DateTime?)Utc("01:00", offset), (double?)0.85, TempBasalOrigin.Scheduled),
            (Utc("01:00", offset), Utc("01:30", offset), 1.2, TempBasalOrigin.Manual),
            (Utc("02:00", offset), Utc("02:30", offset), 0, TempBasalOrigin.Suspended),
            (Utc("04:00", offset), Utc("04:20", offset), 0, TempBasalOrigin.Algorithm),
            (Utc("05:00", offset), Utc("05:20", offset), 0, TempBasalOrigin.Algorithm),
            (Utc("06:00", offset), Utc("06:20", offset), 0, TempBasalOrigin.Suspended),
        });
        account.Of<TempBasal>().Should().OnlyContain(b => b.ScheduledRate == null);

        account.Of<StateSpan>().Select(s => (s.Category, s.State, s.StartTimestamp, s.EndTimestamp)).Should().BeEquivalentTo(new[]
        {
            (StateSpanCategory.PumpMode, "Suspended", Utc("02:00", offset), (DateTime?)Utc("02:30", offset)),
            (StateSpanCategory.PumpMode, "Limited", Utc("04:00", offset), Utc("04:20", offset)),
            (StateSpanCategory.PumpMode, "Limited", Utc("05:00", offset), Utc("05:20", offset)),
            (StateSpanCategory.PumpMode, "Suspended", Utc("06:00", offset), Utc("06:20", offset)),
        });
    }

    /// <summary>It is the last event of the pump. Glooko gives no length, so the end is not known.</summary>
    [Theory]
    [InlineData("suspendBasal", TempBasalOrigin.Suspended, "Suspended")]
    [InlineData("lgsPlgs", TempBasalOrigin.Algorithm, "Limited")]
    public async Task A_suspend_without_a_length_has_no_end(string series, TempBasalOrigin origin, string state)
    {
        var account = Account("Asia/Kolkata");
        account.Answers[Graph] = $$$"""{"series":{"{{{series}}}":[{"x":{{{X("23:00")}}}}]}}""";

        await account.SyncAsync();

        account.Of<TempBasal>().Select(b => (b.StartTimestamp, b.EndTimestamp, b.Rate, b.Origin)).Should().Equal(
            (Utc("23:00", 330), null, 0, origin));
        account.Of<StateSpan>().Select(s => (s.State, s.StartTimestamp, s.EndTimestamp)).Should().Equal(
            (state, Utc("23:00", 330), null));
    }

    [Theory]
    [MemberData(nameof(Zones), MemberType = typeof(GlookoAccount))]
    public async Task The_glucose_is_stored_in_mg_dL_without_drawn_or_empty_points(string zone, int offset)
    {
        var account = Account(zone);

        await account.SyncAsync();

        account.Of<SensorGlucose>().Select(g => (g.Timestamp, Math.Round(g.Mgdl))).Should().BeEquivalentTo(new[]
        {
            (Utc("08:00", offset), 250.0), (Utc("08:05", offset), 121.0), (Utc("08:10", offset), 56.0),
        });
        account.Of<SensorGlucose>().Should().OnlyContain(g => g.Direction == null, "the graph sends no trend");
        account.Of<BGCheck>().Select(g => (g.Timestamp, Math.Round(g.Mgdl))).Should().BeEquivalentTo(new[]
        {
            (Utc("07:00", offset), 250.0), (Utc("07:10", offset), 121.0), (Utc("07:20", offset), 54.0),
        });
    }

    [Theory]
    [MemberData(nameof(Zones), MemberType = typeof(GlookoAccount))]
    public async Task The_carbs_are_stored_once_and_not_for_a_deleted_meal(string zone, int offset)
    {
        var account = Account(zone);

        await account.SyncAsync();

        account.Of<CarbIntake>().Select(c => (c.Timestamp, c.Carbs)).Should().BeEquivalentTo(new[]
        {
            (Utc("08:00", offset), 45.0), (Utc("12:00", offset), 60.0),
        });
        var food = account.Of<ConnectorFoodEntryImport>().Should().ContainSingle().Which;
        food.ConsumedAt.UtcDateTime.Should().Be(Utc("12:00", offset));
        (food.Carbs, food.Protein, food.Fat, food.Servings).Should().Be((60m, 20m, 5m, 1m));
        food.Food.Should().BeEquivalentTo(new { Name = "Rice", Carbs = 60m, Protein = 20m, Fat = 5m, Portion = 150m, Unit = "g" });
    }

    /// <summary>V3 gives no catalogue id of a food, and V2 gives it by the guid of the food.</summary>
    [Fact]
    public async Task A_food_takes_its_catalogue_id_and_brand_from_V2_and_its_own_when_V2_has_none()
    {
        var account = Account("Australia/Brisbane");
        account.Answers[Histories] = """
            {"histories":[{"type":"meals","guid":"m1","item":{"guid":"m1","timestamp":"2026-07-20T12:00:00.000Z","carbs":90,
              "foods":[{"guid":"f1","name":"Rice","carbs":60,"brand":"Drawn","externalId":"drawn-1"},
                       {"guid":"f2","name":"Rice","carbs":30,"brand":"Own","externalId":"own-2"}]}}]}
            """;
        account.Answers[GlookoConstants.FoodsPath] = """{"foods":[{"guid":"f1","externalId":"nix-1","brand":"Acme"}]}""";

        await account.SyncAsync();

        account.Of<ConnectorFoodEntryImport>().Select(f => (f.Carbs, f.ExternalFoodId, f.Food!.BrandName)).Should()
            .BeEquivalentTo([(60m, "nix-1", "Acme"), (30m, "own-2", "Own")]);
        foreach (var bound in new[] { "startDate", "endDate" })
            account.Asked(GlookoConstants.FoodsPath, bound).Should().Equal(account.Asked(Graph, bound));
    }

    [Fact]
    public async Task The_serving_text_of_a_food_names_the_number_of_servings()
    {
        var account = Account("Australia/Brisbane");
        account.Answers[Histories] = Meals.Replace("\"numberOfServings\":1", "\"numberOfServings\":2");

        await account.SyncAsync();

        account.Of<ConnectorFoodEntryImport>().Should().ContainSingle().Which.ServingDescription.Should()
            .Contain("150 g").And.Contain("2", "there are two servings");
    }

    [Fact]
    public async Task A_V2_answer_with_no_list_of_foods_leaves_the_foods_of_the_meal()
    {
        var account = Account("Australia/Brisbane");
        account.Answers[GlookoConstants.FoodsPath] = """{"foods":null}""";

        await account.SyncAsync();

        account.Of<ConnectorFoodEntryImport>().Should().ContainSingle();
    }

    [Fact]
    public async Task With_no_meal_in_the_window_the_foods_of_V2_are_not_needed()
    {
        var account = Account("Australia/Brisbane");
        account.Answers[Histories] = """{"histories":[]}""";
        account.Fails[GlookoConstants.FoodsPath] = HttpStatusCode.InternalServerError;

        (await account.SyncAsync()).Success.Should().BeTrue();
    }

    /// <summary>The store knows a carb intake by its id, so another id for the same meal counts the meal twice.</summary>
    [Fact]
    public async Task A_meal_whose_carbs_a_person_corrects_at_Glooko_keeps_its_id()
    {
        var account = Account("Australia/Brisbane");
        await account.SyncAsync(SyncDataType.CarbIntake);
        account.Answers[Histories] = Meals.Replace("\"carbs\":60", "\"carbs\":35");
        await account.SyncAsync(SyncDataType.CarbIntake);

        var meal = account.Of<CarbIntake>().Where(c => c.Timestamp == Utc("12:00", 600)).ToList();
        meal.Select(c => c.Carbs).Should().Equal(60, 35);
        meal.Select(c => c.LegacyId).Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task Two_meter_values_of_one_moment_have_an_id_each()
    {
        var account = Account("Australia/Brisbane");
        account.Answers[Graph] = $$$"""
            {"series":{"bgNormal":[{"x":{{{X("07:10")}}},"y":6.7,"value":12072,"id":"a"},{"x":{{{X("07:10")}}},"y":6.1,"value":10991,"id":"b"}]}}
            """;

        await account.SyncAsync(SyncDataType.ManualBG);

        account.Of<BGCheck>().Select(g => g.LegacyId).Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    /// <summary>A move only changes the hour of a stored row, and a reader finds the row whether or not its type is synced.</summary>
    [Fact]
    public async Task In_a_new_zone_the_stored_pump_and_pen_boluses_move_also_when_boluses_are_off()
    {
        var account = Account("Australia/Brisbane");
        account.History.Clear();
        account.ProfileZone = "Australia/Brisbane";
        account.Config.SyncBoluses = false;

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Moved.OfType<Bolus>().Select(b => b.Timestamp).Should().Contain([Utc("08:00", 600), Utc("12:30", 600)]);
        account.Of<Bolus>().Should().BeEmpty();
    }

    private static GlookoAccount WithoutAGlucoseUnit()
    {
        var account = Account("Australia/Brisbane");
        account.Answers[Users] = """{"currentUser":{},"currentPatient":{}}""";
        account.Answers[Graph] = $$$"""
            {"series":{"cgmNormal":[{"x":{{{X("08:00")}}},"y":30,"value":3000}],
                       "scheduledBasal":[{"x":{{{X("00:00")}}},"y":0.85,"duration":3600}],"temporaryBasal":[],"suspendBasal":[],"lgsPlgs":[]}}
            """;
        return account;
    }

    [Fact]
    public async Task An_unknown_glucose_unit_fails_no_run_that_stores_no_glucose()
    {
        var account = WithoutAGlucoseUnit();
        (await account.SyncAsync()).Reason.Should().Be(ConnectorSyncReason.GlookoGlucoseUnitUnknown);

        account.Config.SyncGlucose = false;

        (await account.SyncAsync()).Success.Should().BeTrue();
    }

    /// <summary>Missing insulin makes insulin on board too low, so the person is told of it first.</summary>
    [Fact]
    public async Task Insulin_that_is_held_back_is_named_before_an_unknown_glucose_unit()
    {
        var account = WithoutAGlucoseUnit();
        account.History.Clear();
        account.ProfileZone = "Australia/Brisbane";
        account.Refuses = records => records[0] is TempBasal;

        var result = await account.SyncAsync();

        result.Errors.Should().Contain(error => error.Contains("glucose unit"));
        result.Reason.Should().Be(ConnectorSyncReason.GlookoInsulinHeld);
    }

    [Fact]
    public async Task Each_insulin_program_keeps_its_own_glucose_target()
    {
        var account = Account("Australia/Brisbane");
        account.Answers[GlookoConstants.V3DeviceSettingsPath] = """
            {"deviceSettings":{"pumps":{"pump-1":{"2026-07-20T05:00:00Z":{
              "basalSettings":{"activeBasalProgram":"Weekday"},
              "pumpProfilesBasal":[
                {"segments":{"profileName":"Weekday","current":true,"data":[{"segmentStart":0,"duration":24,"value":0.8}]}},
                {"segments":{"profileName":"Sport","data":[{"segmentStart":0,"duration":24,"value":0.5}]}}],
              "profilesBolus":[
                {"targetBgSegments":{"profileName":"Weekday","current":true,"data":[{"segmentStart":0,"duration":24,"value":100}]}},
                {"targetBgSegments":{"profileName":"Sport","data":[{"segmentStart":0,"duration":24,"value":150}]}}]}}}}}
            """;

        await account.SyncAsync(SyncDataType.Profiles);

        account.Of<Profile>().Should().ContainSingle().Which.Store
            .Select(program => (program.Key, program.Value.TargetLow.Single().Value)).Should()
            .BeEquivalentTo([("Weekday", 100.0), ("Sport", 150.0)]);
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
        account.Answers[Histories] = Meals.Replace("\"numberOfServings\":1", $"\"numberOfServings\":{sent}");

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
        account.Answers[Histories] = account.Answers[Histories].Replace("\"servingQuantity\":150", "\"servingQuantity\":0");

        await account.SyncAsync();

        var food = account.Of<ConnectorFoodEntryImport>().Should().ContainSingle().Which;
        food.Food!.Portion.Should().Be(1);
        food.ServingDescription.Should().Be("g");
    }

    [Theory]
    [MemberData(nameof(Zones), MemberType = typeof(GlookoAccount))]
    public async Task The_events_and_profile_changes_are_stored_at_their_instant(string zone, int offset)
    {
        var account = Account(zone);

        await account.SyncAsync();

        account.Of<DeviceEvent>().Select(e => (e.Timestamp, e.EventType)).Should().BeEquivalentTo(new[]
        {
            (Utc("14:00", offset), DeviceEventType.ReservoirChange),
            (Utc("14:10", offset), DeviceEventType.SiteChange),
            (Utc("14:20", offset), DeviceEventType.SensorChange),
        });
        account.Of<SystemEvent>().Select(e => (e.Mills, e.EventType, e.Code)).Should().Equal(
            (Utc("13:00", offset).ToMills(), SystemEventType.Hazard, "Occlusion"));
        account.Of<ProfileActivation>().Select(a => (a.Timestamp, a.EndTimestamp, a.BaseProfileName)).Should().BeEquivalentTo(new[]
        {
            (Utc("06:00", offset), (DateTime?)Utc("18:00", offset), "Weekday"),
            (Utc("18:00", offset), null, "Weekend"),
        });
    }

    /// <summary>The y of a carb point is the height Glooko draws it at, the same 50 for each.</summary>
    [Fact]
    public async Task With_no_history_meals_the_carbs_come_from_the_grams_of_the_graph()
    {
        var account = new GlookoAccount
        {
            History = { From("Australia/Brisbane", DateTime.MinValue) },
            Answers =
            {
                [Users] = """{"currentUser":{"meterUnits":"mgdl"},"currentPatient":{"meterUnits":"mgdl"}}""",
                [Histories] = """{"histories":[]}""",
                [Graph] = $$$"""
                    {"series":{"carbAll":[
                      {"x":{{{X("09:00")}}},"y":50,"yOrig":25},{"x":{{{X("10:00")}}},"y":50,"carbs":30},
                      {"x":{{{X("11:00")}}},"y":50,"yOrig":0},{"x":{{{X("11:30")}}},"y":50}],
                      "deliveredBolus":[],"automaticBolus":[],"injectionBolus":[]}}
                    """,
            },
        };

        await account.SyncAsync(SyncDataType.CarbIntake);

        account.Of<CarbIntake>().Select(c => (c.Timestamp, c.Carbs)).Should().Equal(
            (Utc("09:00", 600), 25), (Utc("10:00", 600), 30));
    }

    /// <summary>The next run that reads the meals stores them under other ids.</summary>
    [Fact]
    public async Task With_unread_histories_only_the_carbs_of_the_boluses_are_stored()
    {
        var account = Account("Australia/Brisbane");
        account.Fails[Histories] = System.Net.HttpStatusCode.InternalServerError;

        var result = await account.SyncAsync();

        result.Errors.Should().Contain("Failed to fetch CarbIntake");
        account.Of<CarbIntake>().Select(c => c.Carbs).Should().Equal(45);
    }

    /// <summary>The lunch of 60 g is the only point the graph has, and the snack has no total.</summary>
    [Fact]
    public async Task Two_meals_in_one_second_do_not_share_a_point_of_the_graph()
    {
        var account = Account("Australia/Brisbane");
        account.Answers[Histories] = """
            {"histories":[
              {"type":"meals","guid":"a","item":{"guid":"a","timestamp":"2026-07-20T12:00:00.000Z","carbs":60}},
              {"type":"meals","guid":"b","item":{"guid":"b","timestamp":"2026-07-20T12:00:00.000Z","carbs":null,"foods":[{"guid":"f","name":"Rice","carbs":15}]}}]}
            """;

        await account.SyncAsync(SyncDataType.CarbIntake);

        account.Of<CarbIntake>().Select(c => c.Carbs).Should().BeEquivalentTo([45.0, 60, 15]);
    }

    /// <summary>A time in milliseconds is none the calendar has.</summary>
    [Fact]
    public async Task A_graph_point_with_an_impossible_time_costs_only_itself()
    {
        var account = Account("Australia/Brisbane");
        account.RawGraph = Series.Replace("\"carbAll\":[", "\"carbAll\":[{\"x\":1784548800000000,\"yOrig\":5},");

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Of<CarbIntake>().Select(c => c.Carbs).Should().BeEquivalentTo([45.0, 60]);
        account.Of<Bolus>().Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"histories":null}""")]
    public async Task An_answer_with_no_list_of_histories_is_an_unread_one(string answer)
    {
        var account = Account("Australia/Brisbane");
        account.RawHistories = answer;

        var result = await account.SyncAsync(SyncDataType.CarbIntake);

        result.Errors.Should().Equal("Failed to fetch CarbIntake");
        account.Of<CarbIntake>().Select(c => c.Carbs).Should().Equal(45);
    }

    /// <summary>The graph gives its grams, which are what an earlier run without the meal has stored.</summary>
    [Theory]
    [InlineData("""{"guid":"f1","name":"Rice","carbs":40.1},{"guid":"f2","name":"Beans","carbs":20.2},{"guid":"f3","name":"Left","carbs":9,"softDeleted":true}""", 60.3, 0)]
    [InlineData("""{"guid":"f1","name":"Rice","carbs":40.1},{"guid":"f2","name":"Beans"}""", 60.0, 0, 60.0)]
    [InlineData("""{"guid":"f1","name":"Rice","carbs":40},{"guid":"f2","name":"Beans"}""", null, 1)]
    [InlineData("""{"guid":"f1","name":"Rice"}""", null, 1)]
    [InlineData("", null, 1)]
    public async Task A_meal_with_no_total_has_the_carbs_of_its_foods_or_is_counted(string foods, double? carbs, int unreadable, double? drawn = null)
    {
        var account = Account("Australia/Brisbane");
        account.Answers[Graph] = drawn is null
            ? """{"series":{}}""" : $$$"""{"series":{"carbAll":[{"x":{{{X("12:00")}}},"y":50,"yOrig":{{{drawn}}}}]}}""";
        account.Answers[Histories] = $$$"""
            {"histories":[{"type":"meals","guid":"m","item":{"guid":"m","timestamp":"2026-07-20T12:00:00.000Z","carbs":null,"foods":[{{{foods}}}]}}]}
            """;

        var result = await account.SyncAsync(SyncDataType.CarbIntake);

        account.Of<CarbIntake>().Select(c => (c.LegacyId, (double?)c.Carbs)).Should().Equal(
            carbs is null ? [] : [("glooko_v3meal_m", carbs)]);
        result.ItemsUnreadable.Should().Be(unreadable);
    }

    /// <summary>The first meal is kept as a food with unknown carbs. The second has nothing else to show it.</summary>
    [Fact]
    public async Task A_meal_with_no_known_carbs_is_counted_only_when_no_food_of_it_is_stored()
    {
        var account = Account("Australia/Brisbane");
        account.Answers[Graph] = """{"series":{}}""";
        account.Answers[Histories] = """
            {"histories":[
              {"type":"meals","guid":"a","item":{"guid":"a","timestamp":"2026-07-20T12:00:00.000Z","carbs":null,"foods":[{"guid":"f","name":"Rice"}]}},
              {"type":"meals","guid":"b","item":{"guid":"b","timestamp":"2026-07-20T15:00:00.000Z","carbs":null}}]}
            """;

        var result = await account.SyncAsync(SyncDataType.CarbIntake, SyncDataType.Food);

        account.Of<ConnectorFoodEntryImport>().Should().ContainSingle().Which.Carbs.Should().BeNull();
        result.ItemsUnreadable.Should().Be(1);
    }

    /// <summary>
    /// The carbs of the bolus stand for the meal, in this sync or, when the store does not say what it holds, in the
    /// next. A match suggestion would name another meal.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_food_of_a_meal_that_is_stored_as_the_carbs_of_a_bolus_brings_its_carbs(bool storeFails)
    {
        var account = Account("Australia/Brisbane");
        account.CarbRangeFails = storeFails;
        account.Answers[Histories] = Meals.Replace("T12:00", "T08:05").Replace("60", "45");

        await account.SyncAsync(SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.Food);

        account.Of<ConnectorFoodEntryImport>().Should().ContainSingle().Which.BringsItsCarbs.Should().BeTrue();
    }

    [Fact]
    public async Task A_food_with_no_carbs_in_it_is_imported_when_it_is_the_only_one()
    {
        var account = Account("Australia/Brisbane");
        account.Answers[Histories] = Meals.Replace("\"carbs\":60", "\"carbs\":0");

        await account.SyncAsync();

        account.Of<ConnectorFoodEntryImport>().Should().ContainSingle().Which.Carbs.Should().Be(0);
    }

    /// <summary>A profile the store cannot take says nothing about when the pump changed to which one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_profile_that_cannot_be_stored_costs_neither_the_others_nor_the_changes_of_the_active_one(bool onlyOne)
    {
        var account = Account("Australia/Brisbane");
        account.Answers[Nocturne.Connectors.Glooko.Configurations.GlookoConstants.V3DeviceSettingsPath] = """
            {"deviceSettings":{"pumps":{"p":{"2026-07-20T10:00:00Z":{
              "basalSettings":{"activeBasalProgram":"Day"},
              "pumpProfilesBasal":[{"segments":{"profileName":"Day","data":[{"segmentStart":0,"duration":24,"value":1}]}}]},
              "2026-07-19T10:00:00Z":{
              "pumpProfilesBasal":[{"segments":{"profileName":"Old","data":[{"segmentStart":0,"duration":24,"value":1}]}}]}}}}}
            """.Replace("\"Old\",\"data\":[{", onlyOne ? "\"Old\",\"data\":[],\"x\":[{" : "\"Old\",\"data\":[{");
        account.Refuses = records => records.OfType<Profile>().Any(p => p.DefaultProfile == "Day")
            ? throw new ArgumentException("a bad document") : false;

        var result = await account.SyncAsync(SyncDataType.Profiles, SyncDataType.StateSpans);

        result.Errors.Should().ContainSingle().Which.Should().Be("Failed to fetch Profiles");
        account.Of<Profile>().Select(p => p.DefaultProfile).Should().Equal(onlyOne ? [] : ["Old"]);
        account.Of<ProfileActivation>().Should().ContainSingle(a => a.BaseProfileName == "Day");
    }

    public static TheoryData<string, string> Modes => new()
    {
        { "pumpCamapsAutomaticMode", "Automatic" }, { "pumpCamapsManualMode", "Manual" },
        { "pumpCamapsBoostMode", "Boost" }, { "pumpCamapsEaseOffMode", "EaseOff" },
        { "pumpCamapsLibertyMode", "Liberty" }, { "pumpCamapsPumpDeliverySuspendedMode", "Suspended" },
        { "pumpControliqAutomaticMode", "Automatic" }, { "pumpControliqManualMode", "Manual" },
        { "pumpControliqSleepMode", "Sleep" }, { "pumpControliqExerciseMode", "Exercise" },
        { "pumpOp5AutomaticMode", "Automatic" }, { "pumpOp5ManualMode", "Manual" },
        { "pumpOp5LimitedMode", "Limited" }, { "pumpOp5HypoprotectMode", "Limited" },
        { "pumpBasaliqAutomaticMode", "Automatic" }, { "pumpBasaliqManualMode", "Manual" },
        { "pumpGenericAutomaticMode", "Automatic" }, { "pumpGenericManualMode", "Manual" },
        { "pumpCamapsNoPumpConnectivityMode", "Disconnected" }, { "pumpCamapsBluetoothTurnedOffMode", "BluetoothOff" },
    };

    /// <summary>An interpolated point is one Glooko draws, not a change of the pump.</summary>
    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Each_mode_and_connection_series_is_asked_for_and_stored_as_its_state_on_both_routes(string series, string state)
    {
        var category = state is "Disconnected" or "BluetoothOff"
            ? StateSpanCategory.PumpConnectivity : StateSpanCategory.PumpMode;
        foreach (var ssv2 in new[] { false, true })
        {
            var account = Account("Asia/Kolkata");
            account.Answers[Graph] = $$$"""
                {"series":{"{{{series}}}":[{"x":{{{X("08:00")}}},"duration":1800},{"x":{{{X("08:10")}}},"duration":1200,"interpolated":true}]}}
                """;
            account.Config.UseSsv2Sync = ssv2;

            await account.SyncAsync(SyncDataType.StateSpans);

            account.Of<StateSpan>().Select(s => (s.Category, s.State, s.StartTimestamp, s.EndTimestamp)).Should().Equal(
                (category, state, Utc("08:00", 330), Utc("08:30", 330)));
        }
    }

    [Fact]
    public async Task A_pump_mode_that_starts_now_or_two_days_ago_is_in_the_window_of_a_cursor_run()
    {
        var account = Account("Australia/Brisbane");
        account.Config.UseSsv2Sync = true;
        var local = new DateTimeOffset(Now.AddHours(10));
        account.Answers[Graph] = $$$"""
            {"series":{"pumpOp5AutomaticMode":[{"x":{{{local.ToUnixTimeSeconds()}}}}],
                       "pumpOp5ManualMode":[{"x":{{{local.AddDays(-2).ToUnixTimeSeconds()}}},"duration":60}]}}
            """;

        await account.SyncAsync(SyncDataType.StateSpans);

        account.Of<StateSpan>().Select(s => s.StartTimestamp).Should().BeEquivalentTo([Now, Now.AddDays(-2)]);
    }
}
