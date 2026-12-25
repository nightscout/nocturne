using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An app and a pump report one dose, and the two records are one duplicate group: reads show the pump's record under
/// the id of the app's, which arrived first. An upload sent again, or taken back with <c>isValid: false</c>, is of the
/// record its own app stored. An edit is of the record the client saw.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class RepeatedUploadBesideCopyIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string App = DataSources.TidepoolConnector;
    private const string Pump = DataSources.MyLifeConnector;
    private const double AppAmount = 2.0;
    private const double PumpAmount = 2.05;
    private const double Changed = 2.5;

    private static readonly Dictionary<string, (string EventType, string Field, string Table, string Column)> Kinds = new()
    {
        ["bolus"] = ("Correction Bolus", "insulin", "boluses", "insulin"),
        ["carbs"] = ("Carb Correction", "carbs", "carb_intakes", "carbs"),
        ["tempBasal"] = ("Temp Basal", "absolute", "temp_basals", "rate"),
        ["target"] = ("Temporary Target", "targetTop", "state_spans", "(metadata->>'targetTop')::float8"),
    };

    private readonly DateTimeOffset _at = DateTimeOffset.UtcNow.AddMinutes(-20);

    private JsonObject Document(string kind, double amount, string? id, string app, int secondsLater = 0)
    {
        var at = _at.AddSeconds(secondsLater);
        var document = new JsonObject
        {
            ["eventType"] = Kinds[kind].EventType,
            [Kinds[kind].Field] = AmountOnWire(kind, amount),
            ["created_at"] = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["date"] = at.ToUnixTimeMilliseconds(),
            ["utcOffset"] = 0,
            ["app"] = app,
            ["device"] = app,
            ["enteredBy"] = app,
            ["data_source"] = app,
        };
        if (kind is "tempBasal" or "target")
            document["duration"] = 30;
        if (kind == "target")
            (document["targetBottom"], document["units"]) = (100, "mg/dl");
        if (id is not null)
            document["_id"] = id;
        return document;
    }

    /// <summary>A target is told apart by 10 mg/dL for each unit, and carbs by 10 g, so the copies of each kind still match.</summary>
    private static double AmountOnWire(string kind, double amount) => kind switch
    {
        "carbs" => amount * 10,
        "target" => 100 + amount * 10,
        _ => amount,
    };

    private static string NewId() => MongoObjectId.NewObjectId();

    private async Task<JsonNode> SendAsync(HttpMethod method, string path, JsonNode body, HttpStatusCode? expected = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        var response = await AuthenticatedClient.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (expected is { } status)
            response.StatusCode.Should().Be(status, text);
        else
            response.IsSuccessStatusCode.Should().BeTrue("{0} {1} answered {2}", method, path, text);
        return JsonNode.Parse(text)!;
    }

    private Task<JsonNode> PostV1Async(JsonObject document) =>
        SendAsync(HttpMethod.Post, "/api/v1/treatments", new JsonArray(document));

    private async Task<string> PostV3Async(JsonObject document, HttpStatusCode expected)
    {
        if (document["_id"] is { } id)
        {
            document.Remove("_id");
            document["identifier"] = id.DeepClone();
        }

        return (await SendAsync(HttpMethod.Post, "/api/v3/treatments", document, expected))["identifier"]!.GetValue<string>();
    }

    private async Task<string> SocketAsync(string id, JsonObject data) =>
        (await SendAsync(HttpMethod.Post, "/api/v4/legacy-socket", new JsonObject
        {
            ["event"] = "dbUpdate",
            ["message"] = new JsonObject { ["collection"] = "treatments", ["_id"] = id, ["data"] = data },
            ["authorized"] = true,
        })).ToJsonString();

    /// <summary>The app's record, then the pump's a few seconds later, which reads show in its place.</summary>
    private async Task<(string AppId, string PumpId, string Answered)> StoreBothAsync(string kind, int secondsLater = 5)
    {
        var (appId, pumpId) = (NewId(), NewId());
        var answered = await PostV3Async(Document(kind, AppAmount, appId, App), HttpStatusCode.Created);
        await PostV1Async(Document(kind, PumpAmount, pumpId, Pump, secondsLater));

        (await StoredAsync(kind)).Should().Equal((App, AppAmount), (Pump, PumpAmount));
        await ShouldShowAsync(kind, PumpAmount);
        MongoObjectId.Coerce((await ServedAsync()).Single()!["_id"]!.GetValue<string>()).Should().Be(
            await ServedIdOfAsync(kind, appId), "the app's record arrived first");
        return (appId, pumpId, answered);
    }

    private async Task<string> ServedIdOfAsync(string kind, string legacyId) =>
        kind == "tempBasal" ? legacyId : MongoObjectId.FromGuid(await RowAsync(kind, legacyId));

    private async Task<Guid> RowAsync(string kind, string legacyId) =>
        (await ColumnAsync<Guid>($"SELECT id FROM {Kinds[kind].Table} WHERE {(kind == "target" ? "original_id" : "legacy_id")} = @key", legacyId)).Should().ContainSingle().Subject;

    private async Task<string> IdAsync(string kind, string legacyId, string form) => form switch
    {
        "sent" => legacyId,
        "served" => MongoObjectId.FromGuid(await RowAsync(kind, legacyId)),
        _ => (await RowAsync(kind, legacyId)).ToString(),
    };

    /// <summary>The live rows, by the amounts the tests write.</summary>
    private async Task<List<(string Source, double Amount)>> StoredAsync(string kind)
    {
        var (_, _, table, column) = Kinds[kind];
        var source = kind == "target" ? "source" : "data_source";
        await using var conn = await TenantConnectionAsync();
        var rows = await conn.QueryAsync(
            $"SELECT {source}, {column} FROM {table} WHERE tenant_id = @key AND deleted_at IS NULL ORDER BY {source} DESC, {column}",
            r => (r.GetString(0), Convert.ToDouble(r.GetValue(1))), ("key", Fixture.TenantId));
        return [.. rows.Select(r => (r.Item1, kind switch
        {
            "carbs" => r.Item2 / 10,
            "target" => (r.Item2 - 100) / 10,
            _ => r.Item2,
        }))];
    }

    private async Task<JsonArray> ServedAsync() =>
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=100"))!.AsArray();

    private async Task ShouldShowAsync(string kind, double amount) =>
        (await ServedAsync()).Should().ContainSingle()
            .Which![Kinds[kind].Field]!.GetValue<double>().Should().BeApproximately(AmountOnWire(kind, amount), 0.0001);

    public static TheoryData<string, string, string> Repeats()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var kind in Kinds.Keys)
        {
            foreach (var form in new[] { "sent", "served", "uuid" })
                data.Add(kind, "v3", form);
            foreach (var form in new[] { "sent", "served" })
                data.Add(kind, "v1", form);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task An_upload_sent_again_changes_the_record_of_its_app_alone(string kind, string version, string form)
    {
        var (appId, _, answered) = await StoreBothAsync(kind);
        var repeat = Document(kind, Changed, await IdAsync(kind, appId, form), App);

        var again = version == "v3"
            ? await PostV3Async(repeat, HttpStatusCode.OK)
            : MongoObjectId.Coerce((await PostV1Async(repeat))[0]!["_id"]!.GetValue<string>());

        again.Should().Be(answered, "the app holds its own record under the id the first upload was answered with");
        (await StoredAsync(kind)).Should().Equal((App, Changed), (Pump, PumpAmount));
        await ShouldShowAsync(kind, PumpAmount);
    }

    [Theory]
    [InlineData("bolus")]
    [InlineData("carbs")]
    [InlineData("tempBasal")]
    [InlineData("target")]
    public async Task The_record_reads_show_is_changed_by_a_repeat_of_its_own_app_and_answered_with_its_own_id(string kind)
    {
        var (appId, pumpId, _) = await StoreBothAsync(kind);

        var again = await PostV3Async(Document(kind, Changed, pumpId, Pump, secondsLater: 5), HttpStatusCode.OK);

        again.Should().Be(await ServedIdOfAsync(kind, pumpId)).And.NotBe(await ServedIdOfAsync(kind, appId));
        (await StoredAsync(kind)).Should().Equal((App, AppAmount), (Pump, Changed));
        await ShouldShowAsync(kind, Changed);
    }

    /// <summary>The group is served under the id of the pump's record, which reads show, so no list has the id of the app's.</summary>
    [Theory]
    [InlineData("bolus")]
    [InlineData("carbs")]
    [InlineData("tempBasal")]
    [InlineData("target")]
    public async Task A_hidden_record_that_does_not_name_its_group_is_changed_by_its_repeat(string kind)
    {
        var (appId, pumpId) = (NewId(), NewId());
        await PostV1Async(Document(kind, PumpAmount, pumpId, Pump, secondsLater: 5));
        var answered = await PostV3Async(Document(kind, AppAmount, appId, App), HttpStatusCode.Created);

        var again = await PostV3Async(Document(kind, Changed, await IdAsync(kind, appId, "served"), App), HttpStatusCode.OK);

        again.Should().Be(answered);
        (await StoredAsync(kind)).Should().Equal((App, Changed), (Pump, PumpAmount));
        await ShouldShowAsync(kind, PumpAmount);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    public async Task A_repeat_by_the_served_id_of_a_record_with_no_legacy_id_adds_no_dose(string version)
    {
        var (appId, _, _) = await StoreBothAsync("bolus");
        var served = await IdAsync("bolus", appId, "served");
        await ExecuteAsync("UPDATE boluses SET legacy_id = NULL WHERE legacy_id = @key", appId);
        var repeat = Document("bolus", Changed, served, App);

        if (version == "v3")
            (await PostV3Async(repeat, HttpStatusCode.OK)).Should().Be(served);
        else
            await PostV1Async(repeat);

        (await StoredAsync("bolus")).Should().Equal((App, Changed), (Pump, PumpAmount));
        await ShouldShowAsync("bolus", PumpAmount);
    }

    public static TheoryData<string, string, string> TakenBack()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var kind in Kinds.Keys)
        {
            foreach (var write in new[] { "v1 post", "v3 post", "v1 put", "dbUpdate" })
            {
                data.Add(kind, write, "sent");
                data.Add(kind, write, "served");
            }

            data.Add(kind, "v1 put", "uuid");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(TakenBack))]
    public async Task An_upload_taken_back_deletes_the_record_of_its_app_and_leaves_the_other(string kind, string write, string form)
    {
        var (appId, _, _) = await StoreBothAsync(kind);

        await TakeBackAsync(kind, write, await IdAsync(kind, appId, form));

        (await StoredAsync(kind)).Should().Equal((Pump, PumpAmount));
        await ShouldShowAsync(kind, PumpAmount);
    }

    /// <summary>No read shows the app's record, and no list has its id: its app alone holds it.</summary>
    [Theory]
    [InlineData("bolus", "dbUpdate")]
    [InlineData("bolus", "v1 put")]
    [InlineData("bolus", "v1 post")]
    [InlineData("tempBasal", "dbUpdate")]
    [InlineData("target", "dbUpdate")]
    [InlineData("target", "v1 put")]
    [InlineData("target", "v1 post")]
    public async Task A_hidden_record_that_does_not_name_its_group_can_be_taken_back(string kind, string write)
    {
        await PostV1Async(Document(kind, PumpAmount, NewId(), Pump, secondsLater: 5));
        var answered = await PostV3Async(Document(kind, AppAmount, NewId(), App), HttpStatusCode.Created);

        await TakeBackAsync(kind, write, answered);

        (await StoredAsync(kind)).Should().Equal((Pump, PumpAmount));
        await ShouldShowAsync(kind, PumpAmount);
    }

    /// <summary>The record taken back is the one reads show, and the other source's was hidden behind it.</summary>
    [Theory]
    [InlineData("bolus", "dbUpdate")]
    [InlineData("bolus", "v1 put")]
    [InlineData("carbs", "dbUpdate")]
    [InlineData("tempBasal", "dbUpdate")]
    [InlineData("target", "dbUpdate")]
    public async Task The_record_reads_show_can_be_taken_back_and_leaves_the_other(string kind, string write)
    {
        var (_, pumpId, _) = await StoreBothAsync(kind);

        await TakeBackAsync(kind, write, pumpId);

        (await StoredAsync(kind)).Should().Equal((App, AppAmount));
        await ShouldShowAsync(kind, AppAmount);
    }

    /// <summary>The socket's change is how a person deletes in AAPS, so an upload AAPS sends later does not undo it.</summary>
    [Fact]
    public async Task An_upload_a_person_took_back_through_the_socket_does_not_come_back()
    {
        var (appId, _, _) = await StoreBothAsync("bolus");
        await TakeBackAsync("bolus", "dbUpdate", appId);

        await PostV1Async(Document("bolus", AppAmount, appId, App));

        (await StoredAsync("bolus")).Should().Equal((Pump, PumpAmount));
    }

    /// <summary>The app stored its report twice, so what it takes back is not served from its second record.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_target_its_app_stored_twice_is_taken_back_whole(bool besideThePump)
    {
        var id = NewId();
        await PostV1Async(Document("target", AppAmount, id, App));
        await PostV1Async(Document("target", AppAmount, NewId(), App));
        if (besideThePump)
            await PostV1Async(Document("target", PumpAmount, NewId(), Pump, secondsLater: 5));
        (await StoredAsync("target")).Should().HaveCount(besideThePump ? 3 : 2);
        (await ServedAsync()).Should().ContainSingle();

        await TakeBackAsync("target", "dbUpdate", id);

        (await StoredAsync("target")).Should().Equal(besideThePump ? [(Pump, PumpAmount)] : []);
        (await ServedAsync()).Should().HaveCount(besideThePump ? 1 : 0);
    }

    /// <summary>The second record of the carbs was sent with a bolus, whose legacy id it has.</summary>
    [Fact]
    public async Task Carbs_taken_back_leave_the_bolus_their_second_record_was_sent_with()
    {
        var (id, second) = (NewId(), NewId());
        await PostV1Async(Document("carbs", AppAmount, id, App));
        var meal = Document("bolus", AppAmount, second, App, secondsLater: 2);
        (meal["eventType"], meal["carbs"]) = ("Meal Bolus", 20);
        await PostV1Async(meal);
        await PostV1Async(Document("carbs", PumpAmount, NewId(), Pump, secondsLater: 5));
        (await ColumnAsync<Guid>(
            "SELECT DISTINCT canonical_id FROM linked_records WHERE tenant_id = @key AND record_type = 'carbintake'", Fixture.TenantId))
            .Should().ContainSingle("the three records are one group");

        await TakeBackAsync("carbs", "dbUpdate", id);

        (await StoredAsync("carbs")).Should().Equal((Pump, PumpAmount));
        (await StoredAsync("bolus")).Should().Equal((App, AppAmount));
    }

    [Theory]
    [InlineData("bolus")]
    [InlineData("carbs")]
    [InlineData("tempBasal")]
    [InlineData("target")]
    public async Task A_shown_record_sent_again_through_v1_without_an_id_is_answered_with_its_own_id(string kind)
    {
        await PostV1Async(Document(kind, AppAmount, NewId(), App));
        var first = await PostV1Async(Document(kind, PumpAmount, id: null, Pump, secondsLater: 5));
        await ShouldShowAsync(kind, PumpAmount);
        var again = Document(kind, PumpAmount, id: null, Pump, secondsLater: 5);
        again["notes"] = "sent again";

        var answer = await PostV1Async(again);

        answer[0]!["_id"]!.GetValue<string>().Should().Be(first[0]!["_id"]!.GetValue<string>());
        (await StoredAsync(kind)).Should().Equal((App, AppAmount), (Pump, PumpAmount));
    }

    [Theory]
    [InlineData(1, AppAmount)]
    [InlineData(5, PumpAmount)]
    public async Task A_dbAdd_sent_again_without_an_id_adds_no_dose_and_leaves_the_other_record(int secondsLater, double pump)
    {
        await AddAsync();
        await PostV1Async(Document("bolus", pump, NewId(), Pump, secondsLater));
        await ShouldShowAsync("bolus", pump);

        await AddAsync();

        (await StoredAsync("bolus")).Should().Equal((App, AppAmount), (Pump, pump));
        (await ColumnAsync<DateTime>("SELECT timestamp FROM boluses WHERE data_source = @key AND deleted_at IS NULL", Pump))
            .Should().ContainSingle().Which.Should().BeCloseTo(_at.UtcDateTime.AddSeconds(secondsLater), TimeSpan.FromMilliseconds(2));

        Task AddAsync() => SendAsync(HttpMethod.Post, "/api/v4/legacy-socket", new JsonObject
        {
            ["event"] = "dbAdd",
            ["message"] = new JsonObject { ["collection"] = "treatments", ["data"] = Document("bolus", AppAmount, id: null, App) },
            ["authorized"] = true,
        });
    }

    [Theory]
    [InlineData("repeat")]
    [InlineData("take back")]
    public async Task A_group_of_three_changes_only_in_the_record_named(string write)
    {
        var (appId, _, _) = await StoreBothAsync("bolus");
        await PostV1Async(Document("bolus", PumpAmount, NewId(), DataSources.AndroidAps, secondsLater: 8));
        await ShouldShowAsync("bolus", PumpAmount);

        if (write == "repeat")
            await PostV3Async(Document("bolus", Changed, appId, App), HttpStatusCode.OK);
        else
            await TakeBackAsync("bolus", "dbUpdate", appId);

        var others = (await StoredAsync("bolus")).Where(row => row.Source != App);
        others.Should().BeEquivalentTo([(Pump, PumpAmount), (DataSources.AndroidAps, PumpAmount)]);
        (await StoredAsync("bolus")).Where(row => row.Source == App).Should().HaveCount(write == "repeat" ? 1 : 0);
        await ShouldShowAsync("bolus", PumpAmount);
    }

    /// <summary>
    /// Other carbs of the meal are the ones served with its bolus, so these are served apart, while upstream holds them and
    /// the bolus as one document. That document is not deleted with them.
    /// </summary>
    [Fact]
    public async Task Carbs_served_apart_that_are_taken_back_leave_the_document_of_their_bolus_upstream()
    {
        var id = NewId();
        var meal = Document("bolus", AppAmount, id, App);
        (meal["eventType"], meal["carbs"]) = ("Meal Bolus", 20);
        await PostV1Async(meal);
        await ExecuteAsync(
            """
            INSERT INTO carb_intakes (id, tenant_id, legacy_id, data_source, correlation_id, carbs, "timestamp")
            SELECT gen_random_uuid(), tenant_id, 'other-carbs', data_source, correlation_id, 50, "timestamp" FROM boluses WHERE legacy_id = @key
            """, id);
        await PostV1Async(Document("carbs", PumpAmount, NewId(), Pump, secondsLater: 5));
        await ExecuteAsync("UPDATE carb_intakes SET write_back_sent_fingerprint = 'sent' WHERE legacy_id = @key", id);
        await ExecuteAsync("UPDATE boluses SET write_back_sent_fingerprint = 'sent' WHERE legacy_id = @key", id);
        var upstream = new Mock<ITreatmentUpstreamDeletion>();

        var served = await IdAsync("carbs", id, "served");
        (await WithTenantScopeAsync(sp =>
            ActivatorUtilities.CreateInstance<TreatmentService>(sp, upstream.Object).TakeBackTreatmentAsync(served))).Should().BeTrue();

        (await ColumnAsync<double>("SELECT carbs FROM carb_intakes WHERE legacy_id = @key AND deleted_at IS NULL", id)).Should().BeEmpty();
        (await StoredAsync("bolus")).Should().Equal((App, AppAmount));
        upstream.VerifyNoOtherCalls();
    }

    /// <summary>A delete is of the dose, and not of one source's report of it.</summary>
    [Fact]
    public async Task A_delete_by_the_served_id_takes_both_records()
    {
        var (appId, _, _) = await StoreBothAsync("bolus");

        (await AuthenticatedClient.DeleteAsync($"/api/v3/treatments/{await IdAsync("bolus", appId, "served")}"))
            .IsSuccessStatusCode.Should().BeTrue();

        (await StoredAsync("bolus")).Should().BeEmpty();
    }

    private Task TakeBackAsync(string kind, string write, string id)
    {
        var invalid = Document(kind, AppAmount, id, App);
        invalid["isValid"] = false;
        return write switch
        {
            "dbUpdate" => SocketAsync(id, new JsonObject { ["isValid"] = false }),
            "v3 post" => PostV3Async(invalid, HttpStatusCode.OK),
            "v1 post" => PostV1Async(invalid),
            _ => SendAsync(HttpMethod.Put, "/api/v1/treatments", invalid),
        };
    }

    [Theory]
    [InlineData("bolus", "v1 put")]
    [InlineData("bolus", "v3 put")]
    [InlineData("bolus", "patch")]
    [InlineData("bolus", "dbUpdate")]
    [InlineData("carbs", "v1 put")]
    [InlineData("carbs", "patch")]
    [InlineData("tempBasal", "v1 put")]
    [InlineData("tempBasal", "patch")]
    [InlineData("target", "v1 put")]
    [InlineData("target", "patch")]
    public async Task An_edit_by_the_served_id_changes_the_record_reads_show(string kind, string write)
    {
        var (appId, _, _) = await StoreBothAsync(kind, secondsLater: 0);
        var id = await ServedIdOfAsync(kind, appId);
        var change = new JsonObject { [Kinds[kind].Field] = AmountOnWire(kind, Changed) };

        var edited = Document(kind, Changed, id, Pump);
        if (write == "patch")
            await SendAsync(HttpMethod.Patch, $"/api/v3/treatments/{id}", change);
        else if (write == "dbUpdate")
            await SocketAsync(id, change);
        else if (write == "v1 put")
            await SendAsync(HttpMethod.Put, "/api/v1/treatments", edited);
        else
        {
            edited.Remove("_id");
            await SendAsync(HttpMethod.Put, $"/api/v3/treatments/{id}", edited);
        }

        (await StoredAsync(kind)).Should().Equal((App, AppAmount), (Pump, Changed));
        await ShouldShowAsync(kind, Changed);
    }

    /// <summary>An upload that names no record is matched by its time and type, and here also by its app.</summary>
    [Theory]
    [InlineData("v1", 0)]
    [InlineData("v1", 5)]
    [InlineData("v3", 0)]
    [InlineData("v3", 5)]
    public async Task An_upload_without_an_id_sent_again_changes_the_record_of_its_app_alone(string version, int secondsLater)
    {
        var first = Document("bolus", AppAmount, id: null, App);
        await SendFirstAsync(first);
        await PostV1Async(Document("bolus", secondsLater == 0 ? AppAmount : PumpAmount, NewId(), Pump, secondsLater));
        var pump = secondsLater == 0 ? AppAmount : PumpAmount;
        (await StoredAsync("bolus")).Should().Equal((App, AppAmount), (Pump, pump));
        await ShouldShowAsync("bolus", pump);

        // Without an id, v1 tells a repeat from another dose by its amount, and v3 by its app.
        var repeat = Document("bolus", version == "v1" ? AppAmount : Changed, id: null, App);
        repeat["notes"] = "sent again";
        if (version == "v1")
            await PostV1Async(repeat);
        else
            await PostV3Async(repeat, HttpStatusCode.OK);

        (await StoredAsync("bolus")).Should().Equal((App, version == "v1" ? AppAmount : Changed), (Pump, pump));
        (await ColumnAsync<string>("SELECT device FROM boluses WHERE data_source = @key AND deleted_at IS NULL", Pump)).Should().Equal(Pump);

        Task SendFirstAsync(JsonObject document) =>
            version == "v1" ? PostV1Async(document) : PostV3Async(document, HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("carbs")]
    [InlineData("tempBasal")]
    [InlineData("target")]
    public async Task An_upload_of_another_kind_without_an_id_changes_the_record_of_its_app_alone(string kind)
    {
        await PostV3Async(Document(kind, AppAmount, id: null, App), HttpStatusCode.Created);
        await PostV1Async(Document(kind, PumpAmount, NewId(), Pump, secondsLater: 5));
        await ShouldShowAsync(kind, PumpAmount);

        await PostV3Async(Document(kind, Changed, id: null, App), HttpStatusCode.OK);

        (await StoredAsync(kind)).Should().Equal((App, Changed), (Pump, PumpAmount));
        await ShouldShowAsync(kind, PumpAmount);
    }

    /// <summary>The pump's own upload names no record either, and is the one reads show, under the id of the other.</summary>
    [Theory]
    [InlineData(Pump)]
    [InlineData("another author")]
    public async Task A_shown_record_uploaded_without_an_id_is_changed_by_its_repeat(string author)
    {
        await PostV3Async(Document("bolus", AppAmount, NewId(), App), HttpStatusCode.Created);
        await PostV3Async(Document("bolus", PumpAmount, id: null, Pump, secondsLater: 5), HttpStatusCode.Created);
        await ShouldShowAsync("bolus", PumpAmount);

        var repeat = Document("bolus", Changed, id: null, Pump, secondsLater: 5);
        repeat["enteredBy"] = author;
        await PostV3Async(repeat, HttpStatusCode.OK);

        (await StoredAsync("bolus")).Should().Equal((App, AppAmount), (Pump, Changed));
    }

    /// <summary>The bolus of the app's meal is hidden behind the pump's, and its carbs are shown.</summary>
    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    public async Task A_meal_sent_again_changes_its_own_bolus_and_carbs(string version)
    {
        var id = NewId();
        await PostV3Async(Meal(AppAmount, 30), HttpStatusCode.Created);
        await PostV1Async(Document("bolus", PumpAmount, NewId(), Pump, secondsLater: 5));

        if (version == "v3")
            await PostV3Async(Meal(Changed, 40), HttpStatusCode.OK);
        else
            await PostV1Async(Meal(Changed, 40));

        (await StoredAsync("bolus")).Should().Equal((App, Changed), (Pump, PumpAmount));
        (await StoredAsync("carbs")).Should().Equal((App, 4));
        var served = await ServedAsync();
        served.Sum(t => t!["insulin"]?.GetValue<double>() ?? 0).Should().BeApproximately(PumpAmount, 0.0001);
        served.Sum(t => t!["carbs"]?.GetValue<double>() ?? 0).Should().Be(40);

        JsonObject Meal(double insulin, double carbs)
        {
            var meal = Document("bolus", insulin, id, App);
            (meal["eventType"], meal["carbs"]) = ("Meal Bolus", carbs);
            return meal;
        }
    }

    private async Task<List<T>> ColumnAsync<T>(string sql, object key)
    {
        await using var conn = await TenantConnectionAsync();
        return await conn.QueryAsync(sql, reader => reader.GetFieldValue<T>(0), ("key", key));
    }

    private async Task ExecuteAsync(string sql, object key)
    {
        await using var conn = await TenantConnectionAsync();
        await conn.ExecuteAsync(sql, ("key", key));
    }

    private async Task<NpgsqlConnection> TenantConnectionAsync()
    {
        var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        return conn;
    }
}
