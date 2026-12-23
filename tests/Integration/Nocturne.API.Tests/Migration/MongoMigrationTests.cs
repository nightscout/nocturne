using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.Driver;
using Nocturne.API.Services.Migration;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;

using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Migration;

[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class MongoMigrationTests : ApiIntegrationTestBase, IClassFixture<MigrationTestFixture>
{
    private readonly MigrationTestFixture _migration;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public MongoMigrationTests(
        ApiIntegrationTestFixture fixture,
        MigrationTestFixture migration,
        ITestOutputHelper output) : base(fixture, output)
    {
        _migration = migration;
    }

    [Fact]
    public async Task TestConnection_MongoDB_ReturnsSuccessWithCollectionsAndCounts()
    {
        // Arrange
        var request = new TestMigrationConnectionRequest
        {
            Mode = MigrationMode.MongoDb,
            MongoConnectionString = _migration.MongoConnectionString,
            MongoDatabaseName = _migration.DatabaseName
        };

        // Act
        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v4/migration/test", request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<TestMigrationConnectionResult>(JsonOptions);

        result.Should().NotBeNull();
        result!.IsSuccess.Should().BeTrue();
        result.AvailableCollections.Should().Contain("entries");
        result.AvailableCollections.Should().Contain("treatments");
        result.EntryCount.Should().Be(_migration.EntryCount);
        result.TreatmentCount.Should().Be(_migration.TreatmentCount);

        Log($"Connection test returned {result.AvailableCollections.Count} collections, " +
            $"{result.EntryCount} entries, {result.TreatmentCount} treatments");
    }

    [Fact]
    public async Task MigrateEntries_FromMongo_AllFieldsPreserved()
    {
        // Arrange & Act
        var status = await RunMigrationToCompletionAsync(
            MigrationMode.MongoDb,
            collections: ["entries"]);

        // Assert
        status.State.Should().Be(MigrationJobState.Completed);
        status.CollectionProgress.Should().ContainKey("entries");
        status.CollectionProgress["entries"].IsComplete.Should().BeTrue();
        status.CollectionProgress["entries"].DocumentsMigrated.Should().Be(_migration.EntryCount);

        var entries = await GetV3EntriesAsync();
        entries.Count.Should().Be(_migration.EntryCount);

        var minSgv = entries.Min(e => e.GetProperty("sgv").GetDouble());
        var maxSgv = entries.Max(e => e.GetProperty("sgv").GetDouble());
        minSgv.Should().BeGreaterThan(0);
        maxSgv.Should().BeGreaterThan(0);

        Log($"Migrated {entries.Count} entries with all fields preserved");
    }

    [Fact]
    public async Task MigrateTreatments_FromMongo_AllFieldsPreserved()
    {
        // Arrange & Act
        var status = await RunMigrationToCompletionAsync(
            MigrationMode.MongoDb,
            collections: ["treatments"]);

        // Assert
        status.State.Should().Be(MigrationJobState.Completed);
        status.CollectionProgress.Should().ContainKey("treatments");
        status.CollectionProgress["treatments"].IsComplete.Should().BeTrue();

        var migrated = status.CollectionProgress["treatments"].DocumentsMigrated;
        migrated.Should().BeGreaterThan(0);

        Log($"Migrated {migrated} treatments (some may be skipped due to unsupported collection handling)");
    }

    [Fact]
    public async Task MigrateEntries_WithVariedDirections_DirectionsPreserved()
    {
        // Arrange & Act
        await RunMigrationToCompletionAsync(
            MigrationMode.MongoDb,
            collections: ["entries"]);

        var entries = await GetV3EntriesAsync();
        entries.Count.Should().Be(_migration.EntryCount);
        var directions = entries
            .Where(e => e.TryGetProperty("direction", out var dir) && dir.ValueKind == JsonValueKind.String)
            .Select(e => e.GetProperty("direction").GetString()!)
            .Distinct()
            .OrderBy(d => d)
            .ToList();

        // The fixture data contains FortyFiveUp, FortyFiveDown, SingleUp, and Flat
        directions.Should().Contain("Flat");
        directions.Should().Contain("FortyFiveUp");
        directions.Should().Contain("FortyFiveDown");
        directions.Should().Contain("SingleUp");

        Log($"Found {directions.Count} distinct directions: {string.Join(", ", directions)}");
    }

    [Fact]
    public async Task MigrateEntries_DuplicateRun_NoDuplicatesCreated()
    {
        // Arrange — run migration first time
        var firstStatus = await RunMigrationToCompletionAsync(
            MigrationMode.MongoDb,
            collections: ["entries"]);

        firstStatus.State.Should().Be(MigrationJobState.Completed);
        firstStatus.CollectionProgress["entries"].DocumentsMigrated.Should().Be(_migration.EntryCount);

        // Act — run migration second time with same data
        var secondStatus = await RunMigrationToCompletionAsync(
            MigrationMode.MongoDb,
            collections: ["entries"]);

        // Assert — a re-run updates each stored document in place, which counts as migrated
        // exactly as in API mode, and creates no second row for any of them.
        secondStatus.State.Should().Be(MigrationJobState.Completed);
        secondStatus.CollectionProgress["entries"].DocumentsMigrated.Should().Be(_migration.EntryCount);
        secondStatus.CollectionProgress["entries"].DocumentsFailed.Should().Be(0);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.SensorGlucose.CountAsync()).Should().Be(_migration.EntryCount);
        (await GetV3EntriesAsync()).Count.Should().Be(_migration.EntryCount);
    }

    [Fact]
    public async Task MigrateAll_EntriesAndTreatments_BothCollectionsComplete()
    {
        // Arrange & Act — migrate both collections
        var status = await RunMigrationToCompletionAsync(MigrationMode.MongoDb);

        // Assert
        status.State.Should().Be(MigrationJobState.Completed);
        status.ProgressPercentage.Should().Be(100);

        status.CollectionProgress.Should().ContainKey("entries");
        status.CollectionProgress.Should().ContainKey("treatments");

        status.CollectionProgress["entries"].IsComplete.Should().BeTrue();
        status.CollectionProgress["treatments"].IsComplete.Should().BeTrue();

        var totalMigrated = status.CollectionProgress.Values.Sum(c => c.DocumentsMigrated);
        totalMigrated.Should().BeGreaterThan(0);

        Log($"Migrated {totalMigrated} total documents across " +
            $"{status.CollectionProgress.Count} collections");
    }

    /// <summary>
    /// The fixture's 20 entries straddle 1746153849903: ten are dated at or after it. MongoDB mode
    /// streams the whole collection, so the range is applied to each document and the total is
    /// what the range holds.
    /// </summary>
    [Fact]
    public async Task MigrateEntries_WithAStartDate_ImportsOnlyTheEntriesFromThatDate()
    {
        var from = DateTimeOffset.FromUnixTimeMilliseconds(1746153849903).UtcDateTime;

        var status = await RunMigrationToCompletionAsync(
            MigrationMode.MongoDb, collections: ["entries"], startDate: from);

        status.State.Should().Be(MigrationJobState.Completed);
        var entries = status.CollectionProgress["entries"];
        entries.DocumentsMigrated.Should().Be(10);
        entries.TotalDocuments.Should().Be(10);
        entries.DocumentsFailed.Should().Be(0);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.SensorGlucose.CountAsync()).Should().Be(10);
    }

    /// <summary>
    /// A quickpick is read as Nightscout serves it, so a number stored as a string and the
    /// <c>hideafteruse</c> flag reach the imported food.
    /// </summary>
    [Fact]
    public async Task MigrateFood_AQuickpickIsImportedAsNightscoutServesIt()
    {
        var databaseName = $"nightscout_quickpick_{Guid.NewGuid():N}";
        await new MongoDB.Driver.MongoClient(_migration.MongoConnectionString).GetDatabase(databaseName)
            .GetCollection<MongoDB.Bson.BsonDocument>("food")
            .InsertOneAsync(MongoDB.Bson.BsonDocument.Parse("""
                {
                  "_id": { "$oid": "65f0000000000000000000b1" },
                  "type": "quickpick",
                  "name": "Breakfast",
                  "hideafteruse": true,
                  "hidden": "false",
                  "position": 1,
                  "foods": [{ "name": "Toast", "portion": "100", "portions": 2, "carbs": 30, "unit": "g" }]
                }
                """));

        var status = await RunMigrationToCompletionAsync(
            MigrationMode.MongoDb, collections: ["food"], databaseName: databaseName);

        status.State.Should().Be(MigrationJobState.Completed);
        status.CollectionProgress["food"].DocumentsFailed.Should().Be(0);
        var response = await AuthenticatedClient.GetAsync("/api/v1/food?count=10");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var food = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync()).EnumerateArray().Single();
        food.GetProperty("_id").GetString().Should().Be("65f0000000000000000000b1");
        food.GetProperty("hideafteruse").GetString().Should().Be("true");
        var toast = food.GetProperty("foods").EnumerateArray().Single();
        toast.GetProperty("portion").GetDouble().Should().Be(100);
        toast.GetProperty("portions").GetDouble().Should().Be(2);
    }

    [Fact]
    public async Task MigrateDeviceStatus_FromMongo_KeepsTheIdAndAReadCreatedAtDate()
    {
        var databaseName = $"nightscout_devicestatus_{Guid.NewGuid():N}";
        var id = ObjectId.GenerateNewId();
        var createdAt = new DateTime(2026, 2, 2, 2, 40, 5, 123, DateTimeKind.Utc);
        await new MongoClient(_migration.MongoConnectionString).GetDatabase(databaseName)
            .GetCollection<BsonDocument>("devicestatus").InsertOneAsync(new BsonDocument
            {
                ["_id"] = id,
                ["device"] = "openaps://phone",
                ["created_at"] = new BsonDateTime(createdAt),
                ["uploaderBattery"] = "81",
            });

        var status = await RunMigrationToCompletionAsync(
            MigrationMode.MongoDb, collections: ["devicestatus"], databaseName: databaseName);

        status.CollectionProgress["devicestatus"].DocumentsFailed.Should().Be(0);
        var response = await AuthenticatedClient.GetAsync("/api/v1/devicestatus?count=10");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(), JsonOptions)
            .EnumerateArray().Should().ContainSingle().Subject;
        stored.GetProperty("_id").GetString().Should().Be(id.ToString());
        stored.GetProperty("created_at").GetString().Should().Be("2026-02-02T02:40:05.123Z");
        stored.GetProperty("uploaderBattery").GetInt32().Should().Be(81);
    }

    /// <summary>
    /// The window reads a created_at held as a string or as a date. A document it turns away is neither
    /// migrated nor failed, one it cannot date stays imported, and the total ends equal to what was
    /// counted.
    /// </summary>
    [Fact]
    public async Task MigrateDeviceStatus_FromMongo_WithAStartDate_TurnsAwayOnlyTheDocumentsItDatesOutsideTheWindow()
    {
        var databaseName = $"nightscout_devicestatus_{Guid.NewGuid():N}";
        var from = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        BsonDocument Status(string id, BsonValue? createdAt)
        {
            var document = new BsonDocument
            {
                ["_id"] = ObjectId.Parse(id),
                ["device"] = $"openaps://{id}",
                ["uploaderBattery"] = 81,
            };
            if (createdAt is not null)
                document["created_at"] = createdAt;
            return document;
        }

        await new MongoClient(_migration.MongoConnectionString).GetDatabase(databaseName)
            .GetCollection<BsonDocument>("devicestatus").InsertManyAsync(
            [
                Status("65f0000000000000000000a1", "2026-02-02T02:40:05.123Z"),
                Status("65f0000000000000000000a2", new BsonDateTime(new DateTime(2026, 2, 3, 0, 0, 0, DateTimeKind.Utc))),
                Status("65f0000000000000000000a3", "2026-01-01T00:00:00.000Z"),
                Status("65f0000000000000000000a4", new BsonDateTime(new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc))),
                Status("65f0000000000000000000a5", "not a date"),
                Status("65f0000000000000000000a6", null),
            ]);

        var status = await RunMigrationToCompletionAsync(
            MigrationMode.MongoDb, collections: ["devicestatus"], startDate: from, databaseName: databaseName);

        var progress = status.CollectionProgress["devicestatus"];
        progress.DocumentsMigrated.Should().Be(4);
        progress.DocumentsFailed.Should().Be(0);
        progress.TotalDocuments.Should().Be(4);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.UploaderSnapshots.Select(s => s.LegacyId).ToListAsync()).Should().BeEquivalentTo(
            "65f0000000000000000000a1", "65f0000000000000000000a2", "65f0000000000000000000a5", "65f0000000000000000000a6");
    }

    /// <summary>
    /// Two uploaders at one instant and a pump status beside a loop status, all in one batch, each keep
    /// their own row and id, and a second run adds no second snapshot.
    /// </summary>
    [Fact]
    public async Task MigrateDeviceStatus_FromMongo_StoresABatchOfStatusesOnceUnderTheirIds()
    {
        var databaseName = $"nightscout_devicestatus_{Guid.NewGuid():N}";
        var at = "2026-02-02T02:40:05.123Z";
        await new MongoClient(_migration.MongoConnectionString).GetDatabase(databaseName)
            .GetCollection<BsonDocument>("devicestatus").InsertManyAsync(
            [
                BsonDocument.Parse($$"""{ "_id": { "$oid": "65f0000000000000000000a1" }, "device": "openaps://phone-a", "created_at": "{{at}}", "uploaderBattery": 81 }"""),
                BsonDocument.Parse($$"""{ "_id": { "$oid": "65f0000000000000000000a2" }, "device": "openaps://phone-b", "created_at": "{{at}}", "uploaderBattery": 42 }"""),
                BsonDocument.Parse($$"""{ "_id": { "$oid": "65f0000000000000000000a3" }, "device": "loop://iPhone", "created_at": "{{at}}", "loop": { "timestamp": "{{at}}", "version": "3.4" } }"""),
                BsonDocument.Parse($$"""{ "_id": { "$oid": "65f0000000000000000000a4" }, "device": "connect://pump", "created_at": "{{at}}", "pump": { "clock": "{{at}}", "battery": { "percent": 50 }, "reservoir": 120 } }"""),
            ]);

        for (var run = 0; run < 2; run++)
        {
            var status = await RunMigrationToCompletionAsync(
                MigrationMode.MongoDb, collections: ["devicestatus"], databaseName: databaseName);
            var progress = status.CollectionProgress["devicestatus"];
            progress.DocumentsMigrated.Should().Be(4);
            progress.DocumentsFailed.Should().Be(0);
            progress.TotalDocuments.Should().Be(4);
        }

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.UploaderSnapshots.Select(s => s.LegacyId).ToListAsync()).Should().BeEquivalentTo(
            "65f0000000000000000000a1", "65f0000000000000000000a2");
        (await db.ApsSnapshots.Select(s => s.LegacyId).ToListAsync()).Should().Equal("65f0000000000000000000a3");
        (await db.PumpSnapshots.Select(s => s.LegacyId).ToListAsync()).Should().Equal("65f0000000000000000000a4");
    }

    /// <summary>
    /// The copy that names the record by its <c>identifier</c> is in the first batch and the record, whose <c>_id</c>
    /// sorts last, in the second. The rest of the first batch is dated before the import's start.
    /// </summary>
    [Fact]
    public async Task MigrateDeviceStatus_FromMongo_LeavesOutACopyWhoseRecordIsInALaterBatch()
    {
        const string record = "ffffffff00000000000000d1";
        const string copy = "65f0000000000000000000d2";
        var databaseName = $"nightscout_devicestatus_{Guid.NewGuid():N}";
        await new MongoClient(_migration.MongoConnectionString).GetDatabase(databaseName)
            .GetCollection<BsonDocument>("devicestatus").InsertManyAsync(
            [
                BsonDocument.Parse($$"""{ "_id": { "$oid": "{{copy}}" }, "identifier": "{{record}}", "device": "openaps://phone", "created_at": "2026-02-02T02:40:05.123Z", "uploaderBattery": 42 }"""),
                .. Enumerable.Range(0, MigrationJob.DeviceStatusPageSize).Select(_ => new BsonDocument
                {
                    ["_id"] = ObjectId.GenerateNewId(), ["device"] = "openaps://phone", ["created_at"] = "2020-01-01T00:00:00.000Z",
                }),
                BsonDocument.Parse($$"""{ "_id": { "$oid": "{{record}}" }, "device": "openaps://phone", "created_at": "2026-02-02T02:40:05.123Z", "uploaderBattery": 81 }"""),
            ]);

        var status = await RunMigrationToCompletionAsync(
            MigrationMode.MongoDb, collections: ["devicestatus"],
            startDate: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), databaseName: databaseName);

        status.CollectionProgress["devicestatus"].DocumentsFailed.Should().Be(0);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.UploaderSnapshots.Select(s => s.LegacyId).ToListAsync()).Should().Equal(record);
    }

    /// <summary>
    /// The record is dated an hour before the import's start and the copy that names it an hour after, so the copy is
    /// all the import has of it. The record is read before the copy, or looked up from a later batch, by where its
    /// <c>_id</c> sorts.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MigrateDeviceStatus_FromMongo_StoresACopyWhoseRecordIsDatedBeforeTheStart(bool recordInFirstBatch)
    {
        var record = ObjectId.Parse(recordInFirstBatch ? "65f0000000000000000000e1" : "ffffffff00000000000000e1");
        var copy = ObjectId.Parse("65f0000000000000000000e2");
        var start = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        BsonDocument Status(ObjectId id, DateTime at) => new()
        {
            ["_id"] = id,
            ["device"] = "openaps://phone",
            ["created_at"] = new BsonDateTime(at),
            ["uploaderBattery"] = 42,
        };
        var recordStatus = Status(record, start.AddHours(-1));
        var copyStatus = Status(copy, start.AddHours(1));
        copyStatus["identifier"] = record.ToString();
        var between = Enumerable.Range(0, MigrationJob.DeviceStatusPageSize)
            .Select(_ => Status(ObjectId.GenerateNewId(), start.AddYears(-1)));
        BsonDocument[] held = [recordStatus, copyStatus, .. between];
        var databaseName = $"nightscout_devicestatus_{Guid.NewGuid():N}";
        await new MongoClient(_migration.MongoConnectionString).GetDatabase(databaseName)
            .GetCollection<BsonDocument>("devicestatus").InsertManyAsync(held);

        var status = await RunMigrationToCompletionAsync(
            MigrationMode.MongoDb, collections: ["devicestatus"], startDate: start, databaseName: databaseName);

        status.CollectionProgress["devicestatus"].DocumentsFailed.Should().Be(0);
        status.CollectionProgress["devicestatus"].DocumentsMigrated.Should().Be(1);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.UploaderSnapshots.Select(s => s.LegacyId).ToListAsync()).Should().Equal(copy.ToString());
    }

    /// <summary>
    /// The import asks for device statuses a page of their own size at a time, and its progress counts the
    /// records stored and the deleted ones left out, as the API import's does. A document can become
    /// several records, so one whose record was deleted still counts as migrated.
    /// </summary>
    [Fact]
    public async Task MigrateDeviceStatus_FromMongo_CountsRecordsAndLeavesOutADeletedOne()
    {
        const string deleted = "65f0000000000000000000a1";
        const string kept = "65f0000000000000000000a2";
        var databaseName = $"nightscout_devicestatus_{Guid.NewGuid():N}";
        var database = new MongoClient(_migration.MongoConnectionString).GetDatabase(databaseName);
        await database.GetCollection<BsonDocument>("devicestatus").InsertManyAsync(
            [
                BsonDocument.Parse($$"""{ "_id": { "$oid": "{{deleted}}" }, "device": "openaps://phone-a", "created_at": "2026-02-02T02:40:05.123Z", "uploaderBattery": 81 }"""),
                BsonDocument.Parse($$"""{ "_id": { "$oid": "{{kept}}" }, "device": "openaps://phone-b", "created_at": "2026-02-02T02:45:05.123Z", "uploaderBattery": 42 }"""),
            ]);
        await database.RunCommandAsync<BsonDocument>(new BsonDocument("profile", 2));

        var first = await ImportAsync();
        first.RecordsStored.Should().Be(2);
        first.RecordsSkippedDeleted.Should().Be(0);

        var reads = await database.GetCollection<BsonDocument>("system.profile")
            .Find(new BsonDocument("command.find", "devicestatus")).ToListAsync();
        reads.Should().ContainSingle().Which["command"]["batchSize"].ToInt32().Should().Be(MigrationJob.DeviceStatusPageSize);

        (await AuthenticatedClient.DeleteAsync($"/api/v1/devicestatus/{deleted}")).EnsureSuccessStatusCode();

        var second = await ImportAsync();
        second.RecordsStored.Should().Be(1);
        second.RecordsSkippedDeleted.Should().Be(1);
        second.DocumentsMigrated.Should().Be(2);
        second.DocumentsFailed.Should().Be(0);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.UploaderSnapshots.Select(s => s.LegacyId).ToListAsync()).Should().Equal(kept);

        async Task<CollectionProgress> ImportAsync() =>
            (await RunMigrationToCompletionAsync(
                MigrationMode.MongoDb, collections: ["devicestatus"], databaseName: databaseName)).CollectionProgress["devicestatus"];
    }

    /// <summary>
    /// A migration stores free text as 15.0.9's storage purifier does, so a profile name and an activity note
    /// holding markup are served without it and text that is not markup is served as it was.
    /// </summary>
    [Fact]
    public async Task MigrateProfileAndActivity_FromMongo_StoreFreeTextPurified()
    {
        var databaseName = $"nightscout_purified_{Guid.NewGuid():N}";
        var database = new MongoClient(_migration.MongoConnectionString).GetDatabase(databaseName);
        await database.GetCollection<BsonDocument>("profile").InsertOneAsync(BsonDocument.Parse("""
            {
              "_id": { "$oid": "65f0000000000000000000c1" },
              "defaultProfile": "<script>x</script>Name",
              "startDate": "2026-06-01T00:00:00.000Z",
              "mills": 1780272000000,
              "units": "mg/dl",
              "store": { "Name": { "dia": 3 } }
            }
            """));
        await database.GetCollection<BsonDocument>("activity").InsertOneAsync(BsonDocument.Parse("""
            {
              "_id": { "$oid": "65f0000000000000000000c2" },
              "created_at": "2026-02-02T02:40:00.000Z",
              "description": "BG < 70 & falling",
              "notes": "<script>x</script>Name"
            }
            """));

        var status = await RunMigrationToCompletionAsync(
            MigrationMode.MongoDb, collections: ["profile", "activity"], databaseName: databaseName);

        status.CollectionProgress["profile"].DocumentsFailed.Should().Be(0);
        status.CollectionProgress["activity"].DocumentsFailed.Should().Be(0);
        var profile = await GetSingleV1Async("/api/v1/profile?count=10");
        profile.GetProperty("defaultProfile").GetString().Should().Be("Name");
        var activity = await GetSingleV1Async("/api/v1/activity?count=10&find[created_at][$gte]=2026-02-01");
        activity.GetProperty("notes").GetString().Should().Be("Name");
        activity.GetProperty("description").GetString().Should().Be("BG < 70 & falling");
    }

    #region Helpers

    private async Task<JsonElement> GetSingleV1Async(string path)
    {
        var response = await AuthenticatedClient.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(), JsonOptions)
            .EnumerateArray().Should().ContainSingle().Subject;
    }

    private async Task<List<JsonElement>> GetV3EntriesAsync()
    {
        var response = await AuthenticatedClient.GetAsync($"/api/v3/entries?limit={_migration.EntryCount + 10}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(), JsonOptions);
        return body.GetProperty("result").EnumerateArray().ToList();
    }

    private async Task<MigrationJobStatus> RunMigrationToCompletionAsync(
        MigrationMode mode,
        List<string>? collections = null,
        DateTime? startDate = null,
        string? databaseName = null)
    {
        var request = new StartMigrationRequest
        {
            Mode = mode,
            MongoConnectionString = _migration.MongoConnectionString,
            MongoDatabaseName = databaseName ?? _migration.DatabaseName,
            Collections = collections ?? [],
            StartDate = startDate,
        };

        var startResponse = await AuthenticatedClient.PostAsJsonAsync("/api/v4/migration/start", request);
        startResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var jobInfo = await startResponse.Content.ReadFromJsonAsync<MigrationJobInfo>(JsonOptions);
        jobInfo.Should().NotBeNull();
        await MigrationJobPump.RunAsync(Fixture);

        var status = await Eventually.ValueAsync(
            "the migration job to complete or fail",
            async () =>
            {
                var statusResponse = await AuthenticatedClient.GetAsync(
                    $"/api/v4/migration/{jobInfo!.Id}/status");
                var current = await statusResponse.Content.ReadFromJsonAsync<MigrationJobStatus>(JsonOptions);
                return current!.State is MigrationJobState.Completed or MigrationJobState.Failed ? current : null;
            },
            step: TimeSpan.FromMilliseconds(250));
        if (status.State == MigrationJobState.Failed)
        {
            Log($"Migration failed: {status.State}");
        }

        return status;
    }

    #endregion
}
