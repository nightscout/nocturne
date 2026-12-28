using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// One Bolus Wizard reads back as one treatment, as Nightscout serves it. It is stored as a bolus, a carb intake and a
/// calculation, and a calculation served beside its dose has a client count the carbs twice.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class BolusWizardIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Id = "6a1f0000000000000000b001";

    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-40);

    private static string Iso(DateTimeOffset at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static readonly object Wizard = new
    {
        _id = Id,
        eventType = "Bolus Wizard",
        insulin = 1.1,
        carbs = 10,
        CR = 9,
        notes = "lunch",
        created_at = Iso(At),
        enteredBy = "caregiver",
        boluscalc = new { cob = 4.5, foods = new[] { new { name = "bread", carbs = 10 } }, othercorrection = 0 },
    };

    private async Task<JsonObject> UploadAsync(object treatment)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", treatment);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray().Single()!.AsObject();
    }

    private async Task<List<JsonObject>> ReadAsync(string path)
    {
        var response = await AuthenticatedClient.GetAsync(path);
        response.IsSuccessStatusCode.Should().BeTrue($"{path} answered {response.StatusCode}");
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        if (body is JsonObject one && !one.ContainsKey("result"))
            return [one];

        var rows = body is JsonObject envelope ? envelope["result"]! : body;
        return [.. rows.AsArray().Select(row => row!.AsObject())];
    }

    private static void BeTheUpload(JsonObject served)
    {
        served["eventType"]!.GetValue<string>().Should().Be("Bolus Wizard");
        served["insulin"]!.GetValue<double>().Should().Be(1.1);
        served["carbs"]!.GetValue<double>().Should().Be(10);
        served["CR"]!.GetValue<double>().Should().Be(9);
        served["notes"]!.GetValue<string>().Should().Be("lunch");
        JsonNode.DeepEquals(served["boluscalc"], JsonSerializer.SerializeToNode(
            new { cob = 4.5, foods = new[] { new { name = "bread", carbs = 10 } }, othercorrection = 0 })).Should().BeTrue();
    }

    /// <summary>A client may have read the calculation before its meal was stored, and hold it under its own id.</summary>
    [Theory]
    [InlineData("patch the meal", 1, 1)]
    [InlineData("put the meal", 1, 1)]
    [InlineData("put the calculation", 1, 1)]
    [InlineData("post the calculation", 1, 1)]
    [InlineData("delete the calculation", 1, 0)]
    [InlineData("delete the meal", 0, 0)]
    public async Task A_write_of_a_v4_meal_or_of_its_calculation_leaves_the_other(string write, int doses, int calculations)
    {
        async Task<JsonNode> SendAsync(HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
            var response = await AuthenticatedClient.SendAsync(request);
            var answer = await response.Content.ReadAsStringAsync();
            response.IsSuccessStatusCode.Should().BeTrue(answer);
            return answer.Length == 0 ? new JsonObject() : JsonNode.Parse(answer)!;
        }

        var row = (await SendAsync(HttpMethod.Post, "/api/v4/insulin/calculations", new { timestamp = At, carbInput = 30, bloodGlucoseInput = 180 }))["id"]!.GetValue<Guid>();
        await SendAsync(HttpMethod.Post, "/api/v4/nutrition/meals", new { timestamp = At, insulin = 2, carbs = 30, bolusCalculationId = row });
        var meal = (await ReadAsync("/api/v1/treatments.json?count=10")).Should().ContainSingle().Subject["_id"]!.GetValue<string>();
        var calculation = MongoObjectId.FromGuid(row);
        var wizard = new { _id = calculation, eventType = "Bolus Wizard", bloodGlucoseInput = 170, created_at = Iso(At) };

        await (write switch
        {
            "patch the meal" => SendAsync(HttpMethod.Patch, $"/api/v3/treatments/{meal}", new { notes = "synthetic text" }),
            "put the meal" => SendAsync(HttpMethod.Put, "/api/v1/treatments", new { _id = meal, eventType = "Meal Bolus", insulin = 2, carbs = 35, created_at = Iso(At) }),
            "put the calculation" => SendAsync(HttpMethod.Put, "/api/v1/treatments", wizard),
            "post the calculation" => SendAsync(HttpMethod.Post, "/api/v1/treatments", new[] { wizard }),
            "delete the calculation" => SendAsync(HttpMethod.Delete, $"/api/v1/treatments/{calculation}"),
            _ => SendAsync(HttpMethod.Delete, $"/api/v1/treatments/{meal}"),
        });

        async Task<int> CountAsync(string route) => (await SendAsync(HttpMethod.Get, $"/api/v4/{route}"))["data"]!.AsArray().Count;
        (await CountAsync("insulin/boluses")).Should().Be(doses);
        (await CountAsync("nutrition/carbs")).Should().Be(doses);
        (await CountAsync("insulin/calculations")).Should().Be(calculations);
        (await ReadAsync("/api/v1/treatments.json?count=10")).Should().HaveCount(doses);
    }

    /// <summary>A calculation is stored through V4 before its dose, and names no group. The dose names it.</summary>
    [Theory]
    [InlineData("meal")]
    [InlineData("bolus")]
    [InlineData("bulk")]
    [InlineData("edited bolus")]
    public async Task A_calculation_that_a_v4_dose_names_is_served_with_it(string write)
    {
        async Task<JsonNode> SendAsync(HttpMethod method, string path, object body)
        {
            using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
            var response = await AuthenticatedClient.SendAsync(request);
            var answer = await response.Content.ReadAsStringAsync();
            response.IsSuccessStatusCode.Should().BeTrue(answer);
            return JsonNode.Parse(answer)!;
        }

        var calculation = (await SendAsync(HttpMethod.Post, "/api/v4/insulin/calculations", new
        {
            timestamp = At,
            carbInput = 30,
            bloodGlucoseInput = 180,
            dataSource = "a-v4-client",
        }))["id"]!.GetValue<Guid>();
        (await ReadAsync("/api/v1/treatments.json?count=10")).Should().ContainSingle("no dose names it yet");
        object Dose(Guid? named) => new { timestamp = At, insulin = 2, bolusCalculationId = named, dataSource = "a-v4-client" };

        switch (write)
        {
            case "meal":
                await SendAsync(HttpMethod.Post, "/api/v4/nutrition/meals", new
                {
                    timestamp = At,
                    insulin = 2,
                    carbs = 30,
                    bolusCalculationId = calculation,
                    dataSource = "a-v4-client",
                });
                break;
            case "bolus":
                await SendAsync(HttpMethod.Post, "/api/v4/insulin/boluses", Dose(calculation));
                break;
            case "bulk":
                await SendAsync(HttpMethod.Post, "/api/v4/insulin/boluses/bulk", new[] { Dose(calculation) });
                break;
            default:
                var bolus = (await SendAsync(HttpMethod.Post, "/api/v4/insulin/boluses", Dose(null)))["id"]!.GetValue<Guid>();
                (await ReadAsync("/api/v1/treatments.json?count=10")).Should().HaveCount(2);
                await SendAsync(HttpMethod.Put, $"/api/v4/insulin/boluses/{bolus}", Dose(calculation));
                break;
        }

        foreach (var path in new[] { "/api/v1/treatments.json?count=10", "/api/v3/treatments" })
        {
            var served = (await ReadAsync(path)).Should().ContainSingle(path).Subject;
            served["insulin"]!.GetValue<double>().Should().Be(2);
            if (write == "meal")
                served["carbs"]!.GetValue<double>().Should().Be(30);
        }
    }

    private async Task<Guid> V4IdAsync(string route) =>
        (await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"/api/v4/{route}"))
            .GetProperty("data").EnumerateArray().Single().GetProperty("id").GetGuid();

    private async Task DeleteV4Async(string route) =>
        (await AuthenticatedClient.DeleteAsync($"/api/v4/{route}/{await V4IdAsync(route)}")).IsSuccessStatusCode.Should().BeTrue();

    [Theory]
    [InlineData("/api/v1/treatments")]
    [InlineData("/api/v1/treatments?find[eventType]=Bolus Wizard")]
    [InlineData("/api/v1/treatments?find[boluscalc][cob]=4.5")]
    [InlineData("/api/v3/treatments")]
    public async Task One_upload_reads_back_as_one_treatment(string path)
    {
        BeTheUpload(await UploadAsync(Wizard));

        BeTheUpload((await ReadAsync(path)).Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task The_summary_has_one_row_with_the_insulin_and_the_carbs()
    {
        await UploadAsync(Wizard);

        var summary = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v2/summary"))!;

        var row = summary["treatments"]!["treatments"]!.AsArray().Should().ContainSingle().Subject!;
        row["insulin"]!.GetValue<double>().Should().Be(1.1);
        row["carbs"]!.GetValue<double>().Should().Be(10);
    }

    [Fact]
    public async Task The_count_has_the_wizard_once_and_a_wizard_with_no_dose_apart()
    {
        await UploadAsync(Wizard);
        await UploadAsync(new { eventType = "Bolus Wizard", carbs = 20, created_at = Iso(At.AddMinutes(-90)) });

        var rows = await ReadAsync("/api/v1/count/treatments/where");

        rows.Single()["count"]!.GetValue<long>().Should().Be(2);
        (await ReadAsync("/api/v1/treatments")).Select(t => t["carbs"]!.GetValue<double>()).Should().BeEquivalentTo([10.0, 20.0]);
    }

    [Fact]
    public async Task The_id_of_the_calculation_names_the_wizard()
    {
        var created = await UploadAsync(Wizard);
        var calculation = await V4IdAsync("insulin/calculations");

        var served = (await ReadAsync($"/api/v1/treatments/{calculation}")).Single();

        BeTheUpload(served);
        served["_id"]!.GetValue<string>().Should().Be(created["_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_v3_patch_keeps_the_calculation()
    {
        var created = await UploadAsync(Wizard);

        var patched = await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{created["_id"]}", new { carbs = 12 });
        patched.IsSuccessStatusCode.Should().BeTrue(await patched.Content.ReadAsStringAsync());

        var served = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        served["carbs"]!.GetValue<double>().Should().Be(12);
        served["CR"]!.GetValue<double>().Should().Be(9);
        served["boluscalc"]!["cob"]!.GetValue<double>().Should().Be(4.5);
    }

    [Fact]
    public async Task A_resend_or_a_delete_takes_the_whole_wizard()
    {
        var created = await UploadAsync(Wizard);
        (await UploadAsync(Wizard))["_id"]!.GetValue<string>().Should().Be(created["_id"]!.GetValue<string>());
        (await ReadAsync("/api/v1/treatments")).Should().ContainSingle();

        (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{created["_id"]}")).IsSuccessStatusCode.Should().BeTrue();

        (await ReadAsync("/api/v1/treatments")).Should().BeEmpty();
        (await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v4/insulin/calculations"))
            .GetProperty("data").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Carbs_deleted_in_the_app_do_not_come_back_from_the_calculation()
    {
        await UploadAsync(Wizard);

        await DeleteV4Async("nutrition/carbs");

        var served = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        served["insulin"]!.GetValue<double>().Should().Be(1.1);
        served["carbs"].Should().BeNull();
    }

    [Fact]
    public async Task History_sends_the_dose_when_only_its_calculation_changes()
    {
        var created = await UploadAsync(Wizard);
        await SettleHistoryAsync();
        var first = await ReadAsync("/api/v3/treatments/history/1");
        BeTheUpload(first.Single(t => t["isValid"]?.GetValue<bool>() != false));
        var cursor = first.Max(t => t["srvModified"]!.GetValue<long>());
        var calculation = await V4IdAsync("insulin/calculations");

        await SettleHistoryAsync();
        await DeleteV4Async("insulin/calculations");
        await SettleHistoryAsync();

        var changed = await ReadAsync($"/api/v3/treatments/history/{cursor + 1}");
        var dose = changed.Single(t => t["isValid"]?.GetValue<bool>() != false);
        dose["identifier"]!.GetValue<string>().Should().Be(created["_id"]!.GetValue<string>());
        dose["insulin"]!.GetValue<double>().Should().Be(1.1);
        dose["CR"].Should().BeNull();
        var tombstone = changed.Single(t =>
            t["isValid"]?.GetValue<bool>() == false && t["identifier"]!.GetValue<string>() == MongoObjectId.FromGuid(calculation));
        tombstone["carbs"].Should().BeNull();
        dose["srvModified"]!.GetValue<long>().Should().BeGreaterThan(cursor);
    }

    [Fact]
    public async Task History_sends_the_calculation_apart_once_its_dose_is_deleted()
    {
        await UploadAsync(new { _id = Id, eventType = "Bolus Wizard", insulin = 1.1, CR = 9, created_at = Iso(At) });
        await SettleHistoryAsync();
        var cursor = (await ReadAsync("/api/v3/treatments/history/1")).Max(t => t["srvModified"]!.GetValue<long>());
        var calculation = await V4IdAsync("insulin/calculations");

        await SettleHistoryAsync();
        await DeleteV4Async("insulin/boluses");
        await SettleHistoryAsync();

        var changed = await ReadAsync($"/api/v3/treatments/history/{cursor + 1}");
        changed.Should().HaveCount(2);
        var apart = changed.Single(t => t["isValid"]?.GetValue<bool>() != false);
        apart["identifier"]!.GetValue<string>().Should().Be(MongoObjectId.FromGuid(calculation));
        apart["CR"]!.GetValue<double>().Should().Be(9);
        apart["srvModified"]!.GetValue<long>().Should().BeGreaterThan(cursor);
        (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Which["_id"]!.GetValue<string>().Should().Be(MongoObjectId.FromGuid(calculation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_wizard_whose_doses_a_person_deleted_is_served_without_carbs_until_one_is_restored(bool bolusFirst)
    {
        await UploadAsync(Wizard);
        var bolus = await V4IdAsync("insulin/boluses");
        var carbs = await V4IdAsync("nutrition/carbs");
        string[] doses = ["insulin/boluses", "nutrition/carbs"];
        foreach (var route in bolusFirst ? doses : doses.Reverse())
            await DeleteV4Async(route);

        foreach (var path in new[] { "/api/v1/treatments", "/api/v3/treatments" })
        {
            var left = (await ReadAsync(path)).Should().ContainSingle().Subject;
            left["eventType"]!.GetValue<string>().Should().Be("Bolus Wizard");
            (left["carbs"], left["insulin"]).Should().Be((null, null));
            left["CR"]!.GetValue<double>().Should().Be(9);
        }

        (await CarbInputAsync()).Should().Be(10, "the calculation keeps what it was given");

        await RestoreAsync($"nutrition/carbs/{carbs}");
        (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Which["carbs"]!.GetValue<double>().Should().Be(10);
        await RestoreAsync($"insulin/boluses/{bolus}");
        BeTheUpload((await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject);

        async Task RestoreAsync(string record) =>
            (await AuthenticatedClient.PostAsync($"/api/v4/{record}/restore", null)).IsSuccessStatusCode.Should().BeTrue();
    }

    private async Task<JsonObject> PatchTheOneAsync(object patch)
    {
        var id = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject["_id"];
        var response = await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{id}", patch);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        return (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
    }

    private async Task<double?> CarbInputAsync()
    {
        var calculation = (await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v4/insulin/calculations")).GetProperty("data")[0];
        return calculation.TryGetProperty("carbInput", out var input) && input.ValueKind == JsonValueKind.Number ? input.GetDouble() : null;
    }

    [Fact]
    public async Task A_wizard_that_lost_only_its_insulin_keeps_its_carbs_through_an_edit()
    {
        await UploadAsync(Wizard);
        await DeleteV4Async("insulin/boluses");

        (await PatchTheOneAsync(new { notes = "x" }))["carbs"]!.GetValue<double>().Should().Be(10);
        (await PatchTheOneAsync(new { carbs = 15 }))["carbs"]!.GetValue<double>().Should().Be(15);
    }

    [Fact]
    public async Task Carbs_given_to_a_wizard_after_its_doses_were_deleted_are_served_and_an_edit_of_its_notes_gives_it_none()
    {
        await UploadAsync(Wizard);
        await DeleteV4Async("insulin/boluses");
        await DeleteV4Async("nutrition/carbs");

        (await PatchTheOneAsync(new { notes = "x" }))["carbs"].Should().BeNull();
        (await CarbInputAsync()).Should().Be(10);
        (await PatchTheOneAsync(new { carbs = 15 }))["carbs"]!.GetValue<double>().Should().Be(15);
        (await PatchTheOneAsync(new { notes = "y" }))["carbs"]!.GetValue<double>().Should().Be(15);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(12)]
    public async Task A_wizard_sent_again_after_its_doses_were_deleted_stays_without_carbs(int carbs)
    {
        await UploadAsync(Wizard);
        await DeleteV4Async("insulin/boluses");
        await DeleteV4Async("nutrition/carbs");

        await UploadAsync(new { _id = Id, eventType = "Bolus Wizard", insulin = 1.1, carbs, CR = 9, created_at = Iso(At) });

        var served = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        (served["carbs"], served["insulin"]).Should().Be((null, null));
    }

    [Fact]
    public async Task A_pump_connectors_calculation_loses_the_carbs_a_person_deleted()
    {
        await StorePumpMealAsync("pump_bolus_1", "pump_carbs_1", "pump_calc_1");
        await DeleteV4Async("insulin/boluses");
        await DeleteV4Async("nutrition/carbs");

        foreach (var path in new[] { "/api/v1/treatments", "/api/v3/treatments" })
        {
            var served = (await ReadAsync(path)).Should().ContainSingle().Subject;
            served["carbs"].Should().BeNull();
            served["CR"]!.GetValue<double>().Should().Be(12);
        }
    }

    /// <summary>MyLife stores the bolus, the carbs and the calculation of a meal under the id of one event.</summary>
    [Theory]
    [InlineData("v1 put")]
    [InlineData("v1 post")]
    [InlineData("v3 put")]
    [InlineData("v3 patch")]
    [InlineData("socket")]
    public async Task An_edit_of_a_pump_meal_keeps_the_calculation_it_does_not_send(string write)
    {
        await StorePumpMealAsync("pump_event_1", "pump_event_1", "pump_event_1");
        var stored = await V4IdAsync("insulin/calculations");
        var id = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Which["_id"]!.GetValue<string>();

        await ChangeAsync(write, id, "Meal Bolus", new() { ["insulin"] = 3, ["carbs"] = 30 });

        var served = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        served["eventType"]!.GetValue<string>().Should().Be("Meal Bolus");
        (served["insulin"]!.GetValue<double>(), served["carbs"]!.GetValue<double>(), served["CR"]!.GetValue<double>()).Should().Be((3, 30, 12));
        (await V4IdAsync("insulin/calculations")).Should().Be(stored);
    }

    [Theory]
    [InlineData("v1 put")]
    [InlineData("socket")]
    public async Task A_pump_meal_changed_to_a_note_keeps_nothing_of_its_dose(string write)
    {
        await StorePumpMealAsync("pump_event_1", "pump_event_1", "pump_event_1");
        var id = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Which["_id"]!.GetValue<string>();

        await ChangeAsync(write, id, "Note", new() { ["insulin"] = null, ["carbs"] = null, ["notes"] = "synthetic text" });

        (await CountAsync("insulin/calculations")).Should().Be(0);
        (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Which["eventType"]!.GetValue<string>().Should().Be("Note");
    }

    [Theory]
    [InlineData("v1 put")]
    [InlineData("v1 post")]
    [InlineData("socket")]
    public async Task A_wizard_changed_to_a_meal_loses_its_calculation(string write)
    {
        await UploadAsync(Wizard);

        await ChangeAsync(write, Id, "Meal Bolus", new() { ["insulin"] = 2, ["carbs"] = 10 });

        (await CountAsync("insulin/calculations")).Should().Be(0);
        (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Which["eventType"]!.GetValue<string>().Should().Be("Meal Bolus");
    }

    private async Task SendAsync(HttpMethod method, string path, JsonNode body)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        var response = await AuthenticatedClient.SendAsync(request);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task<int> CountAsync(string route) =>
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v4/{route}"))!["data"]!.AsArray().Count;

    private async Task ChangeAsync(string write, string id, string eventType, JsonObject fields)
    {
        fields["eventType"] = eventType;
        var whole = fields.DeepClone().AsObject();
        whole["_id"] = id;
        whole["created_at"] = Iso(At);
        await (write switch
        {
            "v1 put" => SendAsync(HttpMethod.Put, "/api/v1/treatments", whole),
            "v1 post" => SendAsync(HttpMethod.Post, "/api/v1/treatments", new JsonArray(whole)),
            "v3 put" => SendAsync(HttpMethod.Put, $"/api/v3/treatments/{id}", whole),
            "v3 patch" => SendAsync(HttpMethod.Patch, $"/api/v3/treatments/{id}", fields),
            _ => SendAsync(HttpMethod.Post, "/api/v4/legacy-socket", new JsonObject
            {
                ["event"] = "dbUpdate",
                ["message"] = new JsonObject { ["collection"] = "treatments", ["_id"] = id, ["data"] = fields },
                ["authorized"] = true,
            }),
        });
    }

    [Fact]
    public async Task A_wizard_an_app_changes_to_one_without_insulin_keeps_the_carbs_it_sends()
    {
        await UploadAsync(Wizard);

        await UploadAsync(new { _id = Id, eventType = "Bolus Wizard", carbs = 15, created_at = Iso(At) });

        var served = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        served["insulin"].Should().BeNull();
        served["carbs"]!.GetValue<double>().Should().Be(15);
    }

    [Fact]
    public async Task A_client_that_follows_history_holds_the_carbs_once_after_the_doses_are_deleted_and_restored()
    {
        await UploadAsync(Wizard);
        var held = new Dictionary<string, double>();
        long cursor = 0;
        await SyncAsync();
        var bolus = await V4IdAsync("insulin/boluses");
        var carbs = await V4IdAsync("nutrition/carbs");

        await DeleteV4Async("insulin/boluses");
        await DeleteV4Async("nutrition/carbs");
        await SyncAsync();
        held.Values.Should().Equal(0);
        (await AuthenticatedClient.PostAsync($"/api/v4/insulin/boluses/{bolus}/restore", null)).IsSuccessStatusCode.Should().BeTrue();
        (await AuthenticatedClient.PostAsync($"/api/v4/nutrition/carbs/{carbs}/restore", null)).IsSuccessStatusCode.Should().BeTrue();
        await SyncAsync();

        held.Values.Should().Equal(10);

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
                    held[id] = treatment["carbs"]?.GetValue<double>() ?? 0;
            }
        }
    }

    [Fact]
    public async Task A_boluscalc_on_a_bg_check_is_not_kept_where_a_glucose_reader_sees_it()
    {
        await UploadAsync(new { eventType = "BG Check", glucose = 100, created_at = Iso(At), boluscalc = new { insulin = 3 } });

        (await AuthenticatedClient.GetStringAsync("/api/v4/observations/bg-checks")).Should().Contain("100").And.NotContain("boluscalc");
    }

    private async Task StorePumpMealAsync(string bolusId, string carbsId, string calculationId)
    {
        var correlation = Guid.CreateVersion7();
        var at = At.UtcDateTime;
        await WithTenantScopeAsync(async services =>
        {
            await services.GetRequiredService<IBolusRepository>().CreateAsync(
                new Bolus { Timestamp = at, Insulin = 2, CorrelationId = correlation, LegacyId = bolusId, DataSource = "tandem" }, WriteOrigin.Backfill);
            await services.GetRequiredService<ICarbIntakeRepository>().CreateAsync(
                new CarbIntake { Timestamp = at, Carbs = 30, CorrelationId = correlation, LegacyId = carbsId, DataSource = "tandem" }, WriteOrigin.Backfill);
            return await services.GetRequiredService<IBolusCalculationRepository>().CreateAsync(
                new BolusCalculation { Timestamp = at, CarbInput = 30, CarbRatio = 12, CorrelationId = correlation, LegacyId = calculationId, DataSource = "tandem" }, WriteOrigin.Backfill);
        });
    }

    /// <summary>Tandem keys each record apart, MyLife all of them by the one event.</summary>
    [Theory]
    [InlineData("pump_bolus_1", "pump_carbs_1", "pump_calc_1")]
    [InlineData("pump_1", "pump_1", "pump_1")]
    public async Task A_pump_connectors_calculation_is_served_with_its_meal_under_the_meals_own_type(
        string bolusId, string carbsId, string calculationId)
    {
        await StorePumpMealAsync(bolusId, carbsId, calculationId);

        var served = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        served["eventType"]!.GetValue<string>().Should().Be("Meal Bolus");
        served["carbs"]!.GetValue<double>().Should().Be(30);
        served["CR"]!.GetValue<double>().Should().Be(12);

        (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{served["_id"]}")).IsSuccessStatusCode.Should().BeTrue();
        (await ReadAsync("/api/v1/treatments")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_delete_of_one_of_two_doses_of_a_group_leaves_the_other_with_its_calculation()
    {
        var correlation = Guid.CreateVersion7();
        var at = At.UtcDateTime;
        await WithTenantScopeAsync(async services =>
        {
            var boluses = services.GetRequiredService<IBolusRepository>();
            var calculations = services.GetRequiredService<IBolusCalculationRepository>();
            foreach (var (key, insulin, ratio) in new[] { ("pump_1", 5.0, 10.0), ("pump_2", 2.0, 12.0) })
            {
                await boluses.CreateAsync(
                    new Bolus { Timestamp = at, Insulin = insulin, CorrelationId = correlation, LegacyId = key, DataSource = "tandem" }, WriteOrigin.Backfill);
                await calculations.CreateAsync(
                    new BolusCalculation { Timestamp = at, CarbRatio = ratio, CorrelationId = correlation, LegacyId = key, DataSource = "tandem" }, WriteOrigin.Backfill);
            }

            return true;
        });
        var served = await ReadAsync("/api/v1/treatments");
        served.Select(t => t["insulin"]!.GetValue<double>()).Should().BeEquivalentTo([5.0, 2.0]);
        var first = served.Single(t => t["insulin"]!.GetValue<double>() == 5);

        (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{first["_id"]}")).IsSuccessStatusCode.Should().BeTrue();

        var left = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        left["insulin"]!.GetValue<double>().Should().Be(2);
        left["CR"]!.GetValue<double>().Should().Be(12);
    }

    /// <summary>A wizard uploaded before its type was kept holds only the link from its bolus.</summary>
    [Fact]
    public async Task A_wizard_stored_without_its_type_is_a_wizard_and_an_edit_keeps_its_calculation()
    {
        var correlation = Guid.CreateVersion7();
        var at = At.UtcDateTime;
        await WithTenantScopeAsync(async services =>
        {
            var calculation = await services.GetRequiredService<IBolusCalculationRepository>().CreateAsync(
                new BolusCalculation { Timestamp = at, CarbInput = 20, CarbRatio = 11, CorrelationId = correlation, LegacyId = Id }, WriteOrigin.Backfill);
            await services.GetRequiredService<ICarbIntakeRepository>().CreateAsync(
                new CarbIntake { Timestamp = at, Carbs = 20, CorrelationId = correlation, LegacyId = Id }, WriteOrigin.Backfill);
            return await services.GetRequiredService<IBolusRepository>().CreateAsync(
                new Bolus { Timestamp = at, Insulin = 2, CorrelationId = correlation, LegacyId = Id, BolusCalculationId = calculation.Id }, WriteOrigin.Backfill);
        });
        var served = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        served["eventType"]!.GetValue<string>().Should().Be("Bolus Wizard");

        (await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{served["_id"]}", new { carbs = 22 })).IsSuccessStatusCode.Should().BeTrue();

        var edited = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        edited["carbs"]!.GetValue<double>().Should().Be(22);
        edited["CR"]!.GetValue<double>().Should().Be(11);
    }

    [Theory]
    [InlineData("Meal Bolus", 2.0, 20)]
    [InlineData("Carb Correction", 0.0, 20)]
    [InlineData("Correction Bolus", 2.0, 0)]
    public async Task A_dose_of_another_type_keeps_its_boluscalc(string eventType, double insulin, int carbs)
    {
        await UploadAsync(new { eventType, insulin, carbs, created_at = Iso(At), boluscalc = new { bg = 7.5 } });

        var served = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        served["eventType"]!.GetValue<string>().Should().Be(eventType);
        served["boluscalc"]!["bg"]!.GetValue<double>().Should().Be(7.5);
    }
}
