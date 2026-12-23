using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A v1 edit of a record a V4 client stored keeps the sync key it was stored with when the edit sends
/// none, so the client's next upload of that key updates the record rather than storing it again.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class V1EditKeepsSyncKeyIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private readonly DateTimeOffset _at = DateTimeOffset.UtcNow.AddHours(-2);

    [Fact]
    public async Task A_temp_basal_keeps_its_sync_key_through_a_v1_put()
    {
        var source = $"loop-{Guid.NewGuid():N}";
        var id = await PostAsync("/api/v4/insulin/temp-basals", new { timestamp = _at, rate = 1.25, durationMinutes = 30, dataSource = source, syncIdentifier = "tb-1" });

        await PutAsync(id, new Dictionary<string, object>
        {
            ["_id"] = id.ToString(),
            ["eventType"] = "Temp Basal",
            ["created_at"] = _at.ToString("O"),
            ["absolute"] = 2.0,
            ["duration"] = 30,
        });

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            (await db.TempBasals.AsNoTracking().ToListAsync()).Should().ContainSingle()
                .Which.Should().Match<Nocturne.Infrastructure.Data.Entities.V4.TempBasalEntity>(
                    r => r.Rate == 2.0 && r.DataSource == source && r.SyncIdentifier == "tb-1");
        }

        await PostAsync("/api/v4/insulin/temp-basals", new { timestamp = _at, rate = 1.5, durationMinutes = 30, dataSource = source, syncIdentifier = "tb-1" });

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.TempBasals.AsNoTracking().CountAsync()).Should().Be(1, "the re-upload names the stored record by its sync key");
    }

    [Fact]
    public async Task A_bolus_keeps_its_sync_key_through_a_v1_put()
    {
        var source = $"loop-{Guid.NewGuid():N}";
        var id = await PostAsync("/api/v4/insulin/boluses", new { timestamp = _at, insulin = 1.5, dataSource = source, syncIdentifier = "bolus-1" });

        await PutAsync(id, new Dictionary<string, object>
        {
            ["_id"] = id.ToString(),
            ["eventType"] = "Correction Bolus",
            ["created_at"] = _at.ToString("O"),
            ["insulin"] = 2.0,
        });

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            (await db.Boluses.AsNoTracking().ToListAsync()).Should().ContainSingle()
                .Which.Should().Match<Nocturne.Infrastructure.Data.Entities.V4.BolusEntity>(
                    r => r.Insulin == 2.0 && r.DataSource == source && r.SyncIdentifier == "bolus-1");
        }

        await PostAsync("/api/v4/insulin/boluses", new { timestamp = _at, insulin = 1.5, dataSource = source, syncIdentifier = "bolus-1" });

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.Boluses.AsNoTracking().CountAsync()).Should().Be(1, "the re-upload names the stored record by its sync key");
    }

    private async Task<Guid> PostAsync(string route, object body)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync(route, body);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task PutAsync(Guid id, Dictionary<string, object> treatment)
    {
        var response = await AuthenticatedClient.PutAsJsonAsync($"/api/v1/treatments/{id}", treatment);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }
}
