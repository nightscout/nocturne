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

    private async Task<JsonArray> BulkAsync(string route, JsonObject[] doses) =>
        (await ReadAsync(await AuthenticatedClient.PostAsJsonAsync($"{route}/bulk", doses))).AsArray();

    private async Task<JsonNode> SendAsync(string route, string way, JsonObject dose) => way == "bulk"
        ? (await BulkAsync(route, [dose])).Single()!
        : await ReadAsync(await AuthenticatedClient.PostAsJsonAsync(route, dose));

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue($"{(int)response.StatusCode}: {text}");
        return JsonNode.Parse(text)!;
    }
}
