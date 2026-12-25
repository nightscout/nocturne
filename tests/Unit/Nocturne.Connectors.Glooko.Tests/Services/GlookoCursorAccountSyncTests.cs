using System.Net;
using FluentAssertions;
using Nocturne.Connectors.Core.Models;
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
            [Egvs] = Page("egvs", """{"guid":"g1","displayTime":"2026-07-20T08:00:00.000Z","glucoseValue":12000,"trendArrow":"FORTY_FIVE_UP"}"""),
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
                {"guid":"f1","timestamp":"2026-07-20T12:00:00.000Z","pumpTimestamp":"2026-07-20T12:00:00.000Z","name":"Rice","externalId":"x1",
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
        food.Food.Should().BeEquivalentTo(new { Name = "Rice", Carbs = 60m, Protein = 20m, Fat = 5m, Portion = 150m, Unit = "g" });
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

    /// <summary>A cursor that passes a dose the store did not take loses it, and insulin on board is too low.</summary>
    [Theory]
    [InlineData(Boluses, typeof(Bolus))]
    [InlineData(Boluses, typeof(CarbIntake))]
    [InlineData("/api/v2/pumps/temporary_basals", typeof(TempBasal))]
    [InlineData(PenBoluses, typeof(Bolus))]
    [InlineData(PenBasals, typeof(BasalInjection))]
    [InlineData(LoggedInsulin, typeof(Bolus))]
    [InlineData(LoggedInsulin, typeof(BasalInjection))]
    [InlineData("/api/v2/pumps/extended_boluses", typeof(Bolus))]
    [InlineData("/api/v2/cgm/carbs_events", typeof(CarbIntake))]
    public async Task A_dose_the_store_refuses_is_read_again_and_stored_by_the_next_run(string feed, Type refused)
    {
        var account = Account("Australia/Brisbane");
        foreach (var other in account.Answers.Keys.Where(path => path != feed).ToList())
            account.Answers.Remove(other);
        account.Refuses = records => records[0].GetType() == refused;

        (await account.SyncAsync()).Success.Should().BeFalse();
        account.Published.Should().NotContain(p => p.Record.GetType() == refused);

        account.Refuses = _ => false;
        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Published.Should().Contain(p => p.Record.GetType() == refused);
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
        account.State.Vendor.Should().NotContainKey(feed);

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
    }

    [Fact]
    public async Task A_reset_reads_its_range_again_and_not_on_from_the_stored_record()
    {
        var account = Account("Australia/Brisbane");
        await account.SyncAsync();
        var first = account.Requests.Count;
        var from = new DateTime(2024, 7, 1, 0, 0, 0, DateTimeKind.Utc);

        await account.SyncAsync(new SyncRequest { From = from, To = Now });

        account.Asked(PenBoluses, "lastUpdatedAt", first).Should().Equal("1970-01-01T00:00:00.000Z");
        account.Asked(PenBoluses, "startDate", first).Should().Equal("2024-06-30T10:00:00.000Z");
        account.Asked(Graph, "startDate", first).Min().Should().Be("2024-06-30T10:00:00.000Z");
    }

    /// <summary>
    /// The profile zone is new, so stored rows may be at another hour. A reader would find the doses of the feed
    /// that did not answer on another clock than the others.
    /// </summary>
    [Theory]
    [InlineData("/api/v2/pumps/suspend_basals", null)]
    [InlineData(PenBoluses, null)]
    [InlineData(PenBasals, null)]
    [InlineData(LoggedInsulin, null)]
    [InlineData(LoggedInsulin, SyncDataType.Boluses)]
    public async Task While_a_zone_is_new_an_insulin_feed_that_fails_holds_the_insulin_after_it(string feed, SyncDataType? only)
    {
        var account = InAProfileZone();
        account.Fails[feed] = HttpStatusCode.InternalServerError;

        var result = await account.SyncAsync(only is { } type ? [type] : []);

        result.Reason.Should().Be(ConnectorSyncReason.GlookoInsulinHeld);
        account.Of<Bolus>().Should().NotContain(b => b.BolusType == BolusType.Dual, "the extended boluses are stored last");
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
    public async Task A_run_that_stores_only_the_newest_readings_reads_the_older_ones_again()
    {
        var account = InAProfileZone();
        account.Answers[Egvs] = Page("egvs",
            """{"guid":"new","displayTime":"2026-07-21T15:00:00.000Z","glucoseValue":12000}""",
            """{"guid":"old","displayTime":"2026-07-20T08:00:00.000Z","glucoseValue":12000}""");
        account.Refuses = records => records.OfType<SensorGlucose>().Any(g => g.LegacyId!.EndsWith("old"));

        (await account.SyncAsync(SyncDataType.Glucose)).Success.Should().BeFalse();

        account.Of<SensorGlucose>().Should().ContainSingle();
        account.State.Vendor.Should().NotContainKey(Egvs);
    }
}
