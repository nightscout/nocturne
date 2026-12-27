using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A v3 POST replaces the document it is of, and a v3 PUT of a document that is not there stores it, as in Nightscout
/// 15.0.9 (<c>lib/api3/generic/create/operation.js</c>, <c>lib/api3/generic/update/operation.js</c>).
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class V3UpsertIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private long _at = DateTimeOffset.UtcNow.AddMinutes(-Random.Shared.Next(60, 50_000)).ToUnixTimeMilliseconds();
    private readonly string _device = $"it-{Guid.NewGuid():N}";

    private JsonObject Document(string collection, double amount = 1)
    {
        JsonObject document = collection switch
        {
            "entries" => new() { ["type"] = "sgv", ["sgv"] = 100 + amount },
            "treatments" => new() { ["eventType"] = "Correction Bolus", ["insulin"] = amount },
            "devicestatus" => new() { ["pump"] = new JsonObject { ["reservoir"] = amount } },
            "food" => new() { ["name"] = _device, ["carbs"] = amount },
            "profile" => new()
            {
                ["defaultProfile"] = "Day",
                ["store"] = new JsonObject
                {
                    ["Day"] = new JsonObject
                    {
                        ["dia"] = amount,
                        ["units"] = "mg/dl",
                        ["basal"] = new JsonArray(new JsonObject { ["time"] = "00:00", ["value"] = 0.8 }),
                    },
                },
            },
            _ => throw new ArgumentOutOfRangeException(nameof(collection)),
        };
        (document["date"], document["utcOffset"], document["app"], document["device"]) = (_at, 0, "it", _device);
        return document;
    }

    private static double AmountOf(string collection, JsonNode served) => collection switch
    {
        "entries" => served["sgv"]!.GetValue<double>() - 100,
        "treatments" => served["insulin"]!.GetValue<double>(),
        "devicestatus" => served["pump"]!["reservoir"]!.GetValue<double>(),
        "food" => served["carbs"]!.GetValue<double>(),
        _ => served["store"]!["Day"]!["dia"]!.GetValue<double>(),
    };

    private async Task<(HttpStatusCode Status, JsonObject Body, string? Location)> SendAsync(HttpMethod method, string path, JsonObject document)
    {
        var response = await AuthenticatedClient.SendAsync(
            new HttpRequestMessage(method, $"/api/v3/{path}") { Content = JsonContent.Create(document) });
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonNode.Parse(body)!.AsObject(), response.Headers.Location?.OriginalString);
    }

    private async Task<string> CreateAsync(string collection, JsonObject document)
    {
        var (status, body, _) = await SendAsync(HttpMethod.Post, collection, document);
        status.Should().Be(HttpStatusCode.Created, body.ToJsonString());
        return body["identifier"]!.GetValue<string>();
    }

    private async Task<JsonNode> ReadAsync(string path) =>
        (await AuthenticatedClient.GetFromJsonAsync<JsonObject>($"/api/v3/{path}"))!["result"]!;

    private async Task<JsonArray> OfThisDeviceAsync(string collection) => (await ReadAsync($"{collection}?device={_device}")).AsArray();

    private static void ShouldHaveReplaced((HttpStatusCode Status, JsonObject Body, string? Location) answer, string collection, string id)
    {
        answer.Status.Should().Be(HttpStatusCode.OK, answer.Body.ToJsonString());
        answer.Body["isDeduplication"]!.GetValue<bool>().Should().BeTrue();
        answer.Body["identifier"]!.GetValue<string>().Should().Be(id);
        answer.Body["lastModified"]!.GetValue<long>().Should().BeCloseTo(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 60_000);
        answer.Location.Should().Be($"/api/v3/{collection}/{id}");
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    public async Task A_post_of_the_same_device_and_time_replaces_the_document(string collection)
    {
        var id = await CreateAsync(collection, Document(collection));

        ShouldHaveReplaced(await SendAsync(HttpMethod.Post, collection, Document(collection, amount: 1.5)), collection, id);

        AmountOf(collection, (await OfThisDeviceAsync(collection)).Should().ContainSingle().Subject!).Should().Be(1.5);
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task A_post_with_the_identifier_of_a_stored_document_replaces_it(string collection)
    {
        var id = await CreateAsync(collection, Document(collection));
        var document = Document(collection, amount: 2);
        document["identifier"] = id;

        ShouldHaveReplaced(await SendAsync(HttpMethod.Post, collection, document), collection, id);

        AmountOf(collection, await ReadAsync($"{collection}/{id}")).Should().Be(2);
    }

    /// <summary>Treatments whose dose is stored beside a record of their event type, and served as a meal.</summary>
    public static TheoryData<string, string, bool> TreatmentsWithADose()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var (eventType, fields) in new[]
                 {
                     ("Exercise", "{}"),
                     ("Temporary Override", "{}"),
                     ("Temporary Target", """{"targetTop":120,"targetBottom":100,"units":"mg/dl"}"""),
                     ("OpenAPS Offline", "{}"),
                     ("BG Check", """{"glucose":120,"glucoseType":"Finger","units":"mg/dl"}"""),
                     ("Site Change", "{}"),
                     ("Note", "{}"),
                     ("Announcement", "{}"),
                     ("Bolus Wizard", "{}"),
                     ("Temp Basal", """{"absolute":0.5}"""),
                     ("Profile Switch", """{"profile":"Day"}"""),
                 })
        {
            data.Add(eventType, fields, true);
            data.Add(eventType, fields, false);
        }

        return data;
    }

    private JsonObject WithADose(string eventType, string fields, bool identified)
    {
        var document = JsonNode.Parse(fields)!.AsObject();
        (document["eventType"], document["insulin"], document["carbs"], document["duration"]) = (eventType, 2.5, 30, 45);
        (document["notes"], document["date"], document["utcOffset"], document["app"], document["device"]) = ("Run", _at, 0, "it", _device);
        if (identified)
            document["identifier"] = _device[3..27];
        return document;
    }

    private async Task<(double Insulin, double Carbs, int Treatments)> TotalsAsync()
    {
        var served = (await ReadAsync($"treatments?date$eq={_at}")).AsArray();
        Output.WriteLine(served.ToJsonString());
        return (served.Sum(t => t!["insulin"]?.GetValue<double>() ?? 0), served.Sum(t => t!["carbs"]?.GetValue<double>() ?? 0), served.Count);
    }

    [Theory]
    [MemberData(nameof(TreatmentsWithADose))]
    public async Task A_treatment_with_a_dose_sent_again_is_the_stored_one(string eventType, string fields, bool identified)
    {
        var id = await CreateAsync("treatments", WithADose(eventType, fields, identified));
        var before = await TotalsAsync();

        ShouldHaveReplaced(await SendAsync(HttpMethod.Post, "treatments", WithADose(eventType, fields, identified)), "treatments", id);
        (await TotalsAsync()).Should().Be(before);

        // A dose under the id of a stored temp basal stays as it was first stored
        if (eventType != "Temp Basal")
        {
            var changed = WithADose(eventType, fields, identified);
            (changed["insulin"], changed["carbs"]) = (3, 40);
            ShouldHaveReplaced(await SendAsync(HttpMethod.Post, "treatments", changed), "treatments", id);
            (await TotalsAsync()).Should().Be((before.Insulin + 0.5, before.Carbs + 10, before.Treatments));
        }

        foreach (var path in identified ? new[] { id, _device[3..27] } : [id])
        {
            var put = await SendAsync(HttpMethod.Put, $"treatments/{path}", WithADose(eventType, fields, identified));
            put.Status.Should().Be(HttpStatusCode.OK, put.Body.ToJsonString());
            (await TotalsAsync()).Should().Be(before);
        }
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 20)]
    [InlineData(false, 0)]
    [InlineData(false, 20)]
    public async Task A_treatment_with_a_dose_sent_again_leaves_the_span_of_another_source_shown_for_its_own(bool identified, int secondsApart)
    {
        const string Target = "Temporary Target";
        const string Fields = """{"targetTop":120,"targetBottom":100,"units":"mg/dl"}""";
        var id = await CreateAsync("treatments", WithADose(Target, Fields, identified));
        var other = new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            Category = nameof(StateSpanCategory.TemporaryTarget),
            State = nameof(TemporaryTargetState.Active),
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(_at).UtcDateTime.AddSeconds(secondsApart),
            Source = DataSources.DexcomConnector,
            LegacyId = $"pump-{_device}",
            MetadataJson = $$"""{"{{StateSpanMetadataExtensions.UtcOffsetKey}}":0,"targetTop":110,"targetBottom":110}""",
        };
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var own = await db.StateSpans.Where(s => s.LegacyId != null).Select(s => s.Id).SingleAsync();
            db.StateSpans.Add(other);
            await db.SaveChangesAsync();
            await db.LinkedRecords.Where(link => link.RecordId == own).ExecuteDeleteAsync();
            await DuplicateGroups.LinkAsync(db, RecordType.StateSpan, other.Id, own);
        }

        (await ReadAsync($"treatments?eventType$eq={Uri.EscapeDataString(Target)}")).AsArray()
            .Should().ContainSingle().Which!["targetTop"]!.GetValue<double>().Should().Be(110, "the other source's span is the one shown");

        var changed = WithADose(Target, Fields, identified);
        changed["insulin"] = 3;
        var answer = await SendAsync(HttpMethod.Post, "treatments", changed);

        answer.Status.Should().Be(HttpStatusCode.OK, answer.Body.ToJsonString());
        await using var stored = Fixture.CreateDbContext(Fixture.TenantId);
        (await stored.Boluses.AsNoTracking().SingleAsync()).Insulin.Should().Be(3);
        answer.Body["identifier"]!.GetValue<string>().Should().Be(id);
        (await stored.StateSpans.AsNoTracking().SingleAsync(s => s.Id == other.Id)).MetadataJson.Should().Contain("110");
    }

    [Fact]
    public async Task A_put_of_a_treatment_whose_dose_was_changed_since_the_client_read_it_is_refused()
    {
        await CreateAsync("treatments", WithADose("Exercise", "{}", identified: true));
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            await db.Boluses.ExecuteUpdateAsync(set => set
                .SetProperty(b => b.Insulin, 3d)
                .SetProperty(b => b.SysUpdatedAt, DateTime.UtcNow.AddMinutes(10)));
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v3/treatments/{_device[3..27]}")
        {
            Content = JsonContent.Create(WithADose("Exercise", "{}", identified: true)),
        };
        request.Headers.IfUnmodifiedSince = DateTimeOffset.UtcNow.AddMinutes(5);

        (await AuthenticatedClient.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);

        (await TotalsAsync()).Insulin.Should().Be(3);
    }

    [Fact]
    public async Task A_treatment_whose_insulin_a_person_deleted_is_accepted_again_without_it()
    {
        await CreateAsync("treatments", WithADose("Exercise", "{}", identified: true));
        using (var scope = Fixture.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(
                new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false));
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            await scope.ServiceProvider.GetRequiredService<IBolusRepository>()
                .DeleteAsync(await db.Boluses.Select(b => b.Id).SingleAsync(), WriteOrigin.Live);
        }

        var answer = await SendAsync(HttpMethod.Post, "treatments", WithADose("Exercise", "{}", identified: true));

        answer.Status.Should().Be(HttpStatusCode.OK, answer.Body.ToJsonString());
        var (insulin, carbs, _) = await TotalsAsync();
        (insulin, carbs).Should().Be((0, 30));
    }

    /// <summary>
    /// v3 serves no reading the sensor marked as not glucose. A repeat of one is written, and stays marked unless it says
    /// otherwise.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_repeat_of_a_reading_marked_invalid_is_written(bool identified)
    {
        var document = Document("entries");
        (document["quality"], document["sensorStatus"]) = ("Invalid", "Errors");
        var id = await CreateAsync("entries", document);

        var again = Document("entries", amount: 5);
        if (identified)
            again["identifier"] = id;
        ShouldHaveReplaced(await SendAsync(HttpMethod.Post, "entries", again), "entries", id);

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.SensorGlucose.ToListAsync()).Select(g => (g.Mgdl, g.Quality, g.SensorStatus)).Should().Equal((105, "Invalid", "Errors"));
        (await OfThisDeviceAsync("entries")).Should().BeEmpty();

        again["quality"] = "Valid";
        ShouldHaveReplaced(await SendAsync(HttpMethod.Post, "entries", again), "entries", id);

        AmountOf("entries", (await OfThisDeviceAsync("entries")).Should().ContainSingle().Subject!).Should().Be(5);
    }

    /// <summary>What a treatment is stored as: a dose, and the records of its event type beside it.</summary>
    private sealed record Stored(double[] Insulin, double[] Carbs, string[] Spans, int Fingersticks, int Devices, int Calculations, double?[] TempBasals, int Switches, string?[] Announcements, int Notes);

    private async Task<Stored> StoredAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return new Stored(
            [.. (await db.Boluses.ToListAsync()).Select(b => b.Insulin)],
            [.. (await db.CarbIntakes.ToListAsync()).Select(c => c.Carbs)],
            [.. (await db.StateSpans.ToListAsync()).Select(s => $"{s.Category} {s.State} {(s.EndTimestamp - s.StartTimestamp)?.TotalMinutes}")],
            await db.BGChecks.CountAsync(b => b.Glucose == 120),
            await db.DeviceEvents.CountAsync(),
            await db.BolusCalculations.CountAsync(),
            [.. (await db.TempBasals.ToListAsync()).Select(t => t.Rate)],
            await db.ProfileActivations.CountAsync(),
            [.. (await db.Notes.ToListAsync()).Where(n => n.IsAnnouncement).Select(n => n.Text)],
            await db.Notes.CountAsync());
    }

    /// <summary>
    /// The dose and the other record of an upload are read as treatments of their own, under two ids. A patch by either
    /// changes what it names and drops neither.
    /// </summary>
    [Theory]
    [MemberData(nameof(TreatmentsWithADose))]
    public async Task A_patch_of_a_treatment_with_a_dose_keeps_all_of_it(string eventType, string fields, bool identified)
    {
        var id = await CreateAsync("treatments", WithADose(eventType, fields, identified));
        var stored = await StoredAsync();
        stored.Insulin.Should().Equal(2.5);
        stored.Carbs.Should().Equal(30);
        var ids = (await ReadAsync($"treatments?date$eq={_at}")).AsArray().Select(t => t!["identifier"]!.GetValue<string>())
            .Append(id).Concat(identified ? [_device[3..27]] : []).Distinct().ToList();

        foreach (var path in ids)
        {
            var type = (await ReadAsync($"treatments/{path}"))["eventType"]!.GetValue<string>();
            foreach (var patch in new JsonObject[]
                     {
                         new() { ["bolusNote"] = "x" },
                         new() { ["eventType"] = type, ["bolusNote"] = "y" },
                     })
            {
                var answer = await SendAsync(HttpMethod.Patch, $"treatments/{path}", patch);
                answer.Status.Should().Be(HttpStatusCode.OK, answer.Body.ToJsonString());
                (await StoredAsync()).Should().BeEquivalentTo(stored, $"{patch.ToJsonString()} names none of it, by {path}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(TreatmentsWithADose))]
    public async Task A_patch_that_restates_the_event_type_of_a_treatment_with_a_dose_is_written(string eventType, string fields, bool identified)
    {
        var id = await CreateAsync("treatments", WithADose(eventType, fields, identified));
        var stored = await StoredAsync();
        var changed = eventType == "Temp Basal" ? new JsonObject { ["eventType"] = eventType, ["notes"] = "Walk" }
            : new JsonObject { ["eventType"] = eventType, ["notes"] = "Walk", ["insulin"] = 3 };

        foreach (var path in identified ? new[] { id, _device[3..27] } : [id])
        {
            changed["insulin"] = eventType == "Temp Basal" ? null : path == id ? 3 : 4;
            if (eventType == "Temp Basal")
                changed.Remove("insulin");
            var answer = await SendAsync(HttpMethod.Patch, $"treatments/{path}", (JsonObject)changed.DeepClone());

            answer.Status.Should().Be(HttpStatusCode.OK, answer.Body.ToJsonString());
            (await StoredAsync()).Should().BeEquivalentTo(
                stored with
                {
                    Insulin = [eventType == "Temp Basal" ? 2.5 : path == id ? 3 : 4],
                    Announcements = eventType == "Announcement" ? ["Walk"] : [],
                });
        }
    }

    [Theory]
    [MemberData(nameof(TreatmentsWithADose))]
    public async Task A_patch_that_takes_one_half_of_a_dose_away_keeps_the_rest(string eventType, string fields, bool identified)
    {
        if (eventType == "Temp Basal")
            return;

        foreach (var field in new[] { "carbs", "insulin" })
        {
            _at -= 3_600_000;
            var document = WithADose(eventType, fields, identified);
            if (identified)
                document["identifier"] = Guid.NewGuid().ToString("N")[..24];
            var before = await StoredAsync();
            await CreateAsync("treatments", document);
            var created = await StoredAsync();
            var dose = (await ReadAsync($"treatments?date$eq={_at}")).AsArray().Single(t => t!["insulin"]?.GetValue<double>() == 2.5)!["identifier"]!.GetValue<string>();

            var answer = await SendAsync(HttpMethod.Patch, $"treatments/{dose}", new JsonObject { [field] = 0 });

            answer.Status.Should().Be(HttpStatusCode.OK, answer.Body.ToJsonString());
            var totals = await TotalsAsync();
            (totals.Insulin, totals.Carbs).Should().Be(field == "carbs" ? (2.5, 0) : (0, 30));
            // The calculation of a wizard without a bolus holds the carbs itself.
            if (eventType == "Bolus Wizard" && field == "insulin")
                continue;
            (await StoredAsync()).Should().BeEquivalentTo(
                field == "carbs" ? created with { Carbs = before.Carbs } : created with { Insulin = before.Insulin });
        }
    }

    [Fact]
    public async Task A_patch_by_the_id_of_a_dose_changes_the_length_of_its_exercise()
    {
        await CreateAsync("treatments", WithADose("Exercise", "{}", identified: true));

        var answer = await SendAsync(
            HttpMethod.Patch, $"treatments/{_device[3..27]}", new JsonObject { ["eventType"] = "Exercise", ["duration"] = 60 });

        answer.Status.Should().Be(HttpStatusCode.OK, answer.Body.ToJsonString());
        var after = await StoredAsync();
        after.Spans.Should().Equal("Exercise exercise 60");
        (after.Insulin.Single(), after.Carbs.Single()).Should().Be((2.5, 30));
    }

    [Theory]
    [InlineData("Exercise", "Temporary Override")]
    [InlineData("BG Check", "Site Change")]
    [InlineData("Note", "Announcement")]
    public async Task A_change_of_the_event_type_of_a_treatment_with_a_dose_is_refused(string eventType, string another)
    {
        var id = await CreateAsync("treatments", WithADose(eventType, "{}", identified: true));
        var document = WithADose(another, "{}", identified: true);
        (document["insulin"], document["carbs"]) = (3, 40);
        var before = await TotalsAsync();

        foreach (var answer in new[]
                 {
                     await SendAsync(HttpMethod.Post, "treatments", document),
                     await SendAsync(HttpMethod.Put, $"treatments/{id}", document),
                     await SendAsync(HttpMethod.Patch, $"treatments/{id}", new JsonObject { ["eventType"] = another, ["insulin"] = 3 }),
                 })
        {
            answer.Status.Should().Be(HttpStatusCode.BadRequest);
            answer.Body["message"]!.GetValue<string>().Should().Be("Field eventType cannot be modified by the client");
            (await TotalsAsync()).Should().Be(before);
        }
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task A_put_of_a_document_that_is_not_there_stores_it_under_the_id_of_its_path(string collection)
    {
        // As one in eight of a MongoDB client's is, the id has the shape of a uuid's first digits
        var id = Guid.NewGuid().ToString("N")[..24];

        var (status, body, location) = await SendAsync(HttpMethod.Put, $"{collection}/{id}", Document(collection));

        status.Should().Be(HttpStatusCode.Created, body.ToJsonString());
        body.Select(field => field.Key).Should().BeEquivalentTo("status", "identifier", "lastModified");
        location.Should().Be($"/api/v3/{collection}/{id}");
        var stored = await ReadAsync($"{collection}/{id}");
        AmountOf(collection, stored).Should().Be(1);
        // A treatment is served under an id of its own, which the answer names and which reads the same document
        var served = body["identifier"]!.GetValue<string>();
        served.Should().Be(stored["identifier"]!.GetValue<string>());
        if (collection != "treatments")
            served.Should().Be(id);

        (await SendAsync(HttpMethod.Put, $"{collection}/{id}", Document(collection, amount: 3))).Status.Should().Be(HttpStatusCode.OK);
        AmountOf(collection, await ReadAsync($"{collection}/{id}")).Should().Be(3);
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task A_put_does_not_bring_back_a_deleted_document(string collection)
    {
        var id = await CreateAsync(collection, Document(collection));
        (await AuthenticatedClient.DeleteAsync($"/api/v3/{collection}/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await SendAsync(HttpMethod.Put, $"{collection}/{id}", Document(collection))).Status.Should().Be(HttpStatusCode.Gone);
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("profile")]
    public async Task A_put_of_a_document_that_is_not_there_needs_a_date(string collection)
    {
        var id = MongoObjectId.NewObjectId();
        var document = Document(collection);
        document.Remove("date");

        var (status, body, _) = await SendAsync(HttpMethod.Put, $"{collection}/{id}", document);

        (status, body["message"]!.GetValue<string>()).Should().Be((HttpStatusCode.BadRequest, "Bad or missing date field"));
        (await AuthenticatedClient.GetAsync($"/api/v3/{collection}/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task A_put_without_a_time_leaves_the_document_as_it_was(string collection)
    {
        var id = await CreateAsync(collection, Document(collection));
        var before = await ReadAsync($"{collection}/{id}");
        var undated = Document(collection, amount: 9);
        undated.Remove("date");

        var (status, body, _) = await SendAsync(HttpMethod.Put, $"{collection}/{id}", undated);

        (status, body["message"]!.GetValue<string>()).Should().Be((HttpStatusCode.BadRequest, "Bad or missing date field"));
        JsonNode.DeepEquals(await ReadAsync($"{collection}/{id}"), before).Should().BeTrue();
    }

    public static TheoryData<string, string> BodiesThatAreNoDocument()
    {
        var data = new TheoryData<string, string>();
        foreach (var collection in new[] { "entries", "treatments", "devicestatus", "food", "profile", "settings" })
            foreach (var body in new[] { "[]", "5", "\"x\"", "null", """[{"app":"it"}]""" })
                data.Add(collection, body);
        return data;
    }

    [Theory]
    [MemberData(nameof(BodiesThatAreNoDocument))]
    public async Task A_put_of_a_body_that_is_no_document_is_refused(string collection, string body)
    {
        var response = await AuthenticatedClient.PutAsync(
            $"/api/v3/{collection}/{MongoObjectId.NewObjectId()}", new StringContent(body, Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
    }

    /// <summary>One of these taken for a repeat of the other would lose a dose.</summary>
    [Theory]
    [InlineData("eventType", "Snack Bolus")]
    [InlineData("device", "another")]
    [InlineData("app", "another")]
    [InlineData("syncIdentifier", "another")]
    [InlineData("date", null)]
    [InlineData("device", "none")]
    [InlineData("app", "none")]
    public async Task A_treatment_that_differs_in_what_names_it_is_stored_beside_the_first(string field, string? value)
    {
        var first = await CreateAsync("treatments", Document("treatments"));
        var other = Document("treatments", amount: 2);
        other[field] = value is null ? _at + 1 : value;
        if (value == "none")
            other.Remove(field);

        var second = await CreateAsync("treatments", other);

        second.Should().NotBe(first);
        AmountOf("treatments", await ReadAsync($"treatments/{first}")).Should().Be(1);
        AmountOf("treatments", await ReadAsync($"treatments/{second}")).Should().Be(2);
    }

    [Fact]
    public async Task A_post_with_isValid_false_deletes_the_treatment_its_identifier_names()
    {
        var id = await CreateAsync("treatments", Document("treatments"));
        var document = Document("treatments", amount: 9);
        (document["identifier"], document["isValid"]) = (id, false);

        (await SendAsync(HttpMethod.Post, "treatments", document)).Status.Should().Be(HttpStatusCode.OK);

        (await AuthenticatedClient.GetAsync($"/api/v3/treatments/{id}")).StatusCode.Should().Be(HttpStatusCode.Gone);
        (await OfThisDeviceAsync("treatments")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_post_with_an_identifier_that_is_not_stored_is_read_and_replaced_by_it()
    {
        var id = $"client-{Guid.NewGuid():N}";
        var document = Document("treatments");
        document["identifier"] = id;
        await CreateAsync("treatments", document.DeepClone().AsObject());
        AmountOf("treatments", await ReadAsync($"treatments/{id}")).Should().Be(1);

        document["insulin"] = 4;
        (await SendAsync(HttpMethod.Post, "treatments", document)).Status.Should().Be(HttpStatusCode.OK);

        AmountOf("treatments", (await OfThisDeviceAsync("treatments")).Should().ContainSingle().Subject!).Should().Be(4);
    }

    [Theory]
    [InlineData("devicestatus")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task A_patch_sets_the_fields_it_names_and_keeps_the_rest(string collection)
    {
        var id = await CreateAsync(collection, Document(collection));
        var before = (await ReadAsync($"{collection}/{id}")).AsObject();
        var patch = Document(collection, amount: 7);
        patch.Remove("name");

        var (status, body, _) = await SendAsync(HttpMethod.Patch, $"{collection}/{id}", patch);

        status.Should().Be(HttpStatusCode.OK, body.ToJsonString());
        body.ToJsonString().Should().Be("""{"status":200}""");
        var after = (await ReadAsync($"{collection}/{id}")).AsObject();
        AmountOf(collection, after).Should().Be(7);
        string[] changed = ["pump", "carbs", "store", "srvModified"];
        foreach (var (name, value) in before.Where(field => !changed.Contains(field.Key)))
            JsonNode.DeepEquals(after[name], value).Should().BeTrue($"{name} was {value} and is {after[name]}");
    }

    [Theory]
    [InlineData("devicestatus")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task A_patch_is_refused_as_in_every_collection(string collection)
    {
        var id = await CreateAsync(collection, Document(collection));

        async Task ShouldAnswerAsync(string path, JsonObject patch, HttpStatusCode expected, string? message)
        {
            var (status, body, _) = await SendAsync(HttpMethod.Patch, $"{collection}/{path}", patch);
            (status, body["message"]?.GetValue<string>()).Should().Be((expected, message));
        }

        await ShouldAnswerAsync(id, [], HttpStatusCode.BadRequest, "Bad or missing request body");
        foreach (var (field, value) in new (string, JsonNode)[] { ("date", _at + 60_000), ("utcOffset", 60), ("isValid", false) })
        {
            await ShouldAnswerAsync(
                id, new JsonObject { [field] = value }, HttpStatusCode.BadRequest, $"Field {field} cannot be modified by the client");
        }

        (await SendAsync(HttpMethod.Patch, $"{collection}/{Guid.NewGuid().ToString("N")[..24]}", new JsonObject { ["x"] = 1 }))
            .Status.Should().Be(HttpStatusCode.NotFound);
        (await AuthenticatedClient.DeleteAsync($"/api/v3/{collection}/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAsync(HttpMethod.Patch, $"{collection}/{id}", new JsonObject { ["x"] = 1 })).Status.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task A_food_keeps_the_date_and_offset_it_was_sent_with()
    {
        var document = Document("food");
        document["date"] = DateTimeOffset.FromUnixTimeMilliseconds(_at / 1000 * 1000).ToOffset(TimeSpan.FromHours(2)).ToString("yyyy-MM-ddTHH:mm:sszzz");
        document.Remove("utcOffset");

        var id = await CreateAsync("food", document);

        var stored = await ReadAsync($"food/{id}");
        (stored["date"]!.GetValue<long>(), stored["utcOffset"]!.GetValue<int>()).Should().Be((_at / 1000 * 1000, 120));
        DateTimeOffset.Parse(stored["created_at"]!.GetValue<string>()).ToUnixTimeMilliseconds().Should().Be(_at / 1000 * 1000);
        (await ReadAsync($"food?date$eq={_at / 1000 * 1000}")).AsArray().Should().Contain(food => food!["identifier"]!.GetValue<string>() == id);

        document["date"] = _at + 60_000;
        document["utcOffset"] = 120;
        (await SendAsync(HttpMethod.Put, $"food/{id}", document)).Body["message"]!.GetValue<string>()
            .Should().Be("Field date cannot be modified by the client");
    }

    [Fact]
    public async Task An_entry_without_a_device_does_not_change_the_reading_of_one()
    {
        var id = await CreateAsync("entries", Document("entries"));
        var other = Document("entries", amount: 50);
        other.Remove("device");

        (await SendAsync(HttpMethod.Post, "entries", other)).Status.Should().Be(HttpStatusCode.OK);

        AmountOf("entries", await ReadAsync($"entries/{id}")).Should().Be(1);
    }

    [Fact]
    public async Task An_entry_stored_under_a_uuid_of_its_uploader_is_replaced_by_a_repeat_without_it()
    {
        var first = Document("entries");
        first["identifier"] = Guid.NewGuid().ToString();
        var id = await CreateAsync("entries", first);

        (await SendAsync(HttpMethod.Post, "entries", Document("entries", amount: 9))).Status.Should().Be(HttpStatusCode.OK);

        AmountOf("entries", await ReadAsync($"entries/{id}")).Should().Be(9);
    }

    private async Task PostV1TreatmentAsync(double insulin)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new
        {
            eventType = "Correction Bolus",
            insulin,
            created_at = DateTimeOffset.FromUnixTimeMilliseconds(_at).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        });
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task<double[]> DosesAsync() =>
    [
        .. (await ReadAsync($"treatments?date$eq={_at}")).AsArray().Select(dose => AmountOf("treatments", dose!)).Order(),
    ];

    [Theory]
    [InlineData(0)]
    [InlineData(60)]
    public async Task Another_dose_at_the_time_of_a_v1_dose_is_stored_beside_it(int utcOffset)
    {
        await PostV1TreatmentAsync(insulin: 2);
        var document = Document("treatments", amount: 0.5);
        document["utcOffset"] = utcOffset;

        await CreateAsync("treatments", document);

        (await DosesAsync()).Should().Equal(0.5, 2);
    }

    /// <summary>One of another zone is refused as a change of the dose, and is that dose when it is stored too.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(60)]
    public async Task The_same_dose_at_the_time_of_a_v1_dose_is_that_dose(int utcOffset)
    {
        await PostV1TreatmentAsync(insulin: 2);
        var document = Document("treatments", amount: 2);
        document["utcOffset"] = utcOffset;

        ((int)(await SendAsync(HttpMethod.Post, "treatments", document)).Status).Should().BeInRange(200, 201);

        (await DosesAsync()).Should().Equal(2);
    }

    [Fact]
    public async Task A_repeat_replaces_the_dose_of_its_uploader_before_one_that_names_none()
    {
        await CreateAsync("treatments", Document("treatments", amount: 1));
        await PostV1TreatmentAsync(insulin: 2);

        await SendAsync(HttpMethod.Post, "treatments", Document("treatments", amount: 3));

        (await DosesAsync()).Should().Equal(2, 3);
    }

    [Fact]
    public async Task A_repeat_without_an_event_type_replaces_the_dose()
    {
        var document = Document("treatments");
        document.Remove("eventType");
        await CreateAsync("treatments", document.DeepClone().AsObject());

        document["insulin"] = 1.5;
        (await SendAsync(HttpMethod.Post, "treatments", document)).Status.Should().Be(HttpStatusCode.OK);

        (await DosesAsync()).Should().Equal(1.5);
    }

    [Fact]
    public async Task A_settings_create_with_the_id_of_another_document_leaves_that_one()
    {
        var original = new JsonObject { ["date"] = _at, ["app"] = "it", ["identifier"] = _device, ["name"] = "a" };
        await CreateAsync("settings", original);
        var copy = (await ReadAsync($"settings/{_device}")).DeepClone().AsObject();
        copy["_id"].Should().NotBeNull();
        (copy["identifier"], copy["name"]) = ($"{_device}-copy", "b");
        foreach (var field in new[] { "srvCreated", "srvModified", "key" })
            copy.Remove(field);

        await CreateAsync("settings", copy);

        (await ReadAsync($"settings/{_device}"))["name"]!.GetValue<string>().Should().Be("a");
        (await ReadAsync($"settings/{_device}-copy"))["name"]!.GetValue<string>().Should().Be("b");
    }

    private async Task EraseAsync(string collection, string id) =>
        (await AuthenticatedClient.DeleteAsync($"/api/v3/{collection}/{id}?permanent=true")).StatusCode.Should().Be(HttpStatusCode.OK);

    /// <summary>Sends an erased document again by its id, each way a client can, and finds nothing stored.</summary>
    private async Task StaysErasedAsync(string collection, string id, JsonObject document)
    {
        document["identifier"] = id;
        (await SendAsync(HttpMethod.Put, $"{collection}/{id}", document)).Status.Should().Be(HttpStatusCode.NotFound);
        (await SendAsync(HttpMethod.Post, collection, document)).Status.Should().Be(HttpStatusCode.OK);
        (await AuthenticatedClient.GetAsync($"/api/v3/{collection}/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        if (collection != "food")
            (await OfThisDeviceAsync(collection)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("treatments", null)]
    [InlineData("entries", null)]
    [InlineData("devicestatus", null)]
    [InlineData("food", null)]
    [InlineData("treatments", "uuid")]
    [InlineData("entries", "uuid")]
    [InlineData("devicestatus", "uuid")]
    [InlineData("treatments", "text")]
    public async Task An_erased_document_does_not_come_back_by_an_id_of_it(string collection, string? uploaded)
    {
        var chosen = uploaded switch { null => null, "uuid" => Guid.NewGuid().ToString(), _ => $"client-{Guid.NewGuid():N}" };
        var document = Document(collection);
        if (chosen is not null)
            document["identifier"] = chosen;
        var id = await CreateAsync(collection, document);
        await EraseAsync(collection, id);

        await StaysErasedAsync(collection, id, Document(collection, amount: 2));
        if (chosen is not null)
            await StaysErasedAsync(collection, chosen, Document(collection, amount: 2));
    }

    [Fact]
    public async Task An_erased_dose_that_was_edited_does_not_come_back()
    {
        var id = await CreateAsync("treatments", Document("treatments"));
        (await SendAsync(HttpMethod.Patch, $"treatments/{id}", new JsonObject { ["insulin"] = 2 })).Status.Should().Be(HttpStatusCode.OK);
        await EraseAsync("treatments", id);

        await StaysErasedAsync("treatments", id, Document("treatments", amount: 2));
    }

    [Fact]
    public async Task An_erased_status_with_no_snapshot_does_not_come_back()
    {
        JsonObject Bare() => new() { ["date"] = _at, ["utcOffset"] = 0, ["app"] = "it", ["device"] = _device, ["note"] = "x" };
        var id = await CreateAsync("devicestatus", Bare());
        await EraseAsync("devicestatus", id);

        await StaysErasedAsync("devicestatus", id, Bare());
    }

    [Fact]
    public async Task An_erased_food_made_in_Nocturne_does_not_come_back()
    {
        var made = await AuthenticatedClient.PostAsJsonAsync("/api/v4/foods", new { name = _device, type = "food", carbs = 1, portion = 1, unit = "g" });
        made.IsSuccessStatusCode.Should().BeTrue(await made.Content.ReadAsStringAsync());
        var id = (await ReadAsync("food?limit=1000")).AsArray().Single(food => (string?)food!["name"] == _device)!["identifier"]!.GetValue<string>();
        await EraseAsync("food", id);

        await StaysErasedAsync("food", id, Document("food"));
        (await ReadAsync("food?limit=1000")).AsArray().Should().NotContain(food => (string?)food!["name"] == _device);
    }

    [Fact]
    public async Task A_food_erased_and_added_again_is_stored()
    {
        await EraseAsync("food", await CreateAsync("food", Document("food")));

        AmountOf("food", await ReadAsync($"food/{await CreateAsync("food", Document("food"))}")).Should().Be(1);
    }

    [Fact]
    public async Task A_dose_is_deleted_by_the_id_it_was_created_with()
    {
        var named = Document("treatments");
        named["identifier"] = Guid.NewGuid().ToString("N")[..24];
        await CreateAsync("treatments", named);

        named["isValid"] = false;
        await SendAsync(HttpMethod.Post, "treatments", named);

        (await OfThisDeviceAsync("treatments")).Should().BeEmpty();
    }

    /// <summary>The columns hold less of a name than an uploader may send.</summary>
    [Theory]
    [InlineData("treatments")]
    [InlineData("entries")]
    [InlineData("devicestatus")]
    public async Task A_document_of_an_uploader_with_a_very_long_name_is_replaced(string collection)
    {
        JsonObject Named(double amount)
        {
            var document = Document(collection, amount);
            (document["device"], document["app"]) = (_device + new string('d', 400), _device + new string('a', 400));
            return document;
        }

        var id = await CreateAsync(collection, Named(1));

        ShouldHaveReplaced(await SendAsync(HttpMethod.Post, collection, Named(2)), collection, id);
        AmountOf(collection, await ReadAsync($"{collection}/{id}")).Should().Be(2);
    }

    /// <summary>AAPS uploads the insulin and the carbs of one meal as two documents, and they can have one type and time.</summary>
    [Theory]
    [InlineData("insulin", "carbs")]
    [InlineData("carbs", "insulin")]
    [InlineData("insulin", "fat")]
    [InlineData("protein", "insulin")]
    public async Task The_insulin_and_the_carbs_of_a_meal_do_not_replace_each_other(string first, string second)
    {
        JsonObject Half(string field, double amount)
        {
            var half = Document("treatments");
            half.Remove("insulin");
            (half["eventType"], half[field]) = ("Meal Bolus", amount);
            return half;
        }

        await CreateAsync("treatments", Half(first, 4));
        await CreateAsync("treatments", Half(second, 5));
        (await SendAsync(HttpMethod.Post, "treatments", Half(first, 6))).Status.Should().Be(HttpStatusCode.OK);

        var served = await OfThisDeviceAsync("treatments");
        served.Select(half => (double?)half![first]).OfType<double>().Should().Equal(6);
        served.Select(half => (double?)half![second]).OfType<double>().Should().Equal(5);
    }

    /// <summary>Reads serve the carbs a person adds to an app's bolus with it, as one meal of that app.</summary>
    [Fact]
    public async Task The_carbs_of_an_app_do_not_replace_its_bolus_that_a_person_added_carbs_to()
    {
        var bolus = Document("treatments", amount: 4);
        bolus["eventType"] = "Meal Bolus";
        await CreateAsync("treatments", bolus);
        var stored = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v4/insulin/boluses?limit=1000"))!["data"]!.AsArray()
            .Single(dose => (string?)dose!["device"] == _device)!;
        await using var db = await OpenPostgresAsync();
        var (_, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            db, Fixture.TenantId, "Carer", [Scope.TreatmentsReadWrite, Scope.TreatmentsRead]);
        using var carer = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, token);
        var added = await carer.PostAsJsonAsync("/api/v4/nutrition/carbs", new
        {
            timestamp = stored["timestamp"]!.GetValue<string>(),
            carbs = 30,
            correlationId = stored["correlationId"]!.GetValue<string>(),
        });
        added.IsSuccessStatusCode.Should().BeTrue(await added.Content.ReadAsStringAsync());
        var meal = (await OfThisDeviceAsync("treatments")).Should().ContainSingle().Subject!;
        (meal["insulin"]!.GetValue<double>(), meal["carbs"]!.GetValue<double>()).Should().Be((4, 30));

        var carbs = Document("treatments");
        carbs.Remove("insulin");
        (carbs["eventType"], carbs["carbs"]) = ("Meal Bolus", 40);
        await CreateAsync("treatments", carbs);

        (await OfThisDeviceAsync("treatments")).Select(dose => (double?)dose!["insulin"]).OfType<double>().Should().Equal(4);

        bolus["insulin"] = 5;
        (await SendAsync(HttpMethod.Post, "treatments", bolus)).Status.Should().Be(HttpStatusCode.OK);

        (await ReadAsync($"treatments?date$eq={_at}")).AsArray().Select(dose => ((double?)dose!["insulin"], (double?)dose["carbs"]))
            .Should().BeEquivalentTo(new (double?, double?)[] { (5, 30), (null, 40) });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_dose_a_person_deleted_does_not_come_back_by_the_id_it_was_served_by(bool changed)
    {
        var id = await CreateAsync("treatments", Document("treatments"));
        (await AuthenticatedClient.DeleteAsync($"/api/v3/treatments/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var again = Document("treatments", amount: changed ? 2 : 1);
        again["identifier"] = id;

        (await SendAsync(HttpMethod.Post, "treatments", again)).Status.Should().Be(HttpStatusCode.OK);

        (await OfThisDeviceAsync("treatments")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Meal Bolus")]
    [InlineData("Bolus Wizard")]
    public async Task A_replace_that_takes_the_insulin_away_answers_the_id_the_carbs_are_served_by(string eventType)
    {
        var document = Document("treatments", amount: 2);
        (document["eventType"], document["carbs"]) = (eventType, 20);
        await CreateAsync("treatments", document);
        document.Remove("insulin");

        var (status, body, _) = await SendAsync(HttpMethod.Post, "treatments", document);

        status.Should().Be(HttpStatusCode.OK);
        var id = body["identifier"]!.GetValue<string>();
        (await ReadAsync($"treatments/{id}"))["carbs"]!.GetValue<double>().Should().Be(20);
        (await AuthenticatedClient.DeleteAsync($"/api/v3/treatments/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await OfThisDeviceAsync("treatments")).Should().BeEmpty();
    }

    /// <summary>An app that got no answer sends the meal again, not knowing that a person deleted a part of it since.</summary>
    [Theory]
    [InlineData("nutrition/carbs", "carbs", 40)]
    [InlineData("insulin/boluses", "insulin", 40)]
    [InlineData("nutrition/carbs", "carbs", 45)]
    [InlineData("insulin/boluses", "insulin", 45)]
    public async Task A_meal_sent_again_does_not_bring_back_the_part_a_person_deleted(string records, string field, int carbs)
    {
        JsonObject Meal(int grams)
        {
            var meal = Document("treatments", amount: 4);
            (meal["eventType"], meal["carbs"]) = ("Meal Bolus", grams);
            return meal;
        }

        async Task<string[]> IdsAsync() =>
            [.. JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v4/{records}?limit=1000"))!["data"]!.AsArray()
                .Where(record => (string?)record!["device"] == _device).Select(record => record!["id"]!.GetValue<string>())];

        await CreateAsync("treatments", Meal(40));
        var part = (await IdsAsync()).Should().ContainSingle().Subject;
        (await AuthenticatedClient.DeleteAsync($"/api/v4/{records}/{part}")).IsSuccessStatusCode.Should().BeTrue();

        await SendAsync(HttpMethod.Post, "treatments", Meal(carbs));

        (await IdsAsync()).Should().BeEmpty();
        (await OfThisDeviceAsync("treatments")).Should().OnlyContain(served => served![field] == null);
    }
}
