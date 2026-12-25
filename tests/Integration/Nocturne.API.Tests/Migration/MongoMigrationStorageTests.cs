using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.Driver;
using Nocturne.API.Services.Migration;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Migration;

/// <summary>
/// A MongoDB-mode run must store the entries, treatments and activity it reports as migrated —
/// a count with no rows behind it shows a history that looks complete and has no glucose or
/// insulin in it.
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class MongoMigrationStorageTests : ApiIntegrationTestBase, IClassFixture<MigrationTestFixture>
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly DateTime Start = new(2026, 2, 2, 2, 40, 0, DateTimeKind.Utc);

    private readonly MigrationTestFixture _migration;

    public MongoMigrationStorageTests(
        ApiIntegrationTestFixture fixture,
        MigrationTestFixture migration,
        ITestOutputHelper output) : base(fixture, output)
    {
        _migration = migration;
    }

    private static long Mills(int minutes) =>
        new DateTimeOffset(Start.AddMinutes(minutes)).ToUnixTimeMilliseconds();

    private static string Iso(int minutes) => Start.AddMinutes(minutes).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private async Task<string> SeedAsync(params (string Collection, BsonDocument[] Documents)[] collections)
    {
        var name = $"ns_{Guid.NewGuid():N}";
        using var client = new MongoClient(_migration.MongoConnectionString);
        var database = client.GetDatabase(name);
        foreach (var (collection, documents) in collections)
            await database.GetCollection<BsonDocument>(collection).InsertManyAsync(documents);
        return name;
    }

    [Fact]
    public async Task Default_run_stores_entries_treatments_and_activity_it_counts()
    {
        var database = await SeedAsync(
            ("entries",
            [
                new() { { "_id", ObjectId.GenerateNewId() }, { "type", "sgv" }, { "sgv", 120 }, { "date", Mills(0) }, { "dateString", Iso(0) }, { "direction", "Flat" }, { "device", "synthetic-cgm" } },
                new() { { "_id", ObjectId.GenerateNewId() }, { "type", "sgv" }, { "sgv", 125 }, { "date", Mills(5) }, { "dateString", Iso(5) }, { "direction", "Flat" }, { "device", "synthetic-cgm" } },
                new() { { "_id", ObjectId.GenerateNewId() }, { "type", "mbg" }, { "mbg", 118 }, { "date", Mills(7) }, { "dateString", Iso(7) }, { "device", "synthetic-meter" } },
            ]),
            ("treatments",
            [
                new() { { "_id", ObjectId.GenerateNewId() }, { "eventType", "Correction Bolus" }, { "insulin", 1.5 }, { "created_at", Iso(10) } },
                // A BSON date rather than Nightscout's usual string, which the reader must still date.
                new() { { "_id", ObjectId.GenerateNewId() }, { "eventType", "Carb Correction" }, { "carbs", 20 }, { "created_at", new BsonDateTime(Start.AddMinutes(20)) } },
                new() { { "_id", ObjectId.GenerateNewId() }, { "eventType", "Temp Basal" }, { "absolute", 0.8 }, { "rate", 0.8 }, { "duration", 30 }, { "created_at", Iso(30) } },
            ]),
            ("activity",
            [
                new() { { "_id", ObjectId.GenerateNewId() }, { "bpm", 72 }, { "created_at", Iso(0) } },
                new() { { "_id", ObjectId.GenerateNewId() }, { "bpm", 80 }, { "created_at", Iso(5) } },
            ]));

        var status = await RunToCompletionAsync(database, []);

        status.State.Should().Be(MigrationJobState.Completed);
        status.HasUnimportedCollections.Should().BeFalse();

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.SensorGlucose.CountAsync()).Should().Be(2);
        (await db.MeterGlucose.CountAsync()).Should().Be(1);
        (await db.Boluses.CountAsync()).Should().Be(1);
        (await db.CarbIntakes.CountAsync()).Should().Be(1);
        (await db.TempBasals.CountAsync()).Should().Be(1);
        (await db.HeartRates.CountAsync()).Should().Be(2);

        var entries = status.CollectionProgress["entries"];
        entries.IsComplete.Should().BeTrue();
        entries.DocumentsMigrated.Should().Be(3);
        entries.RecordsStored.Should().Be(3);
        entries.DocumentsFailed.Should().Be(0);

        var treatments = status.CollectionProgress["treatments"];
        treatments.DocumentsMigrated.Should().Be(3);
        treatments.RecordsStored.Should().BeGreaterThanOrEqualTo(3);

        var activity = status.CollectionProgress["activity"];
        activity.DocumentsMigrated.Should().Be(2);
        activity.RecordsStored.Should().Be(2);
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("devicestatus")]
    [InlineData("activity")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task A_document_with_a_long_text_that_cannot_be_cut_fails_alone(string collection)
    {
        var tooLong = new string('x', 300);
        BsonDocument Document(bool refused) => collection switch
        {
            "entries" => new() { { "_id", ObjectId.GenerateNewId() }, { "type", "sgv" }, { "sgv", 120 }, { "date", new DateTimeOffset(Start).ToUnixTimeMilliseconds() + (refused ? 1 : 0) }, { "data_source", refused ? tooLong : "phone" } },
            "devicestatus" => new() { { "_id", refused ? (BsonValue)tooLong : ObjectId.GenerateNewId() }, { "device", "rig" }, { "created_at", Iso(1) }, { "uploader", new BsonDocument("battery", 70) } },
            "activity" => new() { { "_id", refused ? (BsonValue)tooLong : ObjectId.GenerateNewId() }, { "type", "Exercise" }, { "created_at", Iso(1) }, { "duration", 10 } },
            "food" => new() { { "_id", ObjectId.GenerateNewId() }, { "type", "food" }, { "name", refused ? "Rice" : "Oats" }, { "data_source", refused ? tooLong : "phone" } },
            _ => new() { { "_id", ObjectId.GenerateNewId() }, { "defaultProfile", "Default" }, { "startDate", Iso(refused ? 1 : 0) }, { "units", refused ? tooLong : "mg/dl" },
                { "store", new BsonDocument("Default", new BsonDocument { { "dia", 4 }, { "basal", new BsonArray { new BsonDocument { { "time", "00:00" }, { "value", 0.5 } } } } }) } },
        };
        var database = await SeedAsync((collection, [Document(refused: true), Document(refused: false)]));

        var status = await RunToCompletionAsync(database, [collection]);

        var progress = status.CollectionProgress[collection];
        (progress.DocumentsMigrated, progress.DocumentsFailed).Should().Be((1, 1));
    }

    [Fact]
    public async Task A_document_with_an_out_of_range_decimal_fails_alone()
    {
        var database = await SeedAsync(
            ("treatments",
            [
                new() { { "_id", ObjectId.GenerateNewId() }, { "eventType", "Correction Bolus" }, { "insulin", new BsonDecimal128(Decimal128.Parse("1E+100")) }, { "created_at", Iso(10) } },
                new() { { "_id", ObjectId.GenerateNewId() }, { "eventType", "Correction Bolus" }, { "insulin", new BsonDecimal128(2.5m) }, { "created_at", Iso(20) } },
            ]));

        var status = await RunToCompletionAsync(database, ["treatments"]);

        status.State.Should().Be(MigrationJobState.Completed);
        var treatments = status.CollectionProgress["treatments"];
        treatments.DocumentsFailed.Should().Be(1);
        treatments.DocumentsMigrated.Should().Be(1);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Boluses.CountAsync()).Should().Be(1);
    }

    /// <summary>No import can read such a document, so the person is not asked for a new one.</summary>
    [Theory]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task A_food_or_profile_with_an_out_of_range_decimal_gives_no_cause(string collection)
    {
        var outOfRange = new BsonDecimal128(Decimal128.Parse("1E+100"));
        var database = await SeedAsync((collection,
            [new() { { "_id", ObjectId.GenerateNewId() }, { "type", "food" }, { "name", "Oats" }, { "carbs", outOfRange }, { "defaultProfile", "Default" } }]));

        var progress = (await RunToCompletionAsync(database, [collection])).CollectionProgress[collection];

        progress.DocumentsFailed.Should().Be(1);
        progress.FailureCause.Should().BeNull();
    }

    [Fact]
    public async Task A_document_with_an_out_of_range_date_fails_alone()
    {
        var database = await SeedAsync(
            ("treatments",
            [
                new() { { "_id", ObjectId.GenerateNewId() }, { "eventType", "Correction Bolus" }, { "insulin", 1.5 }, { "created_at", new BsonDateTime(long.MaxValue) } },
                new() { { "_id", ObjectId.GenerateNewId() }, { "eventType", "Correction Bolus" }, { "insulin", 2.5 }, { "created_at", Iso(20) } },
            ]));

        var status = await RunToCompletionAsync(database, ["treatments"]);

        status.State.Should().Be(MigrationJobState.Completed);
        var treatments = status.CollectionProgress["treatments"];
        treatments.DocumentsFailed.Should().Be(1);
        treatments.DocumentsMigrated.Should().Be(1);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Boluses.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_collection_MongoDB_mode_cannot_import_is_skipped_not_counted()
    {
        var database = await SeedAsync(
            ("settings", [new() { { "_id", ObjectId.GenerateNewId() }, { "units", "mg/dl" } }]));

        var status = await RunToCompletionAsync(database, ["settings"]);

        var settings = status.CollectionProgress["settings"];
        settings.DocumentsMigrated.Should().Be(0);
        settings.SkipCause.Should().Be(MigrationSkipCause.NotInMongoMode);
        status.HasUnimportedCollections.Should().BeTrue();
    }

    private async Task<MigrationJobStatus> RunToCompletionAsync(string database, List<string> collections)
    {
        var start = await AuthenticatedClient.PostAsJsonAsync("/api/v4/migration/start", new StartMigrationRequest
        {
            Mode = MigrationMode.MongoDb,
            MongoConnectionString = _migration.MongoConnectionString,
            MongoDatabaseName = database,
            Collections = collections,
        });
        start.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var job = await start.Content.ReadFromJsonAsync<MigrationJobInfo>(JsonOptions);
        await MigrationJobPump.RunAsync(Fixture);

        return await Eventually.ValueAsync(
            "the MongoDB migration to finish",
            async () =>
            {
                var status = await AuthenticatedClient.GetFromJsonAsync<MigrationJobStatus>(
                    $"/api/v4/migration/{job!.Id}/status", JsonOptions);
                return status!.State is MigrationJobState.Completed or MigrationJobState.Failed or MigrationJobState.Cancelled
                    ? status
                    : null;
            },
            step: TimeSpan.FromMilliseconds(250));
    }
}
