using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.Driver;
using Nocturne.API.Services.Migration;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Migration;

/// <summary>
/// What an import stores as each record's data source, in both modes, and how treatments that share a
/// <c>syncIdentifier</c> are stored once the import names a source.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class MigrationImportSourceIntegrationTests : ApiIntegrationTestBase, IClassFixture<MigrationTestFixture>
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly MigrationTestFixture _migration;

    public MigrationImportSourceIntegrationTests(
        ApiIntegrationTestFixture fixture, MigrationTestFixture migration, ITestOutputHelper output)
        : base(fixture, output)
    {
        _migration = migration;
    }

    private static JsonObject Entry() => new()
    {
        ["_id"] = "65f0000000000000000000e1",
        ["type"] = "sgv",
        ["sgv"] = 123,
        ["date"] = 1780272000000,
        ["dateString"] = "2026-06-01T00:00:00.000Z",
        ["device"] = "xDrip-DexcomG6",
    };

    private static JsonObject Bolus(string id, long date, string? syncIdentifier = null)
    {
        var treatment = new JsonObject
        {
            ["_id"] = id,
            ["eventType"] = "Correction Bolus",
            ["insulin"] = 2,
            ["created_at"] = DateTimeOffset.FromUnixTimeMilliseconds(date).ToString("o"),
            ["mills"] = date,
        };
        if (syncIdentifier is not null)
            treatment["syncIdentifier"] = syncIdentifier;
        return treatment;
    }

    [Fact]
    public async Task An_api_import_stores_its_source_on_entries_and_doses_and_stores_two_documents_sharing_a_syncIdentifier_as_one_dose()
    {
        var entries = new JsonArray(Entry());
        var treatments = new JsonArray(
            Bolus("65f0000000000000000000b1", 1780272600000, "loop-dose-1"),
            Bolus("65f0000000000000000000b2", 1780272600000, "loop-dose-1"));
        await using var source = await FakeNightscout.StartAsync(new Dictionary<string, Func<HttpContext, Task<string>>>
        {
            ["/api/v1/entries.json"] = FakeNightscout.Body(() => entries.ToJsonString()),
            ["/api/v1/treatments.json"] = FakeNightscout.Body(() => treatments.ToJsonString()),
        });

        await RunToCompletionAsync(new StartMigrationRequest
        {
            Mode = MigrationMode.Api,
            NightscoutUrl = source.Url,
            Collections = ["entries", "treatments"],
        });

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.SensorGlucose.Select(s => s.DataSource).ToListAsync()).Should().Equal(DataSources.NightscoutApiImport);
        var boluses = await db.Boluses.Select(b => b.DataSource).ToListAsync();
        boluses.Should().OnlyContain(s => s == DataSources.NightscoutApiImport);
        boluses.Should().HaveCount(1, "the sync key now exists, so the second document updates the first");
    }

    [Fact]
    public async Task An_import_started_from_a_connector_stores_only_what_is_on_there()
    {
        var meal = Bolus("65f0000000000000000000b3", 1780272600000);
        (meal["eventType"], meal["carbs"], meal["notes"]) = ("Meal Bolus", 30, "a note");
        var treatments = new JsonArray(Bolus("65f0000000000000000000b1", 1780272900000), meal);
        await using var source = await FakeNightscout.StartAsync(new Dictionary<string, Func<HttpContext, Task<string>>>
        {
            ["/api/v1/treatments.json"] = FakeNightscout.Body(() => treatments.ToJsonString()),
        });

        // Started as the controller does, since a caller cannot name what is off.
        var tenant = new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false);
        await using var scope = TenantJobScope.Open(Fixture.Services, tenant, "test:import-from-connector");
        using var reach = PrivateAddressPermit.Enter([source.Url]);
        var job = await scope.ServiceProvider.GetRequiredService<IMigrationJobService>().StartMigrationAsync(
            new StartMigrationRequest
            {
                Mode = MigrationMode.Api,
                NightscoutUrl = source.Url,
                Collections = ["treatments"],
                SwitchedOff = [SyncDataType.Boluses],
            },
            tenant, starter: null);
        await WaitForEndAsync(job.Id);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Boluses.CountAsync()).Should().Be(0);
        (await db.CarbIntakes.Select(c => c.Carbs).ToListAsync()).Should().Equal(30);
        (await db.Notes.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_mongo_import_stores_its_source_on_entries_and_doses()
    {
        var databaseName = $"nightscout_source_{Guid.NewGuid():N}";
        var database = new MongoClient(_migration.MongoConnectionString).GetDatabase(databaseName);
        await database.GetCollection<BsonDocument>("entries").InsertOneAsync(BsonDocument.Parse(Entry().ToJsonString())
            .Set("_id", ObjectId.Parse("65f0000000000000000000e1")));
        await database.GetCollection<BsonDocument>("treatments").InsertOneAsync(BsonDocument.Parse(Bolus("x", 1780272600000).ToJsonString())
            .Set("_id", ObjectId.Parse("65f0000000000000000000b1")));

        await RunToCompletionAsync(new StartMigrationRequest
        {
            Mode = MigrationMode.MongoDb,
            MongoConnectionString = _migration.MongoConnectionString,
            MongoDatabaseName = databaseName,
            Collections = ["entries", "treatments"],
        });

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.SensorGlucose.Select(s => s.DataSource).ToListAsync()).Should().Equal(DataSources.MongoDbImport);
        (await db.Boluses.Select(b => b.DataSource).ToListAsync()).Should().Equal(DataSources.MongoDbImport);
    }

    [Fact]
    public async Task A_mongo_import_stores_its_source_on_device_statuses()
    {
        var databaseName = $"nightscout_source_{Guid.NewGuid():N}";
        var database = new MongoClient(_migration.MongoConnectionString).GetDatabase(databaseName);
        await database.GetCollection<BsonDocument>("devicestatus").InsertOneAsync(new BsonDocument
        {
            ["_id"] = ObjectId.Parse("65f0000000000000000000d1"),
            ["device"] = "openaps://phone",
            ["created_at"] = "2026-06-01T00:00:00.000Z",
            ["uploaderBattery"] = 81,
        });

        await RunToCompletionAsync(new StartMigrationRequest
        {
            Mode = MigrationMode.MongoDb,
            MongoConnectionString = _migration.MongoConnectionString,
            MongoDatabaseName = databaseName,
            Collections = ["devicestatus"],
        });

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.UploaderSnapshots.Select(s => s.DataSource).ToListAsync()).Should().Equal(DataSources.MongoDbImport);
    }

    private async Task RunToCompletionAsync(StartMigrationRequest request)
    {
        var start = await AuthenticatedClient.PostAsJsonAsync("/api/v4/migration/start", request);
        start.StatusCode.Should().Be(HttpStatusCode.Accepted, await start.Content.ReadAsStringAsync());
        await WaitForEndAsync((await start.Content.ReadFromJsonAsync<MigrationJobInfo>(JsonOptions))!.Id);
    }

    private async Task WaitForEndAsync(Guid job)
    {
        await MigrationJobPump.RunAsync(Fixture);

        var status = await Eventually.ValueAsync(
            "the migration job to end",
            async () =>
            {
                var current = await AuthenticatedClient.GetFromJsonAsync<MigrationJobStatus>(
                    $"/api/v4/migration/{job}/status", JsonOptions);
                return current!.State is MigrationJobState.Completed or MigrationJobState.Failed ? current : null;
            },
            step: TimeSpan.FromMilliseconds(250));

        status.State.Should().Be(MigrationJobState.Completed);
    }
}
