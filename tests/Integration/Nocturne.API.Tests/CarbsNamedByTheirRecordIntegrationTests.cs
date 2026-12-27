using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The carbs of a meal hold the legacy id of its bolus. An upload that names them by the id of their record never
/// reaches the bolus, whether they are stored or deleted.
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class CarbsNamedByTheirRecordIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Meal = "65a1b2c3d4e5f60718293a4b";

    private static readonly string[] Ways = ["v1 post", "v3 post", "v3 bulk", "socket"];

    private readonly string _at = DateTime.UtcNow.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    public static TheoryData<string, bool, string> Taken()
    {
        var cases = new TheoryData<string, bool, string>();
        foreach (var way in Ways)
        {
            foreach (var wholeUuid in new[] { false, true })
            {
                foreach (var by in new[] { "edit", "resend" })
                    cases.Add(way, wholeUuid, by);
            }
        }
        return cases;
    }

    public static TheoryData<string, bool> WaysAndIds()
    {
        var cases = new TheoryData<string, bool>();
        foreach (var way in Ways)
        {
            cases.Add(way, false);
            cases.Add(way, true);
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(Taken))]
    public async Task Carbs_sent_again_by_their_old_id_are_stored_beside_the_bolus_they_were_taken_from(
        string way, bool wholeUuid, string takenBy)
    {
        var id = NameOf(await StoreMealAsync(), wholeUuid);
        await TakeCarbsAsync(takenBy);
        (await ServedAsync()).Should().Equal((1, null));

        await SendAsync(way, Carbs(id, 10));
        (await ServedAsync()).Should().BeEquivalentTo(new (double?, double?)[] { (1, null), (null, 10) });

        await SendAsync(way, Carbs(id, 12));
        (await ServedAsync()).Should().BeEquivalentTo(new (double?, double?)[] { (1, null), (null, Replaces(way) ? 12 : 10) }, "the id names the carbs stored under it");
    }

    [Theory]
    [MemberData(nameof(WaysAndIds))]
    public async Task Carbs_a_person_deleted_stay_deleted_and_leave_the_bolus(string way, bool wholeUuid)
    {
        var carbs = await StoreMealAsync();
        (await AuthenticatedClient.DeleteAsync($"/api/v4/nutrition/carbs/{carbs}")).IsSuccessStatusCode.Should().BeTrue();

        await SendAsync(way, Carbs(NameOf(carbs, wholeUuid), 10), mayRefuse: true);

        (await ServedAsync()).Should().Equal((1, null));
    }

    /// <summary>The stored carbs a person deleted may be a later record than the one the id names.</summary>
    [Fact]
    public async Task Carbs_the_meal_got_back_and_a_person_deleted_stay_deleted()
    {
        var first = await StoreMealAsync();
        await TakeCarbsAsync("resend");
        var second = await StoreMealAsync();
        (await AuthenticatedClient.DeleteAsync($"/api/v4/nutrition/carbs/{second}")).IsSuccessStatusCode.Should().BeTrue();

        await SendAsync("v1 post", Carbs(NameOf(first, wholeUuid: false), 10));

        (await ServedAsync()).Should().Equal((1, null));
    }

    /// <summary>Carbs changed into a dose leave the rows a meal without its carbs leaves.</summary>
    [Theory]
    [InlineData("v1 post", false)]
    [InlineData("v1 post", true)]
    [InlineData("v3 bulk", false)]
    [InlineData("v3 bulk", true)]
    public async Task A_dose_that_was_carbs_before_counts_once_when_it_is_sent_again_by_their_id(string way, bool wholeUuid)
    {
        await SendAsync("v1 post", Carbs(Meal, 10));
        var id = NameOf(await CarbRowAsync(), wholeUuid);

        foreach (var insulin in new[] { 1, 1, 2 })
        {
            await SendAsync(way, Bolus(id, insulin));
            (await ServedAsync()).Should().Equal((insulin, null));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Insulin_sent_with_carbs_a_person_deleted_does_not_bring_them_back(bool wholeUuid)
    {
        var carbs = await StoreMealAsync();
        (await AuthenticatedClient.DeleteAsync($"/api/v4/nutrition/carbs/{carbs}")).IsSuccessStatusCode.Should().BeTrue();

        await SendAsync("v1 post", Bolus(NameOf(carbs, wholeUuid), 2, 10));

        (await ServedAsync()).Should().Equal((2, null));
    }

    [Fact]
    public async Task Carbs_with_no_bolus_that_were_taken_back_come_back_as_the_document_they_were()
    {
        await SendAsync("v1 post", Carbs(Meal, 10));
        var id = NameOf(await CarbRowAsync(), wholeUuid: false);
        var invalid = Carbs(Meal, 10);
        invalid["isValid"] = false;
        await SendAsync("v1 post", invalid);

        await SendAsync("v1 post", Carbs(id, 10));
        await SendAsync("v1 post", Carbs(Meal, 10));

        (await ServedAsync()).Should().Equal((null, 10));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_batch_with_the_bolus_and_its_former_carbs_stores_both(bool bolusFirst)
    {
        var carbs = Carbs(NameOf(await StoreMealAsync(), wholeUuid: false), 10);
        await TakeCarbsAsync("edit");
        var bolus = Bolus(Meal, 3);

        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", bolusFirst ? new JsonArray(bolus, carbs) : new JsonArray(carbs, bolus)))
            .IsSuccessStatusCode.Should().BeTrue();

        (await ServedAsync()).Should().BeEquivalentTo(new (double?, double?)[] { (3, null), (null, 10) });
    }

    [Theory]
    [MemberData(nameof(WaysAndIds))]
    public async Task Former_carbs_taken_back_by_their_old_id_leave_the_bolus(string way, bool wholeUuid)
    {
        var carbs = Carbs(NameOf(await StoreMealAsync(), wholeUuid), 10);
        await TakeCarbsAsync("edit");
        carbs["isValid"] = false;

        await SendAsync(way, carbs, mayRefuse: true);

        (await ServedAsync()).Should().Equal((1, null));
    }

    /// <summary>A meal entered in Nocturne has no legacy id.</summary>
    [Theory]
    [MemberData(nameof(WaysAndIds))]
    public async Task Carbs_of_a_meal_with_no_legacy_id_leave_its_bolus(string way, bool wholeUuid)
    {
        var carbs = await StoreMealAsync();
        await ExecuteAsync("UPDATE carb_intakes SET legacy_id = NULL; UPDATE boluses SET legacy_id = NULL");
        var sent = Carbs(NameOf(carbs, wholeUuid), 20);
        // v3 finds the meal by the id and may not change its type.
        sent["eventType"] = way == "v3 post" ? "Meal Bolus" : "Carb Correction";

        await SendAsync(way, sent);

        (await ServedAsync()).Should().Equal((1, Replaces(way) ? 20 : 10));
        (await CarbRowAsync()).Should().Be(carbs);
    }

    [Theory]
    [MemberData(nameof(WaysAndIds))]
    public async Task Carbs_a_person_deleted_from_a_meal_with_no_legacy_id_stay_deleted_and_leave_its_bolus(string way, bool wholeUuid)
    {
        var carbs = await StoreMealAsync();
        await ExecuteAsync("UPDATE carb_intakes SET legacy_id = NULL; UPDATE boluses SET legacy_id = NULL");
        (await AuthenticatedClient.DeleteAsync($"/api/v4/nutrition/carbs/{carbs}")).IsSuccessStatusCode.Should().BeTrue();

        await SendAsync(way, Carbs(NameOf(carbs, wholeUuid), 10), mayRefuse: true);

        (await ServedAsync()).Should().Equal((1, null));
    }

    [Theory]
    [MemberData(nameof(WaysAndIds))]
    public async Task Carbs_the_system_deleted_from_a_meal_with_no_legacy_id_are_stored_beside_its_bolus(string way, bool wholeUuid)
    {
        var carbs = await StoreMealAsync();
        await ExecuteAsync(
            "UPDATE carb_intakes SET legacy_id = NULL, deleted_at = now(), deleted_by_user = false; UPDATE boluses SET legacy_id = NULL");

        await SendAsync(way, Carbs(NameOf(carbs, wholeUuid), 10));

        (await ServedAsync()).Should().BeEquivalentTo(new (double?, double?)[] { (1, null), (null, 10) });
    }

    [Fact]
    public async Task Insulin_that_cannot_be_read_beside_carbs_a_person_deleted_is_told()
    {
        var carbs = await StoreMealAsync();
        (await AuthenticatedClient.DeleteAsync($"/api/v4/nutrition/carbs/{carbs}")).IsSuccessStatusCode.Should().BeTrue();
        var sent = Carbs(NameOf(carbs, wholeUuid: false), 10);
        sent["insulin"] = "abc";

        await SendAsync("v1 post", sent, mayRefuse: true);

        (await ServedAsync()).Should().Equal((1, null));
        (await RejectedAsync()).Should().Be(1, "the owner is told of the dose that was not stored");
    }

    [Fact]
    public async Task Insulin_that_cannot_be_read_is_refused_and_leaves_the_bolus()
    {
        var carbs = await StoreMealAsync();
        await TakeCarbsAsync("edit");
        var sent = Carbs(NameOf(carbs, wholeUuid: false), 0);
        sent.Remove("carbs");
        sent["insulin"] = "abc";

        await SendAsync("v1 post", sent, mayRefuse: true);

        (await ServedAsync()).Should().Equal((1, null));
    }

    [Theory]
    [MemberData(nameof(WaysAndIds))]
    public async Task Stored_carbs_served_apart_from_the_bolus_are_replaced_alone(string way, bool wholeUuid)
    {
        var carbs = await StoreMealAsync();
        await ExecuteAsync("UPDATE carb_intakes SET correlation_id = @group WHERE id = @id", ("group", Guid.CreateVersion7()), ("id", carbs));
        (await ServedAsync()).Should().BeEquivalentTo(new (double?, double?)[] { (1, null), (null, 10) });

        var sent = Carbs(NameOf(carbs, wholeUuid), 20);
        // A v3 write may not change the type, and the carbs keep that of the meal they were sent with.
        sent["eventType"] = "Meal Bolus";
        await SendAsync(way, sent);

        (await ServedAsync()).Should().BeEquivalentTo(new (double?, double?)[] { (1, null), (null, Replaces(way) ? 20 : 10) });
        (await CarbRowAsync()).Should().Be(carbs, "the stored record is written, not a second one beside it");
    }

    [Theory]
    [MemberData(nameof(WaysAndIds))]
    public async Task A_bolus_sent_again_by_its_own_id_is_replaced(string way, bool wholeUuid)
    {
        await StoreMealAsync();
        await TakeCarbsAsync("edit");
        var bolus = Guid.Parse((await V4Async("insulin/boluses")).Single()!["id"]!.GetValue<string>());

        if (way == "socket")
            await SocketAsync("dbUpdate", new JsonObject { ["_id"] = NameOf(bolus, wholeUuid), ["data"] = new JsonObject { ["insulin"] = 3 } });
        else
            await SendAsync(way, Bolus(NameOf(bolus, wholeUuid), 3));

        (await ServedAsync()).Should().Equal((3, null));
    }

    private static string NameOf(Guid row, bool wholeUuid) => wholeUuid ? row.ToString() : row.ToString("N")[..24];

    private JsonObject Bolus(string id, double insulin, double? carbs = null)
    {
        var treatment = new JsonObject
        {
            ["_id"] = id,
            ["eventType"] = "Meal Bolus",
            ["insulin"] = insulin,
            ["created_at"] = _at,
            ["enteredBy"] = "a test app",
        };
        if (carbs is not null)
            treatment["carbs"] = carbs;
        return treatment;
    }

    private JsonObject Carbs(string id, double carbs) => new()
    {
        ["_id"] = id,
        ["eventType"] = "Carb Correction",
        ["carbs"] = carbs,
        ["created_at"] = _at,
        ["enteredBy"] = "a test app",
    };

    /// <summary>A classic <c>dbAdd</c> stores nothing under an id that is stored already; the others replace that treatment.</summary>
    private static bool Replaces(string way) => way != "socket";

    /// <summary>Stores 1 U and 10 g as one document.</summary>
    /// <returns>The id of the record of its carbs.</returns>
    private async Task<Guid> StoreMealAsync()
    {
        await SendAsync("v1 post", Bolus(Meal, 1, 10));
        return await CarbRowAsync();
    }

    private async Task<long> RejectedAsync()
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        return await conn.ScalarAsync<long>("SELECT COUNT(*) FROM rejected_uploads WHERE tenant_id = @tenant", ("tenant", Fixture.TenantId));
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        await conn.ExecuteAsync(sql, parameters);
    }

    private async Task<Guid> CarbRowAsync() =>
        Guid.Parse((await V4Async("nutrition/carbs")).Should().ContainSingle().Subject!["id"]!.GetValue<string>());

    private async Task TakeCarbsAsync(string by)
    {
        if (by == "resend")
        {
            await SendAsync("v1 post", Bolus(Meal, 1));
            return;
        }

        var edited = Bolus(Meal, 1);
        edited["carbs"] = null;
        (await AuthenticatedClient.PutAsJsonAsync("/api/v1/treatments", edited)).IsSuccessStatusCode.Should().BeTrue();
    }

    private async Task SendAsync(string way, JsonObject treatment, bool mayRefuse = false)
    {
        var response = await (way switch
        {
            "v1 post" => AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new JsonArray(treatment.DeepClone())),
            "v3 post" => AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments", V3(treatment)),
            "v3 bulk" => AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments/bulk", new JsonArray(treatment.DeepClone())),
            _ => SocketAsync("dbAdd", new JsonObject { ["data"] = treatment.DeepClone() }),
        });
        if (!mayRefuse)
            response.IsSuccessStatusCode.Should().BeTrue("{0} answered {1}", way, await response.Content.ReadAsStringAsync());
        else
            ((int)response.StatusCode).Should().BeLessThan(500);
    }

    private Task<HttpResponseMessage> SocketAsync(string socketEvent, JsonObject message)
    {
        message["collection"] = "treatments";
        return AuthenticatedClient.PostAsJsonAsync(
            "/api/v4/legacy-socket", new JsonObject { ["event"] = socketEvent, ["message"] = message, ["authorized"] = true });
    }

    private static JsonObject V3(JsonObject treatment)
    {
        var document = treatment.DeepClone().AsObject();
        document["identifier"] = document["_id"]!.DeepClone();
        document.Remove("_id");
        document["app"] = "a test app";
        return document;
    }

    private async Task<List<(double? Insulin, double? Carbs)>> ServedAsync() =>
        [.. JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=50"))!.AsArray()
            .Select(t => (AmountOf(t!["insulin"]), AmountOf(t["carbs"])))];

    private static double? AmountOf(JsonNode? amount) => amount?.GetValue<double>() is > 0 and var given ? given : null;

    private async Task<JsonArray> V4Async(string route) =>
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v4/{route}"))!["data"]!.AsArray();
}
