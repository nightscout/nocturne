using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Integration tests for the atomic meal submission endpoint at
/// <c>POST /api/v4/nutrition/meals</c>.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
[Parity]
public class MealsIntegrationTests : ApiIntegrationTestBase
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public MealsIntegrationTests(
        ApiIntegrationTestFixture fixture,
        ITestOutputHelper output
    )
        : base(fixture, output) { }

    [Fact]
    public async Task CreateMeal_NewRecord_Returns201WithCorrelationId()
    {
        using var client = CreateAuthenticatedClient();
        var request = new
        {
            timestamp = DateTimeOffset.UtcNow,
            insulin = 5.5,
            carbs = 45.0,
            dataSource = "nocturne-web",
        };

        var response = await client.PostAsJsonAsync("/api/v4/nutrition/meals", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await response.Content.ReadFromJsonAsync<CreateMealResponse>(JsonOptions);
        body.Should().NotBeNull();
        body!.CorrelationId.Should().NotBeEmpty();
        body.Bolus.CorrelationId.Should().Be(body.CorrelationId);
        body.CarbIntake.CorrelationId.Should().Be(body.CorrelationId);
    }

    [Fact]
    public async Task CreateMeal_FullRetryWithSameSyncIdentifier_Returns200()
    {
        using var client = CreateAuthenticatedClient();
        var request = new
        {
            timestamp = DateTimeOffset.UtcNow,
            insulin = 5.5,
            carbs = 45.0,
            dataSource = "aaps",
            syncIdentifier = Guid.NewGuid().ToString(),
        };

        var first = await client.PostAsJsonAsync("/api/v4/nutrition/meals", request);
        first.StatusCode.Should().Be(HttpStatusCode.Created);

        var second = await client.PostAsJsonAsync("/api/v4/nutrition/meals", request);
        second.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task CreateMeal_RetryWithSameSyncIdentifier_KeepsTheFirstMealsGroup()
    {
        using var client = CreateAuthenticatedClient();
        var request = new
        {
            timestamp = DateTimeOffset.UtcNow,
            insulin = 5.5,
            carbs = 45.0,
            dataSource = "aaps",
            syncIdentifier = Guid.NewGuid().ToString(),
        };
        var first = await (await client.PostAsJsonAsync("/api/v4/nutrition/meals", request))
            .Content.ReadFromJsonAsync<CreateMealResponse>(JsonOptions);

        var second = await (await client.PostAsJsonAsync("/api/v4/nutrition/meals", request))
            .Content.ReadFromJsonAsync<CreateMealResponse>(JsonOptions);

        second!.CorrelationId.Should().Be(first!.CorrelationId);
        second.Bolus.CorrelationId.Should().Be(first.CorrelationId);
        second.CarbIntake.CorrelationId.Should().Be(first.CorrelationId);
    }

    [Fact]
    public async Task CreateMeal_DefaultTimestamp_Returns400()
    {
        using var client = CreateAuthenticatedClient();
        var request = new
        {
            // timestamp omitted (serializes as default)
            insulin = 5.0,
            carbs = 30.0,
        };

        var response = await client.PostAsJsonAsync("/api/v4/nutrition/meals", request);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Carbs_created_with_the_id_the_bolus_was_given_are_served_as_one_Meal_Bolus()
    {
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var bolus = await SendAsync(AuthenticatedClient, HttpMethod.Post, Boluses, new { timestamp = at, insulin = 2.5 });
        await SendAsync(AuthenticatedClient, HttpMethod.Post, Carbs, new { timestamp = at, carbs = 30, correlationId = Group(bolus) });

        await ServesOneMealAsync(insulin: 2.5, carbs: 30);
    }

    [Fact]
    public async Task Editing_the_bolus_without_an_id_keeps_the_pair()
    {
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var bolus = await SendAsync(AuthenticatedClient, HttpMethod.Post, Boluses, new { timestamp = at, insulin = 2.5 });
        await SendAsync(AuthenticatedClient, HttpMethod.Post, Carbs, new { timestamp = at, carbs = 30, correlationId = Group(bolus) });

        await SendAsync(AuthenticatedClient, HttpMethod.Put, $"{Boluses}/{Id(bolus)}", new { timestamp = at, insulin = 3.5 });

        await ServesOneMealAsync(insulin: 3.5, carbs: 30);
    }

    [Fact]
    public async Task A_stored_bolus_without_an_id_takes_that_of_the_carbs_added_to_it()
    {
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var bolus = await SendAsync(AuthenticatedClient, HttpMethod.Post, Boluses, new { timestamp = at, insulin = 2.5 });
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            await db.Boluses.ExecuteUpdateAsync(b => b.SetProperty(x => x.CorrelationId, (Guid?)null));

        var carbs = await SendAsync(AuthenticatedClient, HttpMethod.Post, Carbs, new { timestamp = at, carbs = 30 });
        await SendAsync(
            AuthenticatedClient, HttpMethod.Put, $"{Boluses}/{Id(bolus)}", new { timestamp = at, insulin = 2.5, correlationId = Group(carbs) });

        await ServesOneMealAsync(insulin: 2.5, carbs: 30);
    }

    [Fact]
    public async Task Carbs_a_person_added_to_an_apps_bolus_stay_with_it_when_the_app_sends_the_bolus_again()
    {
        await using var conn = await OpenPostgresAsync();
        var (_, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Meal Editor");
        using var person = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, token);
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        JsonObject Upload(double insulin) => new()
        {
            ["_id"] = "65a1b2c3d4e5f6a7b8c9d0e1",
            ["eventType"] = "Correction Bolus",
            ["created_at"] = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["insulin"] = insulin,
        };
        await UploadAsync(Upload(2.5));

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var group = (await db.Boluses.AsNoTracking().SingleAsync()).CorrelationId;
            group.Should().NotBeNull();
            await SendAsync(person, HttpMethod.Post, Carbs, new { timestamp = at, carbs = 30, correlationId = group });
        }

        await UploadAsync(Upload(2.5));
        await ServesOneMealAsync(insulin: 2.5, carbs: 30);

        await UploadAsync(Upload(3.5));
        await ServesOneMealAsync(insulin: 3.5, carbs: 30);
    }

    private const string Boluses = "/api/v4/insulin/boluses";
    private const string Carbs = "/api/v4/nutrition/carbs";

    private static Guid Id(JsonElement record) => record.GetProperty("id").GetGuid();

    private static Guid Group(JsonElement record) => record.GetProperty("correlationId").GetGuid();

    private static async Task<JsonElement> SendAsync(HttpClient client, HttpMethod method, string route, object body)
    {
        using var request = new HttpRequestMessage(method, route) { Content = JsonContent.Create(body) };
        var response = await client.SendAsync(request);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task UploadAsync(JsonObject treatment)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new JsonArray(treatment));
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task ServesOneMealAsync(double insulin, double carbs)
    {
        var served = (await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v1/treatments?count=10"))
            .EnumerateArray()
            .Select(t => (
                EventType: t.GetProperty("eventType").GetString(),
                Insulin: t.GetProperty("insulin").GetDouble(),
                Carbs: t.GetProperty("carbs").GetDouble()))
            .ToList();

        served.Should().Equal(("Meal Bolus", insulin, carbs));
    }
}
