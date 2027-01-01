using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A treatment sent again writes over itself, and not over another dose of the same upload or the same moment. A v4 edit
/// of the group of a bolus, or of its carbs, leaves the calculation they were sent with apart from them.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class ResentTreatmentApartIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Wizard = "Bolus Wizard";

    private static readonly string[] Ways = ["v1 post", "v1 put", "v3 post", "v3 bulk"];

    private string _at = At(hoursAgo: 1);

    public static TheoryData<string, bool, bool> Resends()
    {
        var cases = new TheoryData<string, bool, bool>();
        foreach (var way in Ways)
        {
            foreach (var carbsMoved in new[] { true, false })
            {
                cases.Add(way, carbsMoved, true);
                // A bulk create matches no treatment by its time.
                if (way != "v3 bulk")
                    cases.Add(way, carbsMoved, false);
            }
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(Resends))]
    public async Task A_calculation_apart_from_its_dose_is_sent_again_as_served_and_changes_nothing(string way, bool carbsMoved, bool named)
    {
        var calculation = await StoreApartAsync(carbsMoved);
        var before = await StoredAsync();
        if (!named)
            calculation.Remove("_id");

        await SendAsync(way, calculation);

        (await StoredAsync()).Should().BeEquivalentTo(before);
        (await ServedAsync()).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("v1 post")]
    [InlineData("v1 put")]
    [InlineData("v3 post")]
    [InlineData("v3 bulk")]
    public async Task A_calculation_apart_is_named_by_its_whole_uuid_too(string way)
    {
        var calculation = await StoreApartAsync(carbsMoved: true);
        var before = await StoredAsync();
        calculation["_id"] = before.Calculations.Single().Id.ToString();

        await SendAsync(way, calculation);

        (await StoredAsync()).Should().BeEquivalentTo(before);
    }

    [Theory]
    [InlineData("v1 post")]
    [InlineData("v1 put")]
    [InlineData("v3 post")]
    [InlineData("v3 bulk")]
    public async Task An_edit_of_a_calculation_apart_changes_the_calculation_alone(string way)
    {
        var calculation = await StoreApartAsync(carbsMoved: true);
        var before = await StoredAsync();
        calculation["carbs"] = 25;

        await SendAsync(way, calculation);

        var after = await StoredAsync();
        after.Boluses.Should().Equal(before.Boluses);
        after.Carbs.Should().Equal(before.Carbs);
        after.Calculations.Should().Equal((before.Calculations.Single().Id, 25));
    }

    [Theory]
    [InlineData("v3 patch")]
    [InlineData("socket")]
    public async Task A_partial_edit_of_a_calculation_apart_leaves_the_dose(string way)
    {
        var calculation = await StoreApartAsync(carbsMoved: true);
        var before = await StoredAsync();
        var id = calculation["_id"]!.GetValue<string>();
        var change = new JsonObject { ["enteredBy"] = "someone" };

        var response = way == "socket"
            ? await AuthenticatedClient.PostAsJsonAsync("/api/v4/legacy-socket", new JsonObject
            {
                ["event"] = "dbUpdate",
                ["message"] = new JsonObject { ["collection"] = "treatments", ["_id"] = id, ["data"] = change },
                ["authorized"] = true,
            })
            : await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{id}", change);

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        (await StoredAsync()).Should().BeEquivalentTo(before);
        (await ServedAsync()).Single(IsWizard)["enteredBy"]!.GetValue<string>().Should().Be("someone");
    }

    [Theory]
    [InlineData("v1 delete", true)]
    [InlineData("v1 delete", false)]
    [InlineData("v3 delete", true)]
    [InlineData("v1 post", true)]
    [InlineData("v1 post", false)]
    [InlineData("v3 post", true)]
    public async Task A_calculation_apart_goes_without_the_dose(string way, bool carbsMoved)
    {
        var calculation = await StoreApartAsync(carbsMoved);
        var before = await StoredAsync();
        var id = calculation["_id"]!.GetValue<string>();

        if (way.EndsWith("delete", StringComparison.Ordinal))
            (await AuthenticatedClient.DeleteAsync($"/api/{way[..2]}/treatments/{id}")).IsSuccessStatusCode.Should().BeTrue();
        else
        {
            calculation["isValid"] = false;
            await SendAsync(way, calculation);
        }

        var after = await StoredAsync();
        after.Boluses.Should().Equal(before.Boluses);
        after.Carbs.Should().Equal(carbsMoved ? before.Carbs : []);
        after.Calculations.Should().BeEmpty();
    }

    [Theory]
    [InlineData("v1 post", true)]
    [InlineData("v1 post", false)]
    [InlineData("v3 bulk", true)]
    public async Task A_deleted_calculation_sent_again_leaves_the_dose(string way, bool carbsMoved)
    {
        var calculation = await StoreApartAsync(carbsMoved);
        await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{calculation["_id"]}");
        var before = await StoredAsync();

        await SendAsync(way, calculation);

        (await StoredAsync()).Should().BeEquivalentTo(before, "a person deleted it");
    }

    [Fact]
    public async Task A_calculation_apart_changed_into_a_note_is_stored_once_and_leaves_the_dose()
    {
        var calculation = await StoreApartAsync(carbsMoved: true);
        var before = await StoredAsync();
        calculation["eventType"] = "Note";
        calculation["notes"] = "no wizard";
        calculation.Remove("carbs");

        await SendAsync("v1 put", calculation);

        var after = await StoredAsync();
        after.Boluses.Should().Equal(before.Boluses);
        after.Carbs.Should().Equal(before.Carbs);
        after.Calculations.Should().BeEmpty();
        (await ServedAsync()).Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_batch_with_the_dose_and_its_former_calculation_stores_both(bool doseFirst)
    {
        var calculation = await StoreApartAsync(carbsMoved: true);
        var before = await StoredAsync();
        var dose = (await ServedAsync()).Single(t => !IsWizard(t)).DeepClone();

        (await AuthenticatedClient.PostAsJsonAsync(
            "/api/v1/treatments", doseFirst ? new JsonArray(dose, calculation) : new JsonArray(calculation, dose))).IsSuccessStatusCode.Should().BeTrue();

        (await StoredAsync()).Should().BeEquivalentTo(before);
    }

    /// <summary>
    /// Insulin added to the calculation is a dose of its own, as insulin added to carbs apart is. The carbs the
    /// calculation was given are those of the meal, and count once.
    /// </summary>
    [Theory]
    [InlineData("v1 post")]
    [InlineData("v1 put")]
    [InlineData("v3 post")]
    [InlineData("v3 patch")]
    public async Task Insulin_added_to_a_calculation_apart_stands_beside_the_dose_and_goes_without_it(string way)
    {
        var calculation = await StoreApartAsync(carbsMoved: true);
        var before = await StoredAsync();
        var id = calculation["_id"]!.GetValue<string>();
        calculation["insulin"] = 2;

        foreach (var insulin in new[] { 2, 3 })
        {
            calculation["insulin"] = insulin;
            if (way == "v3 patch")
                (await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{id}", new JsonObject { ["insulin"] = insulin })).IsSuccessStatusCode.Should().BeTrue();
            else
                await SendAsync(way, calculation);

            var added = await StoredAsync();
            added.Boluses.Select(b => b.Amount).Should().BeEquivalentTo([1.0, insulin]);
            added.Carbs.Should().Equal(before.Carbs);
            added.Calculations.Select(c => c.Id).Should().Equal(before.Calculations.Select(c => c.Id));
        }

        (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{id}")).IsSuccessStatusCode.Should().BeTrue();

        var after = await StoredAsync();
        after.Boluses.Should().Equal(before.Boluses);
        after.Carbs.Should().Equal(before.Carbs);
        after.Calculations.Should().BeEmpty();
    }

    /// <summary>Other carbs than the calculation was given are new ones, and stay however often they are sent.</summary>
    [Theory]
    [InlineData("v1 post")]
    [InlineData("v1 put")]
    public async Task Insulin_and_other_carbs_added_to_a_calculation_apart_are_kept_when_they_are_sent_again(string way)
    {
        var calculation = await StoreApartAsync(carbsMoved: true);
        (calculation["insulin"], calculation["carbs"]) = (2, 25);

        for (var time = 0; time < 3; time++)
        {
            await SendAsync(way, calculation);
            (await StoredAsync()).Carbs.Select(c => c.Amount).Should().BeEquivalentTo([10.0, 25.0]);
        }
    }

    /// <summary>As many carbs as the calculation was given, but entered by a person with the added insulin.</summary>
    [Theory]
    [InlineData("v3 patch")]
    [InlineData("v1 put")]
    public async Task Carbs_a_person_adds_to_insulin_added_to_a_calculation_apart_outlive_its_edit(string way)
    {
        var calculation = await StoreApartAsync(carbsMoved: true);
        calculation["insulin"] = 2;
        await SendAsync("v1 put", calculation);
        var group = (await V4Async("insulin/boluses")).Single(b => AmountOf(b!["insulin"]) == 2)!["correlationId"]!;
        await StoreV4Async("nutrition/carbs", new JsonObject { ["timestamp"] = _at, ["carbs"] = 10, ["correlationId"] = group.DeepClone() });
        var served = (await ServedAsync()).Single(t => AmountOf(t["insulin"]) == 2).DeepClone().AsObject();
        AmountOf(served["carbs"]).Should().Be(10);

        if (way == "v3 patch")
            (await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{served["_id"]}", new JsonObject { ["insulin"] = 3 })).IsSuccessStatusCode.Should().BeTrue();
        else
            await SendAsync(way, served);

        (await StoredAsync()).Carbs.Select(c => c.Amount).Should().Equal(10, 10);
    }

    [Theory]
    [InlineData("v1 post")]
    [InlineData("v1 put")]
    public async Task Carbs_a_calculation_apart_was_given_count_once_after_its_added_insulin_was_edited_without_them(string way)
    {
        var calculation = await StoreApartAsync(carbsMoved: true);
        var before = await StoredAsync();
        calculation["insulin"] = 2;
        await SendAsync(way, calculation);
        var asServed = (await ServedAsync()).Single(t => AmountOf(t["insulin"]) == 2).DeepClone().AsObject();
        AmountOf(asServed["carbs"]).Should().BeNull();

        await SendAsync("v1 put", asServed);
        (await StoredAsync()).Calculations.Should().ContainSingle();
        await SendAsync(way, calculation);

        (await StoredAsync()).Carbs.Should().Equal(before.Carbs);
    }

    /// <summary>The upload sent again shares a group with the added insulin, and the carbs are served with the larger dose.</summary>
    [Fact]
    public async Task Insulin_added_to_a_calculation_that_its_upload_took_back_goes_with_no_more_than_it_was_served_with()
    {
        var calculation = await StoreApartAsync(carbsMoved: true);
        calculation["insulin"] = 2;
        await SendAsync("v1 put", calculation);
        await SendAsync("v1 post", Upload(insulin: 1, carbs: 10));
        (await ServedAsync()).Select(t => (AmountOf(t["insulin"]), AmountOf(t["carbs"])))
            .Should().BeEquivalentTo(new (double?, double?)[] { (2, 10), (1, null) });

        (await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{calculation["_id"]}")).IsSuccessStatusCode.Should().BeTrue();

        var after = await StoredAsync();
        after.Boluses.Select(b => b.Amount).Should().Equal(1);
        after.Carbs.Should().BeEmpty("they were served with it");
        after.Calculations.Should().ContainSingle("it is part of the upload again");
    }

    [Fact]
    public async Task A_calculation_whose_dose_a_person_deleted_keeps_its_note_with_it()
    {
        var upload = Upload(insulin: 1, carbs: null);
        upload["notes"] = "before";
        await SendAsync("v1 post", upload);
        await AuthenticatedClient.DeleteAsync($"/api/v4/insulin/boluses/{(await StoredAsync()).Boluses.Single().Id}");
        var calculation = (await ServedAsync()).Should().ContainSingle().Subject.DeepClone().AsObject();
        calculation["notes"] = "after";

        await SendAsync("v1 put", calculation);
        (await ServedAsync()).Should().ContainSingle().Which["notes"]!.GetValue<string>().Should().Be("after");

        await AuthenticatedClient.DeleteAsync($"/api/v1/treatments/{calculation["_id"]}");
        (await ServedAsync()).Should().BeEmpty();
    }

    /// <summary>An app limited to the last 24 hours does not read the calculation it sends again.</summary>
    [Theory]
    [InlineData("v1 post", 10.0, true)]
    [InlineData("v1 post", 10.0, false)]
    [InlineData("v1 post", null, true)]
    [InlineData("v1 post", null, false)]
    [InlineData("v1 put", null, false)]
    [InlineData("v3 post", 10.0, true)]
    [InlineData("v3 post", 10.0, false)]
    [InlineData("v3 post", null, false)]
    public async Task A_calculation_apart_that_the_app_may_no_longer_read_leaves_the_dose(string way, double? carbs, bool named)
    {
        _at = At(hoursAgo: 72);
        var calculation = await StoreApartAsync(carbsMoved: true, carbs);
        var before = await StoredAsync();
        if (!named)
            calculation.Remove("_id");
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await SendAsync(way, calculation, clamped);

        var after = await StoredAsync();
        after.Boluses.Should().Equal(before.Boluses);
        after.Carbs.Should().Equal(before.Carbs);
    }

    [Theory]
    [InlineData("v1 post", false)]
    [InlineData("v3 post", false)]
    [InlineData("v1 post", true)]
    [InlineData("v1 put", true)]
    [InlineData("v3 post", true)]
    public async Task A_calculation_apart_leaves_carbs_whose_bolus_is_deleted(string way, bool mayRead)
    {
        _at = At(hoursAgo: mayRead ? 1 : 72);
        var calculation = await StoreApartAsync(carbsMoved: true);
        await AuthenticatedClient.DeleteAsync($"/api/v4/insulin/boluses/{(await StoredAsync()).Boluses.Single().Id}");
        var before = await StoredAsync();
        before.Boluses.Should().BeEmpty();
        calculation.Remove("_id");
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        await SendAsync(way, calculation, mayRead ? null : clamped);

        (await StoredAsync()).Carbs.Should().Equal(before.Carbs);
    }

    /// <summary>The whole upload sent again has its insulin, which counts once.</summary>
    [Theory]
    [InlineData("v1 post", true)]
    [InlineData("v1 post", false)]
    [InlineData("v1 put", true)]
    [InlineData("v3 post", true)]
    [InlineData("v3 post", false)]
    public async Task The_upload_sent_again_counts_its_dose_once(string way, bool carbsMoved)
    {
        await StoreApartAsync(carbsMoved);

        await SendAsync(way, Upload(insulin: 1, carbs: 10));

        var after = await StoredAsync();
        after.Boluses.Select(b => b.Amount).Should().Equal(1);
        after.Carbs.Select(c => c.Amount).Should().Equal(10);
        after.Calculations.Should().ContainSingle();
    }

    [Fact]
    public async Task Carbs_a_person_deletes_after_the_calculation_was_sent_again_go_from_the_calculation_too()
    {
        var calculation = await StoreApartAsync(carbsMoved: true);
        await SendAsync("v1 put", calculation);
        await RegroupAsync("nutrition/carbs", Guid.Parse((await V4Async("insulin/calculations")).Single()!["correlationId"]!.GetValue<string>()));

        await AuthenticatedClient.DeleteAsync($"/api/v4/nutrition/carbs/{(await StoredAsync()).Carbs.Single().Id}");

        AmountOf((await ServedAsync()).Single(IsWizard)["carbs"]).Should().BeNull();
    }

    /// <summary>Two doses of one moment that name no uploader, of which v1 keeps both.</summary>
    [Theory]
    [InlineData(1, null)]
    [InlineData(2, 10.0)]
    [InlineData(2, null)]
    public async Task One_of_two_doses_of_one_moment_sent_again_leaves_the_other(double insulin, double? carbs)
    {
        await SendAsync("v1 post", Dose(1, null));
        await SendAsync("v1 post", Dose(2, 10));
        var before = await StoredAsync();
        before.Boluses.Select(b => b.Amount).Should().BeEquivalentTo([1.0, 2.0]);

        await SendAsync("v3 post", Dose(insulin, carbs));

        (await StoredAsync()).Should().BeEquivalentTo(before);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task One_of_two_doses_of_one_group_sent_again_as_served_leaves_the_other(double insulin)
    {
        var group = Guid.CreateVersion7();
        foreach (var amount in new[] { 1, 2 })
            await StoreV4Async("insulin/boluses", new JsonObject { ["timestamp"] = _at, ["insulin"] = amount, ["correlationId"] = group.ToString() });
        var before = await StoredAsync();
        var served = (await ServedAsync()).Single(t => AmountOf(t["insulin"]) == insulin);

        await SendAsync("v3 post", new JsonObject { ["eventType"] = served["eventType"]!.DeepClone(), ["insulin"] = insulin, ["created_at"] = _at });

        (await StoredAsync()).Should().BeEquivalentTo(before);
    }

    /// <summary>
    /// A client read the larger dose before it shared a group with the meal whose carbs it is served with now, and sends
    /// that copy again. The carbs were sent with the other dose.
    /// </summary>
    [Theory]
    [InlineData("v1 post", false)]
    [InlineData("v1 put", false)]
    [InlineData("v3 post", false)]
    [InlineData("v3 bulk", false)]
    [InlineData("v1 post", true)]
    [InlineData("v1 put", true)]
    public async Task A_dose_sent_again_as_it_was_read_leaves_the_carbs_of_the_dose_it_was_grouped_with(string way, bool editedToo)
    {
        var (meal, dose) = await GroupMealWithLargerDoseAsync();
        var before = await StoredAsync();
        if (editedToo)
            dose["insulin"] = 3;

        await SendAsync(way, dose);

        var after = await StoredAsync();
        after.Carbs.Should().Equal(before.Carbs);
        after.Boluses.Select(b => b.Amount).Should().BeEquivalentTo([1, editedToo ? 3.0 : 2.0]);
        (await ServedAsync()).Sum(t => AmountOf(t["carbs"]) ?? 0).Should().Be(10);

        meal.Remove("carbs");
        await SendAsync(way, meal);
        (await StoredAsync()).Carbs.Should().BeEmpty("the dose they were sent with is sent without them");
    }

    /// <summary>Once the dose the carbs were sent with is gone, they are the carbs of the one they are served with.</summary>
    [Fact]
    public async Task A_dose_sent_again_takes_out_the_carbs_of_a_deleted_dose_it_is_served_with()
    {
        var (meal, dose) = await GroupMealWithLargerDoseAsync();
        var of = (await V4Async("insulin/boluses")).Single(b => AmountOf(b!["insulin"]) == 1)!["id"];
        (await AuthenticatedClient.DeleteAsync($"/api/v4/insulin/boluses/{of}")).IsSuccessStatusCode.Should().BeTrue();

        await SendAsync("v1 put", dose);

        (await StoredAsync()).Carbs.Should().BeEmpty();
    }

    /// <summary>Uploads 1 U with 10 g and then 2 U, and gives the 2 U the group of the first.</summary>
    /// <returns>Both as they were served before that.</returns>
    private async Task<(JsonObject Meal, JsonObject Dose)> GroupMealWithLargerDoseAsync()
    {
        await SendAsync("v1 post", Dose(1, 10));
        await SendAsync("v1 post", Dose(2, null));
        var served = await ServedAsync();
        var boluses = await V4Async("insulin/boluses");
        var larger = boluses.Single(b => AmountOf(b!["insulin"]) == 2)!.DeepClone().AsObject();
        larger["timestamp"] = _at;
        larger["correlationId"] = boluses.Single(b => AmountOf(b!["insulin"]) == 1)!["correlationId"]!.DeepClone();
        (await AuthenticatedClient.PutAsJsonAsync($"/api/v4/insulin/boluses/{larger["id"]}", larger)).IsSuccessStatusCode.Should().BeTrue();
        AmountOf((await ServedAsync()).Single(t => AmountOf(t["insulin"]) == 2)["carbs"]).Should().Be(10, "the carbs are served with the larger dose");
        return (Of(1), Of(2));

        JsonObject Of(double insulin) => served.Single(t => AmountOf(t["insulin"]) == insulin).DeepClone().AsObject();
    }

    private JsonObject Dose(double insulin, double? carbs)
    {
        var dose = new JsonObject { ["eventType"] = "Meal Bolus", ["insulin"] = insulin, ["created_at"] = _at };
        if (carbs is not null)
            dose["carbs"] = carbs;
        return dose;
    }

    private static string At(int hoursAgo) => DateTime.UtcNow.AddHours(-hoursAgo).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private JsonObject Upload(double insulin, double? carbs)
    {
        var upload = Dose(insulin, carbs);
        upload["eventType"] = Wizard;
        upload["boluscalc"] = new JsonObject { ["insulin"] = insulin };
        return upload;
    }

    /// <summary>Uploads 1 U and 10 g with their calculation, and gives the bolus, or the bolus and the carbs, another group.</summary>
    /// <returns>The calculation as it is served.</returns>
    private async Task<JsonObject> StoreApartAsync(bool carbsMoved, double? carbs = 10)
    {
        await SendAsync("v1 post", Upload(insulin: 1, carbs));
        var group = Guid.CreateVersion7();
        await RegroupAsync("insulin/boluses", group);
        if (carbsMoved && carbs is not null)
            await RegroupAsync("nutrition/carbs", group);

        var served = await ServedAsync();
        served.Should().HaveCount(2, "the calculation is served apart from the bolus");
        var calculation = served.Single(IsWizard);
        AmountOf(calculation["insulin"]).Should().BeNull();
        AmountOf(calculation["carbs"]).Should().Be(carbs);
        return calculation.DeepClone().AsObject();
    }

    private async Task RegroupAsync(string route, Guid group)
    {
        var row = (await V4Async(route)).Should().ContainSingle().Subject!.DeepClone().AsObject();
        row["timestamp"] = _at;
        row["correlationId"] = group.ToString();
        (await AuthenticatedClient.PutAsJsonAsync($"/api/v4/{route}/{row["id"]}", row)).IsSuccessStatusCode.Should().BeTrue();
    }

    private async Task StoreV4Async(string route, JsonObject record) =>
        (await AuthenticatedClient.PostAsJsonAsync($"/api/v4/{route}", record)).IsSuccessStatusCode.Should().BeTrue();

    private async Task SendAsync(string way, JsonObject treatment, HttpClient? client = null)
    {
        client ??= AuthenticatedClient;
        var sent = treatment.DeepClone().AsObject();
        foreach (var name in new[] { "identifier", "srvCreated", "srvModified" })
            sent.Remove(name);
        if (way == "v3 post")
        {
            if (sent["_id"] is { } id)
                sent["identifier"] = id.DeepClone();
            sent.Remove("_id");
        }

        var response = await (way switch
        {
            "v1 put" => client.PutAsJsonAsync("/api/v1/treatments", sent),
            "v3 post" => client.PostAsJsonAsync("/api/v3/treatments", sent),
            "v3 bulk" => client.PostAsJsonAsync("/api/v3/treatments/bulk", new JsonArray(sent)),
            _ => client.PostAsJsonAsync("/api/v1/treatments", new JsonArray(sent)),
        });
        response.IsSuccessStatusCode.Should().BeTrue("{0} answered {1}", way, await response.Content.ReadAsStringAsync());
    }

    private sealed record Stored(
        List<(Guid Id, double? Amount)> Boluses, List<(Guid Id, double? Amount)> Carbs, List<(Guid Id, double? Amount)> Calculations);

    private async Task<Stored> StoredAsync() =>
        new(await RowsAsync("insulin/boluses", "insulin"), await RowsAsync("nutrition/carbs", "carbs"), await RowsAsync("insulin/calculations", "carbInput"));

    private async Task<List<(Guid Id, double? Amount)>> RowsAsync(string route, string amount) =>
        [.. (await V4Async(route)).Select(r => (Guid.Parse(r!["id"]!.GetValue<string>()), AmountOf(r[amount]))).Order()];

    private static bool IsWizard(JsonNode treatment) => treatment["eventType"]!.GetValue<string>() == Wizard;

    private static double? AmountOf(JsonNode? amount) => amount?.GetValue<double>() is > 0 and var given ? given : null;

    private async Task<List<JsonNode>> ServedAsync() =>
        [.. JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=50"))!.AsArray().OfType<JsonNode>()];

    private async Task<JsonArray> V4Async(string route) =>
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v4/{route}"))!["data"]!.AsArray();
}
