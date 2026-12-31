using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The extended part of a Combo Bolus counts as insulin, once, and v1 and v3 serve the Combo Bolus as it was uploaded.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class ComboBolusIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Id = "6a1f0000000000000000c001";

    /// <summary>All of it in the past, and within one UTC day whenever the test runs.</summary>
    private static readonly DateTimeOffset At = new DateTimeOffset(DateTimeOffset.UtcNow.Date, TimeSpan.Zero).AddDays(-1).AddHours(10);

    /// <summary>As AAPS uploads an extended bolus: 1.5 U over 90 minutes, nothing at once.</summary>
    private static readonly string Aaps = $$"""
        {"eventType":"Combo Bolus","created_at":"{{Iso(At)}}","enteredBy":"openaps://AndroidAPS","splitNow":0,"splitExt":100,
         "enteredinsulin":1.5,"relative":1,"duration":90,"durationInMilliseconds":5400000,
         "pumpId":4711,"pumpType":"DANA_RS","pumpSerial":"X1"}
        """;

    /// <summary>As the Care Portal uploads one: 1.2 U at once, 0.8 U over an hour.</summary>
    private static readonly string CarePortal = $$"""
        {"eventType":"Combo Bolus","created_at":"{{Iso(At)}}","enteredBy":"caregiver","insulin":1.2,"splitNow":60,"splitExt":40,
         "enteredinsulin":2,"relative":0.8,"duration":60,"notes":"pizza"}
        """;

    private static readonly string WithCarbs = $$"""
        {"eventType":"Combo Bolus","created_at":"{{Iso(At)}}","enteredBy":"caregiver","carbs":40,"splitNow":0,"splitExt":100,
         "enteredinsulin":2,"relative":1,"duration":120}
        """;

    private static readonly string Whole = $$"""
        {"eventType":"Combo Bolus","created_at":"{{Iso(At)}}","enteredBy":"caregiver","insulin":1,"carbs":40,"splitNow":50,"splitExt":50,
         "enteredinsulin":2,"relative":0.5,"duration":120}
        """;

    public static TheoryData<string, double, double> Uploads => new()
    {
        { Aaps, 0, 1.5 }, { CarePortal, 1.2, 0.8 }, { WithCarbs, 0, 2 }, { Whole, 1, 1 },
    };

    public static TheoryData<string, string, double, double> UploadsOverEachVersion
    {
        get
        {
            var each = new TheoryData<string, string, double, double>();
            foreach (var version in new[] { "v1", "v3" })
            {
                each.Add(version, Aaps, 0, 1.5);
                each.Add(version, CarePortal, 1.2, 0.8);
                each.Add(version, WithCarbs, 0, 2);
                each.Add(version, Whole, 1, 1);
            }

            return each;
        }
    }

    private static string Iso(DateTimeOffset at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static JsonObject With(string document, string field, JsonNode? value)
    {
        var body = JsonNode.Parse(document)!.AsObject();
        body[field] = value;
        return body;
    }

    private Task ScheduleAsync(double basal) => SendAsync(HttpMethod.Post, "/api/v1/profile", new
    {
        defaultProfile = "flat",
        store = new Dictionary<string, object>
        {
            ["flat"] = new
            {
                dia = 4,
                carbratio = new[] { new { time = "00:00", value = 10, timeAsSeconds = 0 } },
                sens = new[] { new { time = "00:00", value = 50, timeAsSeconds = 0 } },
                basal = new[] { new { time = "00:00", value = basal, timeAsSeconds = 0 } },
                target_low = new[] { new { time = "00:00", value = 80, timeAsSeconds = 0 } },
                target_high = new[] { new { time = "00:00", value = 120, timeAsSeconds = 0 } },
                units = "mg/dl",
                timezone = "UTC",
            },
        },
        startDate = Iso(At.AddDays(-20)),
        mills = At.AddDays(-20).ToUnixTimeMilliseconds(),
    });

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        var response = await AuthenticatedClient.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{method} {path} answered {(int)response.StatusCode}: {text}");
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    private async Task<string> UploadAsync(string version, JsonObject document)
    {
        if (version == "v1")
            return (await SendAsync(HttpMethod.Post, "/api/v1/treatments", document))!.AsArray().Single()!["_id"]!.GetValue<string>();

        document["date"] = DateTimeOffset.Parse(document["created_at"]!.GetValue<string>()).ToUnixTimeMilliseconds();
        document["app"] = "AAPS";
        var created = (await SendAsync(HttpMethod.Post, "/api/v3/treatments", document))!.AsObject();
        return (created["identifier"] ?? created["result"]!["identifier"])!.GetValue<string>();
    }

    private async Task<List<JsonObject>> ReadAsync(string path)
    {
        var body = (await SendAsync(HttpMethod.Get, path))!;
        return [.. (body is JsonObject envelope ? envelope["result"]! : body).AsArray().Select(row => row!.AsObject())];
    }

    private static void BeTheUpload(JsonObject served, string sent)
    {
        foreach (var (name, value) in JsonNode.Parse(sent)!.AsObject().Where(field => field.Key != "created_at"))
            JsonNode.DeepEquals(served[name], value).Should().BeTrue($"{name} was sent as {value} and served as {served[name]}");
        if (JsonNode.Parse(sent)!["insulin"] is null)
            served["insulin"].Should().BeNull();
        if (JsonNode.Parse(sent)!["carbs"] is null)
            served["carbs"].Should().BeNull();
    }

    private async Task<List<JsonObject>> V4Async(string route) =>
        [.. (await SendAsync(HttpMethod.Get, $"/api/v4/{route}"))!["data"]!.AsArray().Select(row => row!.AsObject())];

    private async Task<(double Bolus, double Basal, int Events)> DeliveredAsync()
    {
        var day = At.Date;
        var stats = (await SendAsync(HttpMethod.Get,
            $"/api/v4/statistics/insulin-delivery-stats?startDate={day:yyyy-MM-dd}T00:00:00Z&endDate={day.AddDays(1):yyyy-MM-dd}T00:00:00Z"))!;
        return (stats["totalBolus"]!.GetValue<double>(), stats["totalBasal"]!.GetValue<double>(), stats["insulinEventCount"]!.GetValue<int>());
    }

    [Theory]
    [MemberData(nameof(UploadsOverEachVersion))]
    public async Task One_upload_reads_back_as_sent_and_its_extended_part_is_a_bolus(
        string version, string sent, double atOnce, double extended)
    {
        await ScheduleAsync(0.5);
        var before = await DeliveredAsync();

        var id = await UploadAsync(version, With(sent, "_id", null));

        BeTheUpload((await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject, sent);
        BeTheUpload((await ReadAsync("/api/v3/treatments")).Should().ContainSingle().Subject, sent);
        (await SendAsync(HttpMethod.Get, "/api/v1/count/treatments/where"))![0]!["count"]!.GetValue<long>().Should().Be(1);
        var part = (await V4Async("insulin/temp-basals")).Should().ContainSingle().Subject;
        part["origin"]!.GetValue<int>().Should().Be((int)Nocturne.Core.Models.V4.TempBasalOrigin.ExtendedBolus);
        part["scheduledRate"]!.GetValue<double>().Should().Be(0.5);
        (await V4Async("insulin/boluses")).Sum(b => b["insulin"]!.GetValue<double>()).Should().Be(atOnce);
        (await V4Async("insulin/boluses")).Should().HaveCount(atOnce > 0 ? 1 : 0);
        (await V4Async("nutrition/carbs")).Should().HaveCount(JsonNode.Parse(sent)!["carbs"] is null ? 0 : 1);
        var delivered = await DeliveredAsync();
        delivered.Bolus.Should().BeApproximately(before.Bolus + atOnce + extended, 0.011);
        delivered.Basal.Should().BeApproximately(24 * 0.5, 0.011, "the schedule runs all day, and no part of the bolus counts as basal");

        await SendAsync(HttpMethod.Delete, $"/api/{version}/treatments/{id}");
        (await ReadAsync("/api/v1/treatments")).Should().BeEmpty();
        (await V4Async("insulin/temp-basals")).Should().BeEmpty();
        (await V4Async("insulin/boluses")).Should().BeEmpty();
        (await DeliveredAsync()).Should().Be(before);
    }

    [Fact]
    public async Task A_bolus_uploaded_before_its_schedule_gets_the_schedule_under_it()
    {
        await UploadAsync("v1", JsonNode.Parse(Aaps)!.AsObject());
        (await V4Async("insulin/temp-basals")).Single()["rate"]!.GetValue<double>().Should().Be(1);

        await ScheduleAsync(0.5);

        var part = (await V4Async("insulin/temp-basals")).Single();
        part["rate"]!.GetValue<double>().Should().Be(1.5);
        part["scheduledRate"]!.GetValue<double>().Should().Be(0.5);
        BeTheUpload((await ReadAsync("/api/v1/treatments")).Single(), Aaps);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    public async Task A_temp_basal_that_starts_during_the_bolus_takes_none_of_it(string version)
    {
        await ScheduleAsync(1);
        await UploadAsync(version, JsonNode.Parse(Aaps)!.AsObject());

        await UploadAsync("v1", JsonNode.Parse(
            $$"""{"eventType":"Temp Basal","created_at":"{{Iso(At.AddMinutes(30))}}","enteredBy":"openaps://AndroidAPS","absolute":0,"rate":0,"duration":30}""")!.AsObject());

        var delivered = await DeliveredAsync();
        delivered.Bolus.Should().BeApproximately(1.5, 0.011);
        delivered.Basal.Should().BeApproximately(13.5, 0.011, "a loop's basal is known from its first record on, and half an hour of it was zero");
    }

    /// <summary>The same delivery sent both ways, the temp basal with the bolus AAPS puts in it.</summary>
    [Fact]
    public async Task A_bolus_also_sent_as_the_temp_basal_that_delivered_it_counts_once()
    {
        await ScheduleAsync(0.5);
        await UploadAsync("v1", JsonNode.Parse(Aaps)!.AsObject());
        await UploadAsync("v1", JsonNode.Parse(
            $$"""
            {"eventType":"Temp Basal","created_at":"{{Iso(At.AddSeconds(4))}}","enteredBy":"openaps://AndroidAPS","type":"FAKE_EXTENDED",
             "absolute":1.5,"rate":1.5,"duration":90,"extendedEmulated":{{Aaps}}}
            """)!.AsObject());

        var delivered = await DeliveredAsync();
        delivered.Bolus.Should().BeApproximately(1.5, 0.011);
        delivered.Basal.Should().BeApproximately(7, 0.011, "a loop's basal is known from its first record on");
    }

    [Theory]
    [MemberData(nameof(Uploads))]
    public async Task An_edit_changes_both_parts(string sent, double atOnce, double _)
    {
        var id = await UploadAsync("v3", JsonNode.Parse(sent)!.AsObject());
        await SendAsync(HttpMethod.Patch, $"/api/v3/treatments/{id}", new { duration = 30, notes = "stopped" });

        var served = (await ReadAsync("/api/v3/treatments")).Should().ContainSingle().Subject;
        served["duration"]!.GetValue<double>().Should().Be(30);
        served["notes"]!.GetValue<string>().Should().Be("stopped");
        served["identifier"]!.GetValue<string>().Should().Be(id);
        var part = (await V4Async("insulin/temp-basals")).Should().ContainSingle().Subject;
        (part["endMills"]!.GetValue<long>() - part["startMills"]!.GetValue<long>()).Should().Be(30 * 60_000);
        (await V4Async("insulin/boluses")).Sum(b => b["insulin"]!.GetValue<double>()).Should().Be(atOnce);
    }

    [Fact]
    public async Task An_edit_that_takes_the_extended_part_away_leaves_the_bolus()
    {
        var sent = With(CarePortal, "_id", Id);
        await UploadAsync("v1", sent);

        await UploadAsync("v1", JsonNode.Parse(
            $$"""{"_id":"{{Id}}","eventType":"Combo Bolus","created_at":"{{Iso(At)}}","enteredBy":"caregiver","insulin":1.2}""")!.AsObject());

        (await V4Async("insulin/temp-basals")).Should().BeEmpty();
        var served = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        served["insulin"]!.GetValue<double>().Should().Be(1.2);
        served["relative"].Should().BeNull();
    }

    [Fact]
    public async Task A_bolus_added_to_a_stored_extended_bolus_is_stored()
    {
        await UploadAsync("v1", With(Aaps, "_id", Id));

        await UploadAsync("v1", With(CarePortal, "_id", Id));

        BeTheUpload((await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject, CarePortal);
        (await V4Async("insulin/boluses")).Should().ContainSingle();
    }

    /// <summary>Reads serve the carbs and the extended part with the bolus a person added, and their app still names them.</summary>
    [Theory]
    [InlineData("v3 patch")]
    [InlineData("v3 patch of the notes")]
    [InlineData("v3 put")]
    [InlineData("v1 post")]
    [InlineData("delete")]
    public async Task A_write_of_carbs_with_an_extended_part_leaves_a_bolus_added_since(string write)
    {
        var meal = await MealWithABolusAddedSinceAsync();
        (meal["insulin"]!.GetValue<double>(), meal["relative"]!.GetValue<double>()).Should().Be((3, 1));

        Task written = write switch
        {
            "v3 patch" => SendAsync(HttpMethod.Patch, $"/api/v3/treatments/{Id}", new { carbs = 50 }),
            "v3 patch of the notes" => SendAsync(HttpMethod.Patch, $"/api/v3/treatments/{Id}", new { notes = "pizza" }),
            "v3 put" => SendAsync(HttpMethod.Put, $"/api/v3/treatments/{Id}", With(WithCarbs, "carbs", 50)),
            "v1 post" => UploadAsync("v1", With(With(WithCarbs, "_id", Id).ToJsonString(), "carbs", 50)),
            _ => SendAsync(HttpMethod.Delete, $"/api/v1/treatments/{Id}"),
        };
        await written;

        (await V4Async("insulin/boluses")).Select(b => b["insulin"]!.GetValue<double>()).Should().Equal(3);
        var left = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        left["insulin"]!.GetValue<double>().Should().Be(3);
        var extended = await V4Async("insulin/temp-basals");
        if (write == "delete")
        {
            extended.Should().BeEmpty();
            left["carbs"].Should().BeNull();
            left["relative"].Should().BeNull();
            return;
        }

        extended.Should().ContainSingle().Subject["extendedBolusRate"]!.GetValue<double>().Should().Be(1);
        (left["carbs"]!.GetValue<double>(), left["relative"]!.GetValue<double>(), left["duration"]!.GetValue<double>())
            .Should().Be((write == "v3 patch of the notes" ? 40 : 50, 1, 120));
    }

    /// <summary>The meal is served under the id of the bolus, and its extended part is stored under the app's.</summary>
    [Theory]
    [InlineData("v1 put")]
    [InlineData("v3 put")]
    [InlineData("v3 patch")]
    [InlineData("v1 post")]
    public async Task An_edit_by_the_id_of_a_bolus_added_since_keeps_one_extended_part(string write)
    {
        var meal = await MealWithABolusAddedSinceAsync();
        var id = meal["_id"]!.GetValue<string>();
        var later = With(meal.ToJsonString(), "created_at", Iso(At.AddHours(1)));
        later.Remove("mills");
        later.Remove("date");
        later["duration"] = 60;

        Task written = write switch
        {
            "v1 put" => SendAsync(HttpMethod.Put, "/api/v1/treatments", later),
            "v3 put" => SendAsync(HttpMethod.Put, $"/api/v3/treatments/{id}", With(meal.ToJsonString(), "duration", 60)),
            "v3 patch" => SendAsync(HttpMethod.Patch, $"/api/v3/treatments/{id}", new { duration = 60 }),
            _ => UploadAsync("v1", later),
        };
        await written;

        var part = (await V4Async("insulin/temp-basals")).Should().ContainSingle("the insulin is given once").Subject;
        (part["endMills"]!.GetValue<long>() - part["startMills"]!.GetValue<long>()).Should().Be(60 * 60_000);
        var served = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        (served["insulin"]!.GetValue<double>(), served["carbs"]!.GetValue<double>(), served["relative"]!.GetValue<double>())
            .Should().Be((3, 40, 1));

        later["created_at"] = Iso(At.AddHours(2));
        await UploadAsync("v1", later);
        (await V4Async("insulin/temp-basals")).Should().ContainSingle("the id is the legacy id of the bolus by now");

        await UploadAsync("v1", With(WithCarbs, "_id", Id));
        (await V4Async("insulin/temp-basals")).Should().ContainSingle("the app sends its own again");
    }

    /// <summary>AAPS sends its extended bolus alone. What a person adds to it is stored as another type of treatment.</summary>
    [Theory]
    [InlineData("nutrition/carbs", "patch")]
    [InlineData("nutrition/carbs", "put")]
    [InlineData("insulin/boluses", "patch")]
    [InlineData("insulin/boluses", "put")]
    public async Task An_edit_of_a_dose_added_to_an_extended_bolus_keeps_the_extended_part(string route, string write)
    {
        await UploadAsync("v1", With(Aaps, "_id", Id));
        var group = (await V4Async("insulin/temp-basals")).Single()["correlationId"]!.GetValue<string>();
        await SendAsync(HttpMethod.Post, $"/api/v4/{route}", route == "insulin/boluses"
            ? (object)new { timestamp = Iso(At), insulin = 3, correlationId = group }
            : new { timestamp = Iso(At), carbs = 30, correlationId = group });
        var served = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        served["eventType"]!.GetValue<string>().Should().Be("Combo Bolus");

        await (write == "patch"
            ? SendAsync(HttpMethod.Patch, $"/api/v3/treatments/{served["_id"]}", new { notes = "x" })
            : SendAsync(HttpMethod.Put, "/api/v1/treatments", served));

        var part = (await V4Async("insulin/temp-basals")).Should().ContainSingle().Subject;
        part["extendedBolusRate"]!.GetValue<double>().Should().Be(1);
        (part["endMills"]!.GetValue<long>() - part["startMills"]!.GetValue<long>()).Should().Be(90 * 60_000);
        (await V4Async(route)).Should().ContainSingle();
    }

    /// <summary>As the carbs another credential sent, the extended part it sent with them stays.</summary>
    [Fact]
    public async Task A_bolus_taken_back_leaves_the_extended_part_another_credential_sent()
    {
        var meal = await MealWithABolusAddedSinceAsync();
        await using (var conn = await OpenPostgresAsync())
        {
            await conn.PinTenantAsync(Fixture.TenantId);
            foreach (var table in new[] { "temp_basals", "carb_intakes" })
                await conn.ExecuteAsync($"UPDATE {table} SET writer_grant_id = @other WHERE tenant_id = @tenant", ("other", Guid.CreateVersion7()), ("tenant", Fixture.TenantId));
        }

        await UploadAsync("v1", With(meal.ToJsonString(), "isValid", false));

        (await V4Async("insulin/boluses")).Should().BeEmpty();
        (await V4Async("nutrition/carbs")).Should().ContainSingle();
        (await V4Async("insulin/temp-basals")).Should().ContainSingle();
    }

    [Theory]
    [InlineData("without it")]
    [InlineData("invalid")]
    [InlineData("delete")]
    public async Task An_extended_part_taken_away_by_the_id_of_a_bolus_added_since_is_gone(string write)
    {
        var meal = await MealWithABolusAddedSinceAsync();
        var id = meal["_id"]!.GetValue<string>();
        foreach (var field in new[] { "relative", "duration", "splitNow", "splitExt", "enteredinsulin" })
        {
            if (write == "without it")
                meal.Remove(field);
        }

        Task written = write switch
        {
            "without it" => SendAsync(HttpMethod.Put, "/api/v1/treatments", meal),
            "invalid" => SendAsync(HttpMethod.Put, "/api/v1/treatments", With(meal.ToJsonString(), "isValid", false)),
            _ => SendAsync(HttpMethod.Delete, $"/api/v1/treatments/{id}"),
        };
        await written;

        (await V4Async("insulin/temp-basals")).Should().BeEmpty();
        (await V4Async("insulin/boluses")).Should().HaveCount(write == "without it" ? 1 : 0);
    }

    /// <summary>The bolus of a sent meal moved to a group of its own in v4, so its carbs and extended part are served apart from it.</summary>
    [Theory]
    [InlineData("patch", false)]
    [InlineData("delete", false)]
    [InlineData("patch", true)]
    [InlineData("delete", true)]
    public async Task Carbs_served_apart_from_their_bolus_take_their_extended_part_along(string write, bool namedByACopy)
    {
        const string copy = "6a1f0000000000000000c002";
        if (namedByACopy)
        {
            await UploadAsync("v1", JsonNode.Parse(
                $$"""{"_id":"{{copy}}","eventType":"Carb Correction","created_at":"{{Iso(At)}}","enteredBy":"relay","data_source":"tidepool-connector","carbs":40}""")!.AsObject());
        }

        await UploadAsync("v1", With(With(Whole, "_id", Id).ToJsonString(), "data_source", "aaps"));
        var bolus = (await V4Async("insulin/boluses")).Single();
        await SendAsync(HttpMethod.Put, $"/api/v4/insulin/boluses/{bolus["id"]}", new
        {
            timestamp = Iso(At), insulin = 1, correlationId = Guid.CreateVersion7(),
        });
        var apart = (await ReadAsync("/api/v1/treatments")).Single(t => t["carbs"] is not null);
        apart["relative"]!.GetValue<double>().Should().Be(0.5);
        var id = namedByACopy ? copy : apart["_id"]!.GetValue<string>();
        (await V4Async("nutrition/carbs")).Should().ContainSingle("a copy is hidden");

        await (write == "patch"
            ? SendAsync(HttpMethod.Patch, $"/api/v3/treatments/{id}", new { duration = 60 })
            : SendAsync(HttpMethod.Delete, $"/api/v1/treatments/{id}"));

        (await V4Async("insulin/boluses")).Should().ContainSingle();
        var parts = await V4Async("insulin/temp-basals");
        if (write == "delete")
        {
            parts.Should().BeEmpty();
            return;
        }

        var part = parts.Should().ContainSingle().Subject;
        (part["endMills"]!.GetValue<long>() - part["startMills"]!.GetValue<long>()).Should().Be(60 * 60_000);
        (await V4Async("nutrition/carbs")).Should().ContainSingle();
    }

    /// <summary>An app's 40 g with 2 U over two hours, and a bolus of 3 U a person gave with them later, as v1 serves the meal.</summary>
    private async Task<JsonObject> MealWithABolusAddedSinceAsync()
    {
        await UploadAsync("v1", With(WithCarbs, "_id", Id));
        var carbs = (await V4Async("nutrition/carbs")).Single();
        await SendAsync(HttpMethod.Post, "/api/v4/insulin/boluses", new
        {
            timestamp = Iso(At), insulin = 3, correlationId = carbs["correlationId"]!.GetValue<string>(),
        });
        return (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
    }

    [Fact]
    public async Task An_edit_of_a_part_in_the_app_is_served_to_v1_and_v3()
    {
        await ScheduleAsync(0.5);
        await UploadAsync("v1", JsonNode.Parse(CarePortal)!.AsObject());
        var part = (await V4Async("insulin/temp-basals")).Single();

        await SendAsync(HttpMethod.Put, $"/api/v4/insulin/temp-basals/{part["id"]}", new
        {
            timestamp = Iso(At),
            durationMinutes = 30,
            rate = 1.7,
            scheduledRate = 0.5,
            enteredBy = "caregiver",
        });

        var served = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        served["insulin"]!.GetValue<double>().Should().Be(1.2);
        served["duration"]!.GetValue<double>().Should().Be(30);
        served["relative"]!.GetValue<double>().Should().BeApproximately(1.2, 1e-9);
        served["enteredinsulin"]!.GetValue<double>().Should().Be(1.8);
        served["splitNow"]!.GetValue<double>().Should().Be(67);
        served["splitExt"]!.GetValue<double>().Should().Be(33);
    }

    [Fact]
    public async Task An_extended_part_edited_into_a_manual_temp_basal_is_one()
    {
        await UploadAsync("v1", JsonNode.Parse(CarePortal)!.AsObject());
        var part = (await V4Async("insulin/temp-basals")).Single();

        await SendAsync(HttpMethod.Put, $"/api/v4/insulin/temp-basals/{part["id"]}", new
        {
            timestamp = Iso(At),
            durationMinutes = 60,
            rate = 0.8,
            origin = Nocturne.Core.Models.V4.TempBasalOrigin.Manual,
        });

        var served = await ReadAsync("/api/v1/treatments");
        served.Select(t => t["eventType"]!.GetValue<string>()).Should().BeEquivalentTo("Combo Bolus", "Temp Basal");
        served.Single(t => t["eventType"]!.GetValue<string>() == "Combo Bolus")["relative"].Should().BeNull();
    }

    [Fact]
    public async Task Carbs_with_a_pre_bolus_time_move_and_the_extended_bolus_stays()
    {
        await SendAsync(HttpMethod.Post, "/api/v1/treatments", With(WithCarbs, "preBolus", 15));

        (await V4Async("nutrition/carbs")).Single()["mills"]!.GetValue<long>().Should().Be(At.AddMinutes(15).ToUnixTimeMilliseconds());
        (await V4Async("insulin/temp-basals")).Single()["startMills"]!.GetValue<long>().Should().Be(At.ToUnixTimeMilliseconds());
        (await ReadAsync("/api/v1/treatments")).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_delete_by_time_counts_it_once()
    {
        await UploadAsync("v1", JsonNode.Parse(CarePortal)!.AsObject());

        var answer = await SendAsync(HttpMethod.Delete, $"/api/v1/treatments?find[created_at][$gte]={Iso(At.AddMinutes(-1))}");

        answer!["n"]!.GetValue<int>().Should().Be(1);
        (await V4Async("insulin/temp-basals")).Should().BeEmpty();
    }

    [Fact]
    public async Task An_extended_part_edited_to_no_length_is_a_bolus_no_more()
    {
        await UploadAsync("v1", JsonNode.Parse(Aaps)!.AsObject());
        var part = (await V4Async("insulin/temp-basals")).Single();

        await SendAsync(HttpMethod.Put, $"/api/v4/insulin/temp-basals/{part["id"]}", new { timestamp = Iso(At), durationMinutes = 0, rate = 1 });

        (await ReadAsync("/api/v1/treatments")).Should().ContainSingle()
            .Which["eventType"]!.GetValue<string>().Should().Be("Temp Basal");
    }

    [Fact]
    public async Task A_member_limited_to_the_last_day_sends_an_older_one_again()
    {
        var old = With(With(CarePortal, "created_at", Iso(At.AddDays(-2))).ToJsonString(), "_id", Id);
        await UploadAsync("v1", old.DeepClone().AsObject());
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        old["insulin"] = 1.3;

        var sent = await clamped.PostAsJsonAsync("/api/v1/treatments", old);

        sent.StatusCode.Should().Be(HttpStatusCode.OK, await sent.Content.ReadAsStringAsync());
        (await V4Async("insulin/boluses")).Should().ContainSingle().Which["insulin"]!.GetValue<double>().Should().Be(1.3);
        (await V4Async("insulin/temp-basals")).Should().ContainSingle();
    }

    [Fact]
    public async Task A_client_that_follows_history_holds_each_part_once_through_deletes_and_restores()
    {
        await UploadAsync("v1", JsonNode.Parse(CarePortal)!.AsObject());
        var held = new Dictionary<string, (double Insulin, double Relative)>();
        long cursor = 0;
        await SyncAsync();
        held.Values.Should().Equal((1.2, 0.8));
        var bolus = (await V4Async("insulin/boluses")).Single()["id"]!.GetValue<string>();
        var part = (await V4Async("insulin/temp-basals")).Single()["id"]!.GetValue<string>();

        await SendAsync(HttpMethod.Delete, $"/api/v4/insulin/boluses/{bolus}");
        await SyncAsync();
        held.Values.Should().Equal((0, 0.8));
        await SendAsync(HttpMethod.Post, $"/api/v4/insulin/boluses/{bolus}/restore");
        await SyncAsync();
        held.Values.Should().Equal((1.2, 0.8));
        await SendAsync(HttpMethod.Delete, $"/api/v4/insulin/temp-basals/{part}");
        await SyncAsync();
        held.Values.Should().Equal((1.2, 0));

        async Task SyncAsync()
        {
            await SettleHistoryAsync();
            foreach (var treatment in await ReadAsync($"/api/v3/treatments/history/{cursor + 1}"))
            {
                cursor = Math.Max(cursor, treatment["srvModified"]!.GetValue<long>());
                var id = treatment["identifier"]!.GetValue<string>();
                if (treatment["isValid"]?.GetValue<bool>() == false)
                    held.Remove(id);
                else
                    held[id] = (treatment["insulin"]?.GetValue<double>() ?? 0, treatment["relative"]?.GetValue<double>() ?? 0);
            }
        }
    }

    [Fact]
    public async Task The_basal_of_v2_adds_the_bolus_once()
    {
        await ScheduleAsync(0.5);
        var now = DateTimeOffset.UtcNow.AddMinutes(-20);
        await UploadAsync("v1", With(Aaps, "created_at", Iso(now)));

        var basal = (await SendAsync(HttpMethod.Get, "/api/v2/properties/basal"))!["basal"]!["current"]!;

        basal["combobolusbasal"]!.GetValue<double>().Should().Be(1);
        basal["tempbasal"]!.GetValue<double>().Should().Be(0.5);
        basal["totalbasal"]!.GetValue<double>().Should().Be(1.5);
    }

    [Theory]
    [MemberData(nameof(Uploads))]
    public async Task A_document_read_from_Nightscout_is_stored_whole(string sent, double atOnce, double extended)
    {
        var document = JsonSerializer.Deserialize<Treatment>(With(sent, "_id", Id))!;
        document.DataSource = "nightscout-connector";
        (await WithTenantScopeAsync(async services =>
        {
            using var pull = NightscoutPull.Begin();
            return await services.GetRequiredService<IConnectorPublisher>().Treatments
                .PublishTreatmentsAsync([document], document.DataSource, WriteOrigin.Backfill);
        })).Should().BeTrue();

        BeTheUpload((await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject, sent);
        var part = (await V4Async("insulin/temp-basals")).Should().ContainSingle().Subject;
        var hours = (part["endMills"]!.GetValue<long>() - part["startMills"]!.GetValue<long>()) / 3_600_000.0;
        (part["extendedBolusRate"]!.GetValue<double>() * hours).Should().BeApproximately(extended, 1e-9);
        (await V4Async("insulin/boluses")).Sum(b => b["insulin"]!.GetValue<double>()).Should().Be(atOnce);
    }

    [Fact]
    public async Task OneSentAgainByItsSyncIdentifierAlone_CountsOnce()
    {
        await UploadAsync("v1", With(CarePortal, "syncIdentifier", "combo-1"));
        var again = With(CarePortal, "syncIdentifier", "combo-1");
        again["notes"] = "pasta";
        await UploadAsync("v1", again);

        (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Which["notes"]!.GetValue<string>().Should().Be("pasta");
        (await V4Async("insulin/temp-basals")).Should().ContainSingle();
        (await V4Async("insulin/boluses")).Should().ContainSingle();
    }
}
