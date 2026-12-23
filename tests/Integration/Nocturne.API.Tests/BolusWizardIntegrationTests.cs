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
        var tombstone = changed.Single(t => t["isValid"]?.GetValue<bool>() == false);
        tombstone["identifier"]!.GetValue<string>().Should().Be(MongoObjectId.FromGuid(calculation));
        tombstone["carbs"].Should().BeNull();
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
        (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Which["_id"]!.GetValue<string>().Should().Be(MongoObjectId.FromGuid(calculation));
    }

    [Fact]
    public async Task A_pump_connectors_calculation_is_served_with_its_meal_under_the_meals_own_type()
    {
        var correlation = Guid.CreateVersion7();
        var at = At.UtcDateTime;
        await WithTenantScopeAsync(async services =>
        {
            await services.GetRequiredService<IBolusRepository>().CreateAsync(
                new Bolus { Timestamp = at, Insulin = 2, CorrelationId = correlation, LegacyId = "pump_bolus_1", DataSource = "tandem" }, WriteOrigin.Backfill);
            await services.GetRequiredService<ICarbIntakeRepository>().CreateAsync(
                new CarbIntake { Timestamp = at, Carbs = 30, CorrelationId = correlation, LegacyId = "pump_carbs_1", DataSource = "tandem" }, WriteOrigin.Backfill);
            return await services.GetRequiredService<IBolusCalculationRepository>().CreateAsync(
                new BolusCalculation { Timestamp = at, CarbInput = 30, CarbRatio = 12, CorrelationId = correlation, LegacyId = "pump_calc_1", DataSource = "tandem" }, WriteOrigin.Backfill);
        });

        var served = (await ReadAsync("/api/v1/treatments")).Should().ContainSingle().Subject;
        served["eventType"]!.GetValue<string>().Should().Be("Meal Bolus");
        served["carbs"]!.GetValue<double>().Should().Be(30);
        served["CR"]!.GetValue<double>().Should().Be(12);

        (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{served["_id"]}")).IsSuccessStatusCode.Should().BeTrue();
        (await ReadAsync("/api/v1/treatments")).Should().BeEmpty();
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
