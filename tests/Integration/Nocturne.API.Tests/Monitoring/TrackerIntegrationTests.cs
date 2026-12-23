using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Monitoring;

/// <summary>
/// Integration tests for the v4 tracker endpoints at
/// <c>/api/v4/trackers</c>.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class TrackerIntegrationTests : ApiIntegrationTestBase
{
    private Guid _tenantId;
    private string _accessToken = null!;

    public TrackerIntegrationTests(
        ApiIntegrationTestFixture fixture,
        ITestOutputHelper output)
        : base(fixture, output) { }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();

        // Provision the tenant
        using var client = CreateAuthenticatedClient();
        var response = await client.GetAsync("/api/v1/status");
        response.StatusCode.Should().Be(HttpStatusCode.OK, "tenant provisioning request should succeed");

        // Seed a subject
        await using var conn = await OpenPostgresAsync();

        _tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        (_, _accessToken) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, _tenantId, "Tracker Test User");

        Log($"Seeded tenant {_tenantId}");
    }

    private static object CreateDefinitionPayload(string name = "Insulin Pen") => new
    {
        name,
        category = "Consumable",
        icon = "syringe",
        lifespanHours = 720,
        mode = "Duration",
        dashboardVisibility = "Always",
        notificationThresholds = new[]
        {
            new
            {
                urgency = "Warn",
                hours = 648,
                displayOrder = 0,
            }
        }
    };

    private static object CreateInstancePayload(string definitionId) => new
    {
        definitionId,
        startNotes = "New pen started"
    };

    private static object CreatePresetPayload(string definitionId) => new
    {
        name = "Quick Pen Start",
        definitionId,
        defaultStartNotes = "Auto-started from preset"
    };

    private async Task<string> CreateDefinitionAndGetIdAsync(HttpClient client, string name = "Insulin Pen")
    {
        var response = await client.PostAsJsonAsync("/api/v4/trackers/definitions", CreateDefinitionPayload(name));
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var content = await response.Content.ReadAsStringAsync();
        var body = JsonSerializer.Deserialize<JsonElement>(content);
        return body.GetProperty("id").GetString()!;
    }

    private async Task<string> StartInstanceAndGetIdAsync(HttpClient client, string definitionId)
    {
        var response = await client.PostAsJsonAsync("/api/v4/trackers/instances", CreateInstancePayload(definitionId));
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var content = await response.Content.ReadAsStringAsync();
        var body = JsonSerializer.Deserialize<JsonElement>(content);
        return body.GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task CreateTrackerDefinition_Returns201()
    {
        // Arrange
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);

        // Act
        var response = await client.PostAsJsonAsync("/api/v4/trackers/definitions", CreateDefinitionPayload());

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var content = await response.Content.ReadAsStringAsync();
        var body = JsonSerializer.Deserialize<JsonElement>(content);

        body.GetProperty("id").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task CreateTrackerDefinition_Unauthenticated_Returns401()
    {
        // Arrange
        var payload = CreateDefinitionPayload();

        // Act
        var response = await ApiClient.PostAsJsonAsync("/api/v4/trackers/definitions", payload);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task GetTrackerDefinitions_ReturnsCreated()
    {
        // Arrange
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);
        await client.PostAsJsonAsync("/api/v4/trackers/definitions", CreateDefinitionPayload());

        // Act
        var response = await client.GetAsync("/api/v4/trackers/definitions");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var body = JsonSerializer.Deserialize<JsonElement>(content);

        body.ValueKind.Should().Be(JsonValueKind.Array);
        body.GetArrayLength().Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task StartTrackerInstance_Returns201()
    {
        // Arrange
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);
        var definitionId = await CreateDefinitionAndGetIdAsync(client);

        // Act
        var response = await client.PostAsJsonAsync("/api/v4/trackers/instances", CreateInstancePayload(definitionId));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var content = await response.Content.ReadAsStringAsync();
        var body = JsonSerializer.Deserialize<JsonElement>(content);

        body.GetProperty("id").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task CompleteTrackerInstance_Returns200()
    {
        // Arrange
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);
        var definitionId = await CreateDefinitionAndGetIdAsync(client);
        var instanceId = await StartInstanceAndGetIdAsync(client, definitionId);

        var completePayload = new
        {
            reason = "Completed",
            completionNotes = "Pen used up"
        };

        // Act
        var response = await client.PutAsJsonAsync($"/api/v4/trackers/instances/{instanceId}/complete", completePayload);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetActiveInstances_ReturnsRunning()
    {
        // Arrange
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);
        var definitionId = await CreateDefinitionAndGetIdAsync(client);
        await StartInstanceAndGetIdAsync(client, definitionId);

        // Act
        var response = await client.GetAsync("/api/v4/trackers/instances");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var body = JsonSerializer.Deserialize<JsonElement>(content);

        body.ValueKind.Should().Be(JsonValueKind.Array);
        body.GetArrayLength().Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task ARunEnteredAfterTheFact_ReadsBackARecordedTimeAfterItsStart()
    {
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);
        var definitionId = await CreateDefinitionAndGetIdAsync(client);
        var startedAt = DateTime.UtcNow.AddHours(-6);
        var start = await client.PostAsJsonAsync("/api/v4/trackers/instances", new { definitionId, startedAt });
        start.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        await AssertRecordedAfterStartAsync("/api/v4/trackers/instances");
        (await client.PutAsJsonAsync($"/api/v4/trackers/instances/{id}/complete", new { reason = "Completed" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await AssertRecordedAfterStartAsync("/api/v4/trackers/instances/history");

        async Task AssertRecordedAfterStartAsync(string path)
        {
            var run = (await client.GetFromJsonAsync<JsonElement>(path)).EnumerateArray()
                .Single(i => i.GetProperty("id").GetString() == id);
            run.GetProperty("recordedAt").GetDateTime().Should().BeAfter(startedAt.AddHours(5));
        }
    }

    [Fact]
    public async Task ApplyingAPreset_StoresTheReasonGivenForTheRunItReplaces()
    {
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);
        var definitionId = await CreateDefinitionAndGetIdAsync(client);
        var start = await client.PostAsJsonAsync(
            "/api/v4/trackers/instances", new { definitionId, startedAt = DateTime.UtcNow.AddHours(-6) });
        var id = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        var preset = await client.PostAsJsonAsync("/api/v4/trackers/presets", CreatePresetPayload(definitionId));
        var presetId = (await preset.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        var replacement = await client.GetFromJsonAsync<JsonElement>(
            $"/api/v4/trackers/definitions/{definitionId}/replacement");
        replacement.GetProperty("run").GetProperty("id").GetString().Should().Be(id);
        replacement.GetProperty("reason").GetString().Should().Be("ReplacedEarly");

        var unknown = await client.PostAsJsonAsync(
            $"/api/v4/trackers/presets/{presetId}/apply", new { replacedRun = new { instanceId = id, reason = 99 } });
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var unsaid = await client.PostAsJsonAsync(
            $"/api/v4/trackers/presets/{presetId}/apply", new { replacedRun = new { instanceId = id } });
        unsaid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var applied = await client.PostAsJsonAsync(
            $"/api/v4/trackers/presets/{presetId}/apply", new { replacedRun = new { instanceId = id, reason = "Failed" } });
        applied.StatusCode.Should().Be(HttpStatusCode.OK);

        var history = await client.GetFromJsonAsync<JsonElement>("/api/v4/trackers/instances/history");
        history.EnumerateArray().Single(i => i.GetProperty("id").GetString() == id)
            .GetProperty("completionReason").GetString().Should().Be("Failed");
    }

    [Fact]
    public async Task CorrectingARun_MovesItWithinItsCategoryOnly()
    {
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);
        var id = await StartInstanceAndGetIdAsync(client, await CreateDefinitionAndGetIdAsync(client));
        var same = await CreateDefinitionAndGetIdAsync(client, "Second Pen");
        var other = await client.PostAsJsonAsync(
            "/api/v4/trackers/definitions", new { name = "Sensor", category = "Sensor", mode = "Duration" });
        var otherId = (await other.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        var completion = await client.PutAsJsonAsync($"/api/v4/trackers/instances/{id}/complete", new { reason = "Completed" });
        var completedAt = (await completion.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("completedAt").GetString();

        (await client.PutAsJsonAsync($"/api/v4/trackers/instances/{id}", new { definitionId = same }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "the caller read a running run");
        (await client.PutAsJsonAsync($"/api/v4/trackers/instances/{id}", new { definitionId = otherId, completedAt }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var corrected = await client.PutAsJsonAsync(
            $"/api/v4/trackers/instances/{id}", new { definitionId = same, completedAt, startNotes = "left" });

        corrected.StatusCode.Should().Be(HttpStatusCode.OK);
        var run = await corrected.Content.ReadFromJsonAsync<JsonElement>();
        run.GetProperty("definitionName").GetString().Should().Be("Second Pen");
        run.GetProperty("startNotes").GetString().Should().Be("left");
    }

    [Fact]
    public async Task GetUpcomingInstances_FiltersDateRange()
    {
        // Arrange
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);
        var definitionId = await CreateDefinitionAndGetIdAsync(client);
        await StartInstanceAndGetIdAsync(client, definitionId);

        var from = DateTimeOffset.UtcNow.ToString("o");
        var to = DateTimeOffset.UtcNow.AddDays(60).ToString("o");

        // Act
        var response = await client.GetAsync(
            $"/api/v4/trackers/instances/upcoming?from={Uri.EscapeDataString(from)}&to={Uri.EscapeDataString(to)}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var body = JsonSerializer.Deserialize<JsonElement>(content);

        body.ValueKind.Should().Be(JsonValueKind.Array);
    }

    [Fact]
    public async Task CreatePreset_AndApply_StartsInstance()
    {
        // Arrange
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);
        var definitionId = await CreateDefinitionAndGetIdAsync(client);

        // Create preset
        var presetResponse = await client.PostAsJsonAsync("/api/v4/trackers/presets", CreatePresetPayload(definitionId));
        presetResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var presetContent = await presetResponse.Content.ReadAsStringAsync();
        var preset = JsonSerializer.Deserialize<JsonElement>(presetContent);
        var presetId = preset.GetProperty("id").GetString();

        // Act - apply the preset
        var applyResponse = await client.PostAsync($"/api/v4/trackers/presets/{presetId}/apply", null);
        applyResponse.IsSuccessStatusCode.Should().BeTrue();

        // Assert - an instance should now be active
        var instancesResponse = await client.GetAsync("/api/v4/trackers/instances");
        instancesResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var instancesContent = await instancesResponse.Content.ReadAsStringAsync();
        var instances = JsonSerializer.Deserialize<JsonElement>(instancesContent);

        instances.ValueKind.Should().Be(JsonValueKind.Array);
        instances.GetArrayLength().Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task StartAndComplete_RecordTheirDeviceEvents_WithoutMovingTheTrackerAgain()
    {
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);
        var definitionResponse = await client.PostAsJsonAsync("/api/v4/trackers/definitions", new
        {
            name = "CGM Sensor",
            category = "Sensor",
            lifespanHours = 240,
            mode = "Duration",
            triggerEventTypes = new[] { "Sensor Start", "Sensor Change" },
            startEventType = "Sensor Start",
            completionEventType = "Sensor Change",
        });
        definitionResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var definitionId = (await definitionResponse.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("id").GetString()!;
        var instanceId = await StartInstanceAndGetIdAsync(client, definitionId);

        (await RecordedEventTypesAsync(client)).Should().Equal("SensorStart");
        (await RunningInstanceIdsAsync(client, definitionId)).Should().Equal(instanceId);

        var completeResponse = await client.PutAsJsonAsync(
            $"/api/v4/trackers/instances/{instanceId}/complete", new { reason = "Completed" });
        completeResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        (await RecordedEventTypesAsync(client)).Should().BeEquivalentTo("SensorStart", "SensorChange");
        (await RunningInstanceIdsAsync(client, definitionId)).Should().BeEmpty();
    }

    [Fact]
    public async Task CreateDefinition_WithAStartEventTypeThatIsNoDeviceEvent_Returns400()
    {
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);

        var response = await client.PostAsJsonAsync("/api/v4/trackers/definitions", new
        {
            name = "Pen",
            mode = "Duration",
            startEventType = "Meal Bolus",
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("StartEventType");
    }

    private static async Task<List<string>> RecordedEventTypesAsync(HttpClient client)
    {
        var page = await client.GetFromJsonAsync<JsonElement>("/api/v4/observations/device-events?source=tracker");
        return [.. page.GetProperty("data").EnumerateArray().Select(e => e.GetProperty("eventType").GetString()!)];
    }

    private static async Task<List<string>> RunningInstanceIdsAsync(HttpClient client, string definitionId)
    {
        var instances = await client.GetFromJsonAsync<JsonElement>("/api/v4/trackers/instances");
        return
        [
            .. instances.EnumerateArray()
                .Where(i => i.GetProperty("definitionId").GetString() == definitionId)
                .Select(i => i.GetProperty("id").GetString()!),
        ];
    }
}
