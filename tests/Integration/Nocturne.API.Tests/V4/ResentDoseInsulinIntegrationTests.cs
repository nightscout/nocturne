using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.V4;

/// <summary>
/// A dose sent again keeps the action time it was stored with when its insulin was changed or deleted since, for each
/// way a create finds the stored dose.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class ResentDoseInsulinIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Boluses = "/api/v4/insulin/boluses";
    private const string Injections = "/api/v4/insulin/basal-injections";
    private const string Insulins = "/api/v4/patient-record/insulins";

    [Theory]
    [InlineData(Boluses, "single", true)]
    [InlineData(Boluses, "single", false)]
    [InlineData(Boluses, "bulk", true)]
    [InlineData(Boluses, "bulk", false)]
    [InlineData(Boluses, "repeat", true)]
    [InlineData(Boluses, "repeat", false)]
    [InlineData(Injections, "bulk", true)]
    [InlineData(Injections, "bulk", false)]
    [InlineData(Injections, "repeat", true)]
    [InlineData(Injections, "repeat", false)]
    public async Task A_dose_sent_again_keeps_its_stored_action_time(string route, string way, bool deleted)
    {
        var insulinId = await CreateInsulinAsync(5);
        var dose = new JsonObject
        {
            ["timestamp"] = DateTime.UtcNow.AddHours(-2),
            ["patientInsulinId"] = insulinId,
            [AmountOf(route)] = 4.0,
        };
        if (way == "repeat")
        {
            dose["recordId"] = Guid.NewGuid();
        }
        else
        {
            dose["dataSource"] = "test-app";
            dose["syncIdentifier"] = $"sync-{Guid.NewGuid():N}";
        }
        var stored = await SendAsync(route, way, dose);
        stored["insulinContext"]!["dia"]!.GetValue<double>().Should().Be(5);

        (deleted
            ? await AuthenticatedClient.DeleteAsync($"{Insulins}/{insulinId}")
            : await AuthenticatedClient.PutAsJsonAsync($"{Insulins}/{insulinId}", Insulin(3))).EnsureSuccessStatusCode();
        dose[AmountOf(route)] = 6.0;
        if (way == "repeat")
            dose["isRepeat"] = true;
        var again = await SendAsync(route, way, dose);

        again["id"]!.GetValue<Guid>().Should().Be(stored["id"]!.GetValue<Guid>());
        var read = await ReadAsync(await AuthenticatedClient.GetAsync($"{route}/{stored["id"]}"));
        read[AmountOf(route)]!.GetValue<double>().Should().Be(6);
        read["insulinContext"]?["dia"]?.GetValue<double>().Should().Be(5);
        read["insulinContext"].Should().NotBeNull();
    }

    [Theory]
    [InlineData(Boluses, "single", "deleted")]
    [InlineData(Boluses, "bulk", "deleted")]
    [InlineData(Injections, "single", "deleted")]
    [InlineData(Injections, "bulk", "deleted")]
    [InlineData(Boluses, "single", "changed")]
    [InlineData(Boluses, "bulk", "changed")]
    [InlineData(Injections, "single", "changed")]
    [InlineData(Injections, "bulk", "changed")]
    [InlineData(Injections, "bulk", "ended")]
    public async Task A_dose_a_limited_credential_sends_again_keeps_the_action_time_it_may_not_see(
        string route, string way, string insulinIs)
    {
        var insulinId = await CreateInsulinAsync(5);
        var dose = OldDose(route, insulinId);
        var stored = await SendAsync(AuthenticatedClient, route, way, dose);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        (await clamped.GetAsync($"{route}/{stored["id"]}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var changed = Insulin(3);
        if (insulinIs == "ended")
            changed["endDate"] = "2020-01-01";
        (insulinIs == "deleted"
            ? await AuthenticatedClient.DeleteAsync($"{Insulins}/{insulinId}")
            : await AuthenticatedClient.PutAsJsonAsync($"{Insulins}/{insulinId}", changed)).EnsureSuccessStatusCode();
        dose[AmountOf(route)] = 6.0;
        var again = await SendAsync(clamped, route, way, dose);

        again["id"]!.GetValue<Guid>().Should().Be(stored["id"]!.GetValue<Guid>());
        (again["insulinContext"]?["dia"]?.GetValue<double>()).Should().NotBe(5, "the limited credential may not read the stored dose");
        again.ToJsonString().Should().NotContain("Test insulin 5").And.NotContain("keepsStoredInsulin");
        var read = await ReadAsync(await AuthenticatedClient.GetAsync($"{route}/{stored["id"]}"));
        read[AmountOf(route)]!.GetValue<double>().Should().Be(6);
        read["insulinContext"].Should().NotBeNull();
        read["insulinContext"]!["dia"]!.GetValue<double>().Should().Be(5);
        if (route == Boluses)
            read["insulinType"]!.GetValue<string>().Should().Be("Test insulin 5");
    }

    [Theory]
    [InlineData(Boluses, true)]
    [InlineData(Boluses, false)]
    [InlineData(Injections, true)]
    [InlineData(Injections, false)]
    public async Task A_dose_a_limited_credential_sends_again_with_another_insulin_or_none_takes_that(string route, bool another)
    {
        var dose = OldDose(route, await CreateInsulinAsync(5));
        var stored = await SendAsync(AuthenticatedClient, route, "bulk", dose);
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        dose["patientInsulinId"] = another ? await CreateInsulinAsync(7) : null;
        await SendAsync(clamped, route, "bulk", dose);

        var read = await ReadAsync(await AuthenticatedClient.GetAsync($"{route}/{stored["id"]}"));
        (read["insulinContext"]?["dia"]?.GetValue<double>()).Should().Be(another ? 7 : null);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("none")]
    [InlineData("bolus")]
    [InlineData("ended")]
    public async Task An_injection_a_limited_credential_sends_again_is_answered_alike_whichever_insulin_it_was_stored_with(string named)
    {
        var insulin = Insulin(9);
        if (named == "bolus")
            insulin["role"] = "Bolus";
        if (named == "ended")
            insulin["endDate"] = "2020-01-01";
        var sent = named switch
        {
            "unknown" => Guid.NewGuid(),
            "none" => Guid.Empty,
            _ => (await ReadAsync(await AuthenticatedClient.PostAsJsonAsync(Insulins, insulin)))["id"]!.GetValue<Guid>(),
        };
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");

        foreach (var held in new Guid?[] { await CreateInsulinAsync(5), null })
        {
            var dose = Dose(Injections, 4, held);
            dose["timestamp"] = DateTime.UtcNow.AddDays(-3);
            var stored = await SendAsync(Injections, "bulk", dose);
            dose["patientInsulinId"] = sent;
            // Another time than the stored one, which no refusal may tell apart either.
            dose["timestamp"] = DateTime.UtcNow.AddDays(-4);

            var again = await SendAsync(clamped, Injections, "bulk", dose);

            again["insulinContext"].Should().BeNull();
            var read = await ReadAsync(await AuthenticatedClient.GetAsync($"{Injections}/{stored["id"]}"));
            (read["insulinContext"]?["dia"]?.GetValue<double>()).Should().Be(held is null ? null : 5);
        }

        var unseen = await clamped.PostAsJsonAsync($"{Injections}/bulk", new[] { OldDose(Injections, sent) });
        unseen.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a new injection still has to name a basal insulin in use");
    }

    [Theory]
    [InlineData(Boluses)]
    [InlineData(Injections)]
    public async Task Each_dose_of_a_bulk_keeps_its_own_action_time(string route)
    {
        var (first, second, third) = (await CreateInsulinAsync(5), await CreateInsulinAsync(7), await CreateInsulinAsync(9));
        JsonObject[] sent = [Dose(route, 1, null), Dose(route, 2, first), Dose(route, 3, second)];
        await BulkAsync(route, sent);
        await DeleteAsync($"{Insulins}/{first}");
        await DeleteAsync($"{Insulins}/{second}");

        await BulkAsync(route, [.. sent.Select(d => (JsonObject)d.DeepClone()), Dose(route, 4, third)]);

        var stored = await ReadAsync(await AuthenticatedClient.GetAsync(route));
        stored["data"]!.AsArray()
            .ToDictionary(d => d![AmountOf(route)]!.GetValue<double>(), d => d!["insulinContext"]?["dia"]?.GetValue<double>())
            .Should().BeEquivalentTo(new Dictionary<double, double?> { [1] = null, [2] = 5, [3] = 7, [4] = 9 });
    }

    [Fact]
    public async Task A_deleted_injection_of_a_deleted_insulin_does_not_refuse_the_bulk_it_is_sent_again_in()
    {
        var insulin = await CreateInsulinAsync(5);
        var deleted = Dose(Injections, 2, insulin);
        var stored = (await BulkAsync(Injections, [deleted])).Single()!;
        await DeleteAsync($"{Injections}/{stored["id"]}");
        await DeleteAsync($"{Insulins}/{insulin}");

        var written = await BulkAsync(Injections, [(JsonObject)deleted.DeepClone(), Dose(Injections, 3, null)]);

        written.Should().ContainSingle().Which!["units"]!.GetValue<double>().Should().Be(3);
        var unknown = await AuthenticatedClient.PostAsJsonAsync($"{Injections}/bulk", new[] { Dose(Injections, 4, insulin) });
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a new injection still has to name an insulin that is there");
    }

    private static string AmountOf(string route) => route == Boluses ? "insulin" : "units";

    /// <summary>A dose with its own time and sync key.</summary>
    private static JsonObject Dose(string route, int amount, Guid? insulin) => new()
    {
        ["timestamp"] = DateTime.UtcNow.AddHours(-amount),
        ["dataSource"] = "test-app",
        ["syncIdentifier"] = $"sync-{Guid.NewGuid():N}",
        ["patientInsulinId"] = insulin,
        [AmountOf(route)] = (double)amount,
    };

    private static JsonObject OldDose(string route, Guid insulin)
    {
        var dose = Dose(route, 4, insulin);
        dose["timestamp"] = DateTime.UtcNow.AddDays(-3);
        return dose;
    }

    private static JsonObject Insulin(double dia) => new()
    {
        ["name"] = $"Test insulin {dia}",
        ["insulinCategory"] = "LongActing",
        ["role"] = "Both",
        ["dia"] = dia,
        ["peak"] = 55,
        ["curve"] = "rapid-acting",
        ["concentration"] = 100,
    };

    private async Task<Guid> CreateInsulinAsync(double dia) =>
        (await ReadAsync(await AuthenticatedClient.PostAsJsonAsync(Insulins, Insulin(dia))))["id"]!.GetValue<Guid>();

    private async Task DeleteAsync(string path) => (await AuthenticatedClient.DeleteAsync(path)).EnsureSuccessStatusCode();

    private Task<JsonArray> BulkAsync(string route, JsonObject[] doses) => BulkAsync(AuthenticatedClient, route, doses);

    private static async Task<JsonArray> BulkAsync(HttpClient client, string route, JsonObject[] doses) =>
        (await ReadAsync(await client.PostAsJsonAsync($"{route}/bulk", doses))).AsArray();

    private Task<JsonNode> SendAsync(string route, string way, JsonObject dose) => SendAsync(AuthenticatedClient, route, way, dose);

    private static async Task<JsonNode> SendAsync(HttpClient client, string route, string way, JsonObject dose) => way == "bulk"
        ? (await BulkAsync(client, route, [dose])).Single()!
        : await ReadAsync(await client.PostAsJsonAsync(route, dose));

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{(int)response.StatusCode}: {text}");
        return JsonNode.Parse(text)!;
    }
}
