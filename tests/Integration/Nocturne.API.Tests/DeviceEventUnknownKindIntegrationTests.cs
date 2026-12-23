using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Infrastructure.Data.Entities.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A stored device event kind this build does not know, on PostgreSQL: it reads as <c>Unknown</c> on v4, as
/// its stored text on the legacy treatments read, and counts as no kind of change anywhere.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class DeviceEventUnknownKindIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string FutureKind = "FutureKindOfChange";

    private async Task SeedAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        db.DeviceEvents.Add(new DeviceEventEntity
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTime.UtcNow.AddHours(-3),
            EventType = FutureKind,
            DataSource = "test",
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task The_row_reads_as_Unknown_on_v4_and_is_not_a_site_change()
    {
        await SeedAsync();

        var all = await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v4/observations/device-events");
        var siteChanges = await AuthenticatedClient.GetFromJsonAsync<JsonElement>(
            "/api/v4/observations/device-events?eventType=SiteChange");

        all.GetProperty("data").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("eventType").GetString().Should().Be("Unknown");
        siteChanges.GetProperty("data").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task The_legacy_treatments_read_serves_the_stored_kind_as_its_event_type()
    {
        await SeedAsync();

        var treatments = await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v1/treatments?count=10");

        treatments.EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("eventType").GetString().Should().Be(FutureKind);
    }

    [Theory]
    [InlineData("cannula")]
    [InlineData("insulin")]
    [InlineData("battery")]
    public async Task No_age_card_finds_the_row(string card)
    {
        await SeedAsync();

        var age = await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"/api/v4/deviceage/{card}");

        age.GetProperty("found").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task The_sensor_age_card_finds_no_sensor_in_the_row()
    {
        await SeedAsync();

        var age = await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v4/deviceage/sensor");

        age.GetProperty("Sensor Start").GetProperty("found").GetBoolean().Should().BeFalse();
        age.GetProperty("Sensor Change").GetProperty("found").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_v4_write_of_Unknown_is_refused_and_stores_nothing()
    {
        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v4/observations/device-events", new
        {
            timestamp = DateTimeOffset.UtcNow.AddHours(-1),
            eventType = "Unknown",
            dataSource = "test",
        });

        response.IsSuccessStatusCode.Should().BeFalse();
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.DeviceEvents.CountAsync()).Should().Be(0);
    }
}
