using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A tenant with schedules and no stored profile document is served a projected one on v1 <c>/profile</c>
/// and <c>/profile/current</c> alone, and a write of its id stores it, on real PostgreSQL.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class ProfileProjectionIntegrationTests : ApiIntegrationTestBase
{
    private const string UploadedId = "5f8d0c1e8a7b4c3d9e5f0201";

    public ProfileProjectionIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private static readonly string Timestamp = "2026-01-01T00:00:00Z";

    private static async Task SeedSchedulesAsync(HttpClient client, string name = "Default", bool withSensitivity = true)
    {
        (await client.PostAsJsonAsync("/api/v4/profile/basal", new
        {
            profileName = name,
            timestamp = Timestamp,
            entries = new[] { new { time = "00:00", value = 0.8, timeAsSeconds = 0 } },
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.PostAsJsonAsync("/api/v4/profile/carb-ratio", new
        {
            profileName = name,
            timestamp = Timestamp,
            entries = new[] { new { time = "00:00", value = 12.0, timeAsSeconds = 0 } },
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        if (!withSensitivity)
            return;

        (await client.PostAsJsonAsync("/api/v4/profile/sensitivity", new
        {
            profileName = name,
            timestamp = Timestamp,
            entries = new[] { new { time = "00:00", value = 45.0, timeAsSeconds = 0 } },
        })).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<string> GetRawAsync(HttpClient client, string path) =>
        await (await client.GetAsync(path)).Content.ReadAsStringAsync();

    private static async Task<JsonElement> ProjectedAsync(HttpClient client)
    {
        var listed = await GetAsync(client, "/api/v1/profile");
        return listed.EnumerateArray().Should().ContainSingle().Subject.Clone();
    }

    [Fact]
    public async Task V1ProfileAndCurrent_SchedulesWithNoStoredDocument_ServeOneProjectedDocument()
    {
        var client = CreateAuthenticatedClient();
        await SeedSchedulesAsync(client);

        var listed = await ProjectedAsync(client);
        var current = await GetAsync(client, "/api/v1/profile/current");

        listed.GetProperty("_id").GetString().Should().MatchRegex("^[0-9a-f]{24}$");
        current.GetProperty("_id").GetString().Should().Be(listed.GetProperty("_id").GetString());
        var store = listed.GetProperty("store").EnumerateObject().Should().ContainSingle().Subject.Value;
        store.GetProperty("basal")[0].GetProperty("value").GetDouble().Should().Be(0.8);
        store.GetProperty("carbratio")[0].GetProperty("value").GetDouble().Should().Be(12);
        store.GetProperty("sens")[0].GetProperty("value").GetDouble().Should().Be(45);
        foreach (var absent in new[] { "dia", "timezone", "carbs_hr", "delay" })
        {
            (!store.TryGetProperty(absent, out var value) || value.ValueKind == JsonValueKind.Null)
                .Should().BeTrue($"{absent} has no source");
        }
        (await ProjectedAsync(client)).GetProperty("_id").GetString().Should().Be(listed.GetProperty("_id").GetString());
    }

    [Fact]
    public async Task EveryOtherRead_DoesNotShowTheProjection()
    {
        var client = CreateAuthenticatedClient();
        await SeedSchedulesAsync(client);
        var id = (await ProjectedAsync(client)).GetProperty("_id").GetString();

        (await GetRawAsync(client, "/api/v1/profiles")).Should().Be("[]");
        (await GetRawAsync(client, $"/api/v1/profile/{id}")).Should().Be("[]");
        (await GetRawAsync(client, "/api/v1/count/profile/where")).Should().Be("[]");
        (await GetAsync(client, "/api/v3/profile")).GetProperty("result").GetArrayLength().Should().Be(0);
        (await client.GetAsync($"/api/v3/profile/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ASetOfSchedulesMissingAKind_ServesNothing()
    {
        var client = CreateAuthenticatedClient();
        await SeedSchedulesAsync(client, withSensitivity: false);

        (await GetRawAsync(client, "/api/v1/profile")).Should().Be("[]");
        (await GetRawAsync(client, "/api/v1/profile/current")).Should().Be("null");
    }

    [Fact]
    public async Task OnlyAWeekendStore_IsServedWithWeekendAsItsDefault()
    {
        var client = CreateAuthenticatedClient();
        await SeedSchedulesAsync(client, "Weekend");

        var projected = await ProjectedAsync(client);

        projected.GetProperty("defaultProfile").GetString().Should().Be("Weekend");
        projected.GetProperty("store").EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("Weekend");
    }

    [Fact]
    public async Task ADefaultAndAWeekendStore_AreBothServed_AndTheDefaultIsDefault()
    {
        var client = CreateAuthenticatedClient();
        await SeedSchedulesAsync(client, "Weekend");
        await SeedSchedulesAsync(client, "Default");

        var projected = await ProjectedAsync(client);

        projected.GetProperty("defaultProfile").GetString().Should().Be("Default");
        projected.GetProperty("store").EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("Default", "Weekend");
    }

    [Fact]
    public async Task NeitherSchedulesNorADocument_ServesNothing()
    {
        var client = CreateAuthenticatedClient();

        (await GetRawAsync(client, "/api/v1/profile")).Should().Be("[]");
        (await GetRawAsync(client, "/api/v1/profile/current")).Should().Be("null");
    }

    [Fact]
    public async Task V1Put_OfTheProjectedDocument_StoresIt_AndTheProjectionIsGone()
    {
        var client = CreateAuthenticatedClient();
        await SeedSchedulesAsync(client);
        var projected = await ProjectedAsync(client);
        var id = projected.GetProperty("_id").GetString();

        (await client.PutAsJsonAsync("/api/v1/profile", projected)).StatusCode.Should().Be(HttpStatusCode.OK);

        var stored = await GetAsync(client, "/api/v1/profiles");
        stored.EnumerateArray().Should().ContainSingle().Which.GetProperty("_id").GetString().Should().Be(id);
        (await GetAsync(client, $"/api/v1/profile/{id}")).GetArrayLength().Should().Be(1);
        (await GetAsync(client, "/api/v1/profile")).GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task V3Patch_OfTheProjectedDocument_StoresItWithThePatch()
    {
        var client = CreateAuthenticatedClient();
        await SeedSchedulesAsync(client);
        var id = (await ProjectedAsync(client)).GetProperty("_id").GetString();

        var patched = await client.PatchAsJsonAsync($"/api/v3/profile/{id}", new { enteredBy = "someone" });

        patched.StatusCode.Should().Be(HttpStatusCode.OK, await patched.Content.ReadAsStringAsync());
        var stored = (await GetAsync(client, $"/api/v3/profile/{id}")).GetProperty("result");
        stored.GetProperty("enteredBy").GetString().Should().Be("someone");
        stored.GetProperty("store").EnumerateObject().Single().Value.GetProperty("basal")[0].GetProperty("value").GetDouble().Should().Be(0.8);
    }

    [Fact]
    public async Task V3Put_OfTheProjectedDocument_StoresIt()
    {
        var client = CreateAuthenticatedClient();
        await SeedSchedulesAsync(client);
        var projected = await ProjectedAsync(client);
        var id = projected.GetProperty("_id").GetString();

        (await client.PutAsJsonAsync($"/api/v3/profile/{id}", projected)).StatusCode.Should().Be(HttpStatusCode.Created);

        var searched = (await GetAsync(client, "/api/v3/profile")).GetProperty("result");
        searched.EnumerateArray().Should().ContainSingle().Which.GetProperty("_id").GetString().Should().Be(id);
    }

    [Fact]
    public async Task AnUploadedDocument_MakesTheProjectionDisappear()
    {
        var client = CreateAuthenticatedClient();
        await SeedSchedulesAsync(client);
        var projectedId = (await ProjectedAsync(client)).GetProperty("_id").GetString();

        (await client.PostAsJsonAsync("/api/v1/profile", new
        {
            _id = UploadedId,
            defaultProfile = "Uploaded",
            startDate = "2026-02-01T00:00:00.000Z",
            mills = DateTimeOffset.Parse("2026-02-01T00:00:00Z").ToUnixTimeMilliseconds(),
            store = new Dictionary<string, object>
            {
                ["Uploaded"] = new
                {
                    dia = 4,
                    basal = new[] { new { time = "00:00", value = 1.5, timeAsSeconds = 0 } },
                    carbratio = new[] { new { time = "00:00", value = 9, timeAsSeconds = 0 } },
                    sens = new[] { new { time = "00:00", value = 30, timeAsSeconds = 0 } },
                    target_low = new[] { new { time = "00:00", value = 80, timeAsSeconds = 0 } },
                    target_high = new[] { new { time = "00:00", value = 120, timeAsSeconds = 0 } },
                    units = "mg/dl",
                    timezone = "UTC",
                },
            },
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var served = await GetAsync(client, "/api/v1/profile");
        var only = served.EnumerateArray().Should().ContainSingle().Subject;
        only.GetProperty("_id").GetString().Should().Be(UploadedId).And.NotBe(projectedId);
        (await GetAsync(client, "/api/v1/profile/current")).GetProperty("_id").GetString().Should().Be(UploadedId);
    }
}
