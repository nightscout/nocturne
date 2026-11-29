using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Tests.GoldenFiles.Infrastructure;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.GoldenFiles;

/// <summary>
/// A V3 read answers a caller's out-of-range time bound as an empty read, and an argument
/// exception from a service as a 500 that does not repeat the exception's message.
/// </summary>
public class V3ArgumentRefusalPipelineTests : GoldenFileTestBase
{
    public V3ArgumentRefusalPipelineTests(GoldenFileWebAppFactory factory) : base(factory) { }

    [Theory]
    [InlineData("/api/v3/entries?date$gte=-99999999999999")]
    [InlineData("/api/v3/entries?date$lte=99999999999999999")]
    [InlineData("/api/v3/entries?date$gte=99999999999999999")]
    [InlineData("/api/v3/treatments?created_at$gte=-99999999999999")]
    [InlineData("/api/v3/treatments?created_at$lte=99999999999999999")]
    [InlineData("/api/v3/treatments?created_at$gte=99999999999999999")]
    public async Task AnOutOfRangeTimeBound_IsNotAServerError(string url)
    {
        var response = await Client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/api/v3/entries?date$gte=99999999999999999", 0)]
    [InlineData("/api/v3/entries?date$lte=-99999999999999", 0)]
    [InlineData("/api/v3/entries?date$gte=-99999999999999", 1)]
    [InlineData("/api/v3/treatments?created_at$gte=99999999999999999", 0)]
    [InlineData("/api/v3/treatments?created_at$lte=-99999999999999", 0)]
    [InlineData("/api/v3/treatments?created_at$gte=-99999999999999", 1)]
    public async Task AnOutOfRangeTimeBound_ReadsNothingOrEverythingAsTheWindowDecides(string url, int expected)
    {
        await SeedSensorGlucose(new SensorGlucoseEntity
        {
            Id = Guid.NewGuid(),
            TenantId = GoldenTenantId,
            LegacyId = "aaaaaaaaaaaaaaaaaaaaa001",
            Timestamp = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc),
            Mgdl = 120,
            Direction = "Flat",
            SysCreatedAt = DateTime.UtcNow,
            SysUpdatedAt = DateTime.UtcNow,
        });
        await SeedBolus();

        var response = await Client.GetAsync(url);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        body.RootElement.GetProperty("result").GetArrayLength().Should().Be(expected);
    }

    [Theory]
    [InlineData("find[created_at][$gte]=99999999999999999", 0)]
    [InlineData("find[created_at][$lte]=-99999999999999", 0)]
    [InlineData("find[created_at][$gte]=-99999999999999", 1)]
    public async Task AnOutOfRangeTimeBound_CountsTreatmentsAsTheWindowDecides(string find, int expected)
    {
        await SeedBolus();

        var response = await Client.GetAsync($"/api/v1/count/treatments/where?{find}");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var counted = body.RootElement.GetArrayLength() == 0
            ? 0
            : body.RootElement[0].GetProperty("count").GetInt32();
        counted.Should().Be(expected);
    }

    [Theory]
    [InlineData("/api/v3/entries?sgv$gt=1e400")]
    [InlineData("/api/v3/treatments?carbs$gt=1e400")]
    [InlineData("/api/v3/devicestatus?uploaderBattery$gt=1e400")]
    public async Task ANonFiniteFilterValue_IsRefusedAs400WithTheActionsBody(string url)
    {
        var response = await Client.GetAsync(url);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.RootElement.GetProperty("status").GetInt32().Should().Be(400);
        body.RootElement.GetProperty("message").GetString().Should().Be("Invalid request parameters");
    }

    [Fact]
    public async Task AnArgumentExceptionFromAService_Answers500WithoutItsMessage()
    {
        const string serviceMessage = "a service rejected its own argument";
        var entries = new Mock<IEntryService>();
        entries
            .Setup(s => s.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException(serviceMessage));
        using var factory = Factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddScoped(_ => entries.Object)));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("Accept", "application/json");

        var response = await client.GetAsync("/api/v3/entries");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        body.Should().NotContain(serviceMessage);
        JsonDocument.Parse(body).RootElement.GetProperty("status").GetInt32().Should().Be(500);
    }

    private async Task SeedBolus()
    {
        using var scope = Factory.Services.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>()
            .CreateForTenantAsync(GoldenTenantId);
        db.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = GoldenTenantId,
            Timestamp = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc),
            DataSource = "test",
            SyncIdentifier = "window-bolus",
            Insulin = 5.0,
        });
        await db.SaveChangesAsync();
    }
}
