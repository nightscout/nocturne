using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A record whose time no date can hold (<see cref="RepresentableInstant"/>) is refused alone on every write path and is
/// never dated now.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class UnrepresentableTimeIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly long Good = DateTimeOffset.UtcNow.AddMinutes(-20).ToUnixTimeMilliseconds();

    /// <summary><see cref="Good"/> in microseconds.</summary>
    private static readonly long Bad = Good * 1000;

    private static JsonObject Entry(long date) => new()
    {
        ["type"] = "sgv",
        ["sgv"] = 120,
        ["date"] = date,
        ["device"] = "G7",
        ["app"] = "it",
    };

    private static JsonObject Dose(string field, long time) => new()
    {
        ["eventType"] = "Correction Bolus",
        ["insulin"] = 2,
        ["enteredBy"] = "it",
        ["app"] = "it",
        [field] = time,
    };

    private static JsonObject Status(string field, long time) => new()
    {
        ["device"] = "openaps://phone",
        ["app"] = "it",
        ["uploader"] = new JsonObject { ["battery"] = 70 },
        [field] = time,
    };

    private static JsonObject ProfileAt(string field, long time) => new()
    {
        ["defaultProfile"] = "Default",
        ["app"] = "it",
        [field] = time,
        ["store"] = new JsonObject
        {
            ["Default"] = new JsonObject
            {
                ["dia"] = 5,
                ["units"] = "mg/dl",
                ["basal"] = new JsonArray(new JsonObject { ["time"] = "00:00", ["value"] = 0.8 }),
            }
        },
    };

    private static JsonObject With(JsonObject document, string field, JsonNode? value)
    {
        document[field] = value;
        return document;
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode body, HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        var response = await AuthenticatedClient.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, text);
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    private async Task ShouldHoldAsync<TEntity>(params long[] mills) where TEntity : class
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<TEntity>().Select(e => EF.Property<DateTime>(e, "Timestamp")).OrderBy(t => t).ToListAsync())
            .Should().Equal(mills.Select(m => DateTimeOffset.FromUnixTimeMilliseconds(m).UtcDateTime));
    }

    private static IEnumerable<string?> ReasonsIn(JsonNode? echo) =>
        echo!.AsArray().Select(e => e!["nocturneError"]?.GetValue<string>());

    [Fact]
    public async Task A_v1_entry_batch_stores_the_other_entries()
    {
        var echo = await SendAsync(HttpMethod.Post, "/api/v1/entries", new JsonArray(
            Entry(Bad), With(Entry(Bad + 1), "dateString", "2026-01-01T12:00:00Z"), Entry(-Bad), Entry(Good),
            With(Entry(0), "date", 1e30)), HttpStatusCode.OK);

        ReasonsIn(echo).Select(r => r is null).Should().Equal(false, false, false, true, false);
        await ShouldHoldAsync<SensorGlucoseEntity>(Good);
    }

    [Theory]
    [InlineData("mills")]
    [InlineData("date")]
    public async Task A_v1_treatment_batch_stores_the_other_treatments_and_echoes_each_at_its_place(string field)
    {
        var meal = Dose("mills", Good);
        meal["eventType"] = "Meal Bolus";
        meal["carbs"] = 30;
        meal["preBolus"] = 10;
        var unread = With(Dose("mills", Good + 60_000), "carbs", "many");
        var echo = await SendAsync(HttpMethod.Post, "/api/v1/treatments", new JsonArray(
            With(meal, "_id", "65f0000000000000000000a1"), With(Dose(field, Bad), "_id", "65f0000000000000000000a2"),
            With(Dose(field, -Bad), "_id", "65f0000000000000000000a4"), With(unread, "_id", "65f0000000000000000000a3")), HttpStatusCode.OK);

        ReasonsIn(echo).Should().HaveCount(5).And.SatisfyRespectively(
            bolus => bolus.Should().BeNull(), carbs => carbs.Should().BeNull(),
            high => high.Should().Be(RepresentableInstant.Message), low => low.Should().Be(RepresentableInstant.Message),
            inPart => inPart.Should().Contain("carbs"));
        await ShouldHoldAsync<BolusEntity>(Good, Good + 60_000);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.RejectedUploads.CountAsync(r => r.Reason == RepresentableInstant.Message)).Should().Be(2);
    }

    [Fact]
    public async Task A_dose_with_a_created_at_beside_a_bad_mills_is_not_dated_now()
    {
        const string createdAt = "2026-01-01T12:00:00Z";
        var at = DateTimeOffset.Parse(createdAt).ToUnixTimeMilliseconds();
        var echo = await SendAsync(HttpMethod.Post, "/api/v1/treatments", new JsonArray(
            With(Dose("mills", Bad), "created_at", createdAt), With(Dose("date", Bad), "created_at", createdAt)), HttpStatusCode.OK);

        ReasonsIn(echo).Should().Equal(RepresentableInstant.Message, null);
        await ShouldHoldAsync<BolusEntity>(at);
    }

    [Theory]
    [InlineData("mills")]
    [InlineData("date")]
    public async Task A_v1_status_batch_stores_the_other_statuses(string field)
    {
        var echo = await SendAsync(HttpMethod.Post, "/api/v1/devicestatus", new JsonArray(
            Status(field, Bad), Status(field, Good), Status(field, -Bad)), HttpStatusCode.OK);

        ReasonsIn(echo).Should().Equal(RepresentableInstant.Message, null, RepresentableInstant.Message);
        await ShouldHoldAsync<UploaderSnapshotEntity>(Good);
    }

    [Fact]
    public async Task A_v1_profile_or_activity_batch_stores_the_others()
    {
        var profiles = await SendAsync(HttpMethod.Post, "/api/v1/profile", new JsonArray(
            ProfileAt("mills", Bad), ProfileAt("mills", Good)), HttpStatusCode.OK);
        ReasonsIn(profiles).Should().Equal(RepresentableInstant.Message, null);
        await ShouldHoldAsync<TherapySettingsEntity>(Good);

        JsonObject Walk(long mills) => new() { ["type"] = "Walk", ["duration"] = 10, ["mills"] = mills };
        var activities = await SendAsync(HttpMethod.Post, "/api/v1/activity", new JsonArray(
            Walk(Good), Walk(Bad), Walk(-Bad)), HttpStatusCode.OK);
        ReasonsIn(activities).Should().Equal(null, RepresentableInstant.Message, RepresentableInstant.Message);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.StateSpans.Select(s => s.StartTimestamp).ToListAsync())
            .Should().Equal(DateTimeOffset.FromUnixTimeMilliseconds(Good).UtcDateTime);
    }

    [Theory]
    [InlineData("entries", "date", 1)]
    [InlineData("entries", "mills", 1)]
    [InlineData("entries", "date", -1)]
    [InlineData("treatments", "date", 1)]
    [InlineData("treatments", "mills", 1)]
    [InlineData("treatments", "mills", -1)]
    [InlineData("devicestatus", "date", 1)]
    [InlineData("devicestatus", "mills", -1)]
    [InlineData("profile", "date", 1)]
    [InlineData("profile", "mills", 1)]
    public async Task A_v3_create_or_replace_is_answered_400_and_stores_nothing(string collection, string field, int sign)
    {
        var body = collection switch
        {
            "entries" => Entry(0),
            "treatments" => Dose(field, 0),
            "devicestatus" => Status(field, 0),
            _ => ProfileAt(field, 0),
        };
        if (field != "date")
            body.Remove("date");
        body[field] = sign * Bad;

        var answer = await SendAsync(HttpMethod.Post, $"/api/v3/{collection}", body, HttpStatusCode.BadRequest);
        answer!["status"]!.GetValue<int>().Should().Be(400);
        answer["message"]!.GetValue<string>().Should().BeOneOf(RepresentableInstant.Message, FutureDatedReadings.Message);
        await SendAsync(HttpMethod.Put, $"/api/v3/{collection}/65f0000000000000000000b1", body.DeepClone(), HttpStatusCode.BadRequest);

        await ShouldHoldAsync<SensorGlucoseEntity>();
        await ShouldHoldAsync<BolusEntity>();
        await ShouldHoldAsync<UploaderSnapshotEntity>();
        await ShouldHoldAsync<TherapySettingsEntity>();
    }

    [Fact]
    public async Task A_replace_of_a_stored_dose_leaves_it_as_it_was()
    {
        const string id = "65f0000000000000000000e1";
        await SendAsync(HttpMethod.Post, "/api/v3/treatments", With(Dose("date", Good), "identifier", id), HttpStatusCode.Created);

        var refused = Dose("mills", Bad);
        refused["identifier"] = id;
        refused["date"] = Good;
        refused["insulin"] = 9;
        await SendAsync(HttpMethod.Post, "/api/v3/treatments", refused, HttpStatusCode.BadRequest);
        await SendAsync(HttpMethod.Put, $"/api/v3/treatments/{id}", refused.DeepClone(), HttpStatusCode.BadRequest);
        var echo = await SendAsync(HttpMethod.Put, "/api/v1/treatments", With(Dose("mills", Bad), "_id", id), HttpStatusCode.OK);

        echo!["nocturneError"]!.GetValue<string>().Should().Be(RepresentableInstant.Message);
        await ShouldHoldAsync<BolusEntity>(Good);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<BolusEntity>().Select(b => b.Insulin).SingleAsync()).Should().Be(2);
    }

    [Theory]
    [InlineData("created_at")]
    [InlineData("eventTime")]
    public async Task A_v1_dose_with_a_number_no_date_can_hold_as_its_text_time_is_not_dated_now(string field)
    {
        var echo = await SendAsync(HttpMethod.Post, "/api/v1/treatments", new JsonArray(
            Dose(field, Bad), Dose(field, -Bad), Dose(field, Good)), HttpStatusCode.OK);

        ReasonsIn(echo).Should().Equal(RepresentableInstant.Message, RepresentableInstant.Message, null);
        await ShouldHoldAsync<BolusEntity>(Good);
    }

    [Fact]
    public async Task A_number_no_date_can_hold_as_created_at_does_not_refuse_a_record_with_another_time()
    {
        var timed = Status("date", Bad);
        timed.Remove("date");
        timed["pump"] = new JsonObject { ["clock"] = DateTimeOffset.FromUnixTimeMilliseconds(Good + 1000).ToString("O"), ["reservoir"] = 80 };
        var statuses = await SendAsync(HttpMethod.Post, "/api/v1/devicestatus", new JsonArray(
            With(Status("date", Good), "created_at", Bad), With(timed, "created_at", Bad)), HttpStatusCode.OK);
        JsonObject Walk() => new() { ["type"] = "Walk", ["duration"] = 10, ["created_at"] = Bad };
        var activities = await SendAsync(HttpMethod.Post, "/api/v1/activity", new JsonArray(
            With(Walk(), "timestamp", Good), Walk()), HttpStatusCode.OK);

        ReasonsIn(statuses).Should().Equal(null, null);
        await ShouldHoldAsync<UploaderSnapshotEntity>(Good, Good + 1000);
        ReasonsIn(activities).Should().Equal(null, RepresentableInstant.Message);
    }

    [Fact]
    public async Task A_v3_bulk_create_stores_the_others()
    {
        ReasonsIn(await SendAsync(HttpMethod.Post, "/api/v3/entries/bulk", new JsonArray(
            Entry(-Bad), Entry(Good)), HttpStatusCode.Created)).Should().Equal(RepresentableInstant.Message, null);
        ReasonsIn(await SendAsync(HttpMethod.Post, "/api/v3/treatments/bulk", new JsonArray(
            Dose("date", Bad), Dose("date", Good)), HttpStatusCode.Created)).Should().Equal(RepresentableInstant.Message, null);

        await ShouldHoldAsync<SensorGlucoseEntity>(Good);
        await ShouldHoldAsync<BolusEntity>(Good);
    }

    [Theory]
    [InlineData("entries", "date")]
    [InlineData("treatments", "mills")]
    [InlineData("treatments", "date")]
    [InlineData("devicestatus", "mills")]
    [InlineData("devicestatus", "date")]
    [InlineData("profile", "mills")]
    [InlineData("profile", "date")]
    public async Task A_socket_add_stores_nothing(string collection, string field)
    {
        foreach (var time in new[] { Bad, -Bad })
        {
            var data = collection switch
            {
                "entries" => Entry(time),
                "treatments" => Dose(field, time),
                "devicestatus" => Status(field, time),
                _ => ProfileAt(field, time),
            };
            await SendAsync(HttpMethod.Post, "/api/v4/legacy-socket", new JsonObject
            {
                ["event"] = "dbAdd",
                ["message"] = new JsonObject { ["collection"] = collection, ["data"] = data },
                ["authorized"] = true,
            }, HttpStatusCode.OK);
        }

        await ShouldHoldAsync<SensorGlucoseEntity>();
        await ShouldHoldAsync<BolusEntity>();
        await ShouldHoldAsync<UploaderSnapshotEntity>();
        await ShouldHoldAsync<TherapySettingsEntity>();
    }

    [Theory]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    public async Task A_delete_by_id_needs_no_time(string collection)
    {
        const string id = "65f0000000000000000000c1";
        JsonObject Of(long time) => With(collection == "treatments" ? Dose("mills", time) : Status("mills", time), "_id", id);
        await SendAsync(HttpMethod.Post, $"/api/v1/{collection}", new JsonArray(Of(Good)), HttpStatusCode.OK);

        await SendAsync(HttpMethod.Post, $"/api/v1/{collection}", new JsonArray(With(Of(Bad), "isValid", false)), HttpStatusCode.OK);

        await ShouldHoldAsync<BolusEntity>();
        await ShouldHoldAsync<UploaderSnapshotEntity>();
    }

    [Fact]
    public async Task A_v4_write_is_answered_400()
    {
        JsonObject Span(long? start, long? end) => new()
        {
            ["category"] = "Exercise",
            ["state"] = "exercise",
            ["startMills"] = start,
            ["endMills"] = end,
        };
        var stored = (await SendAsync(HttpMethod.Post, "/api/v4/state-spans", Span(Good, Good + 60_000), HttpStatusCode.Created))!["id"]!;

        List<JsonNode?> answers = [];
        foreach (var (start, end) in new (long?, long?)[] { (Bad, null), (Good, Bad), (-Bad, Good) })
        {
            answers.Add(await SendAsync(HttpMethod.Post, "/api/v4/state-spans", Span(start, end), HttpStatusCode.BadRequest));
            answers.Add(await SendAsync(HttpMethod.Put, $"/api/v4/state-spans/{stored}", Span(start, end), HttpStatusCode.BadRequest));
        }

        answers.Add(await SendAsync(HttpMethod.Post, "/api/v4/activity",
            new JsonArray(new JsonObject { ["type"] = "Walk", ["mills"] = Bad }), HttpStatusCode.BadRequest));
        answers.Add(await SendAsync(HttpMethod.Post, "/api/v4/system-events",
            new JsonObject { ["eventType"] = "Info", ["category"] = "Pump", ["mills"] = Bad }, HttpStatusCode.BadRequest));
        answers.Add(await SendAsync(HttpMethod.Post, "/api/v4/erroneous-readings/marks",
            new JsonObject { ["startMills"] = -Bad, ["endMills"] = Good }, HttpStatusCode.BadRequest));

        answers.Should().AllSatisfy(a => a!.ToJsonString().Should().Contain(Nocturne.API.Validators.V4.TimestampRule.CalendarMessage));
    }

    [Fact]
    public async Task A_connector_stores_the_other_profiles()
    {
        Profile Copied(string name, long? srvModified) => new()
        {
            Id = $"65f0000000000000000000d{name}",
            DefaultProfile = "Default",
            StartDate = "2026-01-01T12:00:00Z",
            SrvModified = srvModified,
            Store = new() { ["Default"] = new ProfileData { Dia = 5 } },
        };

        await WithTenantScopeAsync(async sp =>
            (await sp.GetRequiredService<IMetadataPublisher>().PublishProfilesAsync(
                [Copied("1", Bad), Copied("2", Good)], "test-connector", WriteOrigin.Live)).Should().BeTrue());

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<TherapySettingsEntity>().Select(t => t.LegacyId).ToListAsync())
            .Should().ContainSingle().Which.Should().StartWith("65f0000000000000000000d2");
    }

    [Fact]
    public async Task A_connector_or_an_import_stores_the_other_treatments()
    {
        Treatment Bolus(long mills) => new() { Id = MongoObjectId.NewObjectId(), EventType = "Correction Bolus", Insulin = 1, Mills = mills };

        await WithTenantScopeAsync(async sp =>
        {
            using (NightscoutPull.Begin())
                (await sp.GetRequiredService<ITreatmentPublisher>().PublishTreatmentsAsync(
                    [Bolus(Bad), Bolus(Good + 1000)], "test-connector", WriteOrigin.Live)).Should().BeTrue();
            (await sp.GetRequiredService<ITreatmentService>().ImportTreatmentsAsync([Bolus(Bad), Bolus(Good)]))
                .RefusedAlone.Should().Be(1);
            return true;
        });

        await ShouldHoldAsync<BolusEntity>(Good, Good + 1000);
    }
}
