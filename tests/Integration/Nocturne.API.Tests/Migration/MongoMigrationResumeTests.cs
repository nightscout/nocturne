using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Nocturne.API.Services.Migration;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Migration;

/// <summary>
/// A MongoDB import goes on inside a collection from the last <c>_id</c> it dealt with, and what it reads twice it
/// stores once. The slices here have no length, so each ends after one batch.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class MongoMigrationResumeTests : ApiIntegrationTestBase, IClassFixture<MigrationTestFixture>
{
    private static readonly DateTime Start = new(2026, 2, 2, 2, 40, 0, DateTimeKind.Utc);

    private readonly MigrationTestFixture _migration;
    private readonly string _databaseName = $"nightscout_resume_{Guid.NewGuid():N}";

    public MongoMigrationResumeTests(
        ApiIntegrationTestFixture fixture, MigrationTestFixture migration, ITestOutputHelper output) : base(fixture, output)
    {
        _migration = migration;
    }

    private IMongoDatabase Source => new MongoClient(_migration.MongoConnectionString).GetDatabase(_databaseName);

    private TenantContext Tenant =>
        new(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, IsDemo: false);

    private MigrationJobService Service => new(
        NullLogger<MigrationJobService>.Instance,
        Fixture.Services,
        Fixture.Services.GetRequiredService<IConfiguration>(),
        Fixture.Services.GetRequiredService<INocturneDbContextFactory>(),
        Fixture.Services.GetRequiredService<ISecretEncryptionService>(),
        TimeProvider.System)
    {
        SliceLength = TimeSpan.Zero,
    };

    private NocturneDbContext Database() => Fixture.CreateDbContext(Fixture.TenantId);

    private async Task<Guid> StartAsync(string collection) => (await Service.StartMigrationAsync(
        new StartMigrationRequest
        {
            Mode = MigrationMode.MongoDb,
            MongoConnectionString = _migration.MongoConnectionString,
            MongoDatabaseName = _databaseName,
            Collections = [collection],
        },
        Tenant,
        starter: null)).Id;

    private Task<bool> RunSliceAsync(CancellationToken ct = default) => Service.RunSliceAsync(Tenant, ct);

    /// <returns>How many slices ended with the run unfinished.</returns>
    private async Task<int> RunToEndAsync()
    {
        var slices = 0;
        while (await RunSliceAsync())
            (++slices).Should().BeLessThan(20, "each slice gets further than the one before");
        return slices;
    }

    private async Task<CollectionProgress> CompletedAsync(Guid jobId, string collection)
    {
        var status = await Service.GetStatusAsync(Fixture.TenantId, jobId);
        status.State.Should().Be(MigrationJobState.Completed);
        status.HasFailures.Should().BeFalse();
        return status.CollectionProgress[collection];
    }

    private async Task<MigrationRunEntity> RunRecordAsync(Guid jobId)
    {
        await using var db = Database();
        return await db.MigrationRuns.AsNoTracking().SingleAsync(r => r.Id == jobId);
    }

    private async Task StoreCheckpointAsync(Guid jobId, Func<JsonObject, bool> rewrite)
    {
        await using var db = Database();
        var run = await db.MigrationRuns.SingleAsync(r => r.Id == jobId);
        var checkpoint = JsonNode.Parse(run.Checkpoint!)!.AsObject();
        rewrite(checkpoint).Should().BeTrue("the checkpoint holds what the test takes out of it");
        run.Checkpoint = checkpoint.ToJsonString();
        await db.SaveChangesAsync();
    }

    private static BsonDocument Status(BsonValue id, int minute) => new()
    {
        ["_id"] = id,
        ["device"] = "openaps://phone",
        ["created_at"] = new BsonDateTime(Start.AddMinutes(minute)),
        ["uploaderBattery"] = 81,
    };

    private Task SeedStatusesAsync(IEnumerable<BsonValue> ids) =>
        Source.GetCollection<BsonDocument>("devicestatus").InsertManyAsync(ids.Select(Status));

    private static BsonValue ObjectIdOf(int n) => ObjectId.Parse(n.ToString("x24"));

    private static BsonValue TextIdOf(int n) => $"upload-{n:d5}";

    /// <summary>
    /// The text ids sort before the ObjectIds, and one slice ends among the text ids, so the next has to go on into
    /// a type that <c>$gt</c> of a text does not match.
    /// </summary>
    [Fact]
    public async Task ACollectionWithIdsOfTwoTypes_IsReadOnceOverSeveralSlices()
    {
        BsonValue[] ids = [.. Enumerable.Range(1, 1500).SelectMany(n => new[] { ObjectIdOf(n), TextIdOf(n) })];
        await SeedStatusesAsync(ids);
        var job = await StartAsync("devicestatus");

        (await RunSliceAsync()).Should().BeTrue();
        var live = await Service.GetStatusAsync(Fixture.TenantId, job);
        live.State.Should().Be(MigrationJobState.Running);
        live.CollectionProgress["devicestatus"].DocumentsMigrated.Should().Be(MigrationJob.DeviceStatusPageSize);
        live.CollectionProgress["devicestatus"].TotalDocuments.Should().Be(ids.Length);
        live.CollectionProgress["devicestatus"].IsComplete.Should().BeFalse();

        (await RunToEndAsync()).Should().Be(2, "each of the three batches ends a slice, the first one above");

        var progress = await CompletedAsync(job, "devicestatus");
        progress.DocumentsMigrated.Should().Be(ids.Length, "no document is read twice");
        progress.RecordsStored.Should().Be(ids.Length);
        progress.TotalDocuments.Should().Be(ids.Length);
        await using var db = Database();
        (await db.UploaderSnapshots.Select(s => s.LegacyId!).ToListAsync())
            .Should().BeEquivalentTo(ids.Select(id => id.ToString()));
    }

    /// <summary>
    /// The slice that reads the copy did not read the record it names by its <c>identifier</c>, so it has to ask
    /// the source for it.
    /// </summary>
    [Fact]
    public async Task ACopyWhoseRecordAnEarlierSliceRead_IsLeftOut()
    {
        var copy = Status(ObjectIdOf(MigrationJob.DeviceStatusPageSize + 1), 1);
        copy["identifier"] = ObjectIdOf(1).ToString();
        copy["uploaderBattery"] = 42;
        await SeedStatusesAsync(Enumerable.Range(1, MigrationJob.DeviceStatusPageSize).Select(ObjectIdOf));
        await Source.GetCollection<BsonDocument>("devicestatus").InsertOneAsync(copy);
        var job = await StartAsync("devicestatus");

        (await RunToEndAsync()).Should().Be(2);

        await CompletedAsync(job, "devicestatus");
        await using var db = Database();
        (await db.UploaderSnapshots.CountAsync()).Should().Be(MigrationJob.DeviceStatusPageSize);
        (await db.UploaderSnapshots.CountAsync(s => s.Battery == 42)).Should().Be(0);
    }

    /// <summary>
    /// A process that dies after it stored a batch and before it stored the checkpoint leaves the record as it was,
    /// so the batch is read again.
    /// </summary>
    [Theory]
    [InlineData("devicestatus")]
    [InlineData("profile")]
    [InlineData("food")]
    public async Task ABatchReadAgainAfterACrash_IsStoredOnce(string collection)
    {
        await SeedAsync(collection);
        var job = await StartAsync(collection);
        var before = await RunRecordAsync(job);
        (await RunSliceAsync()).Should().BeTrue();
        var stored = await StoredAsync(collection);
        stored.Should().HaveCount(2);

        await using (var db = Database())
        {
            var run = await db.MigrationRuns.SingleAsync(r => r.Id == job);
            (run.State, run.Checkpoint, run.CollectionOutcomes, run.Revision) =
                (before.State, before.Checkpoint, before.CollectionOutcomes, before.Revision);
            await db.SaveChangesAsync();
        }
        await RunToEndAsync();

        (await CompletedAsync(job, collection)).DocumentsFailed.Should().Be(0);
        (await StoredAsync(collection)).Should().BeEquivalentTo(stored);
    }

    /// <summary>The copy an older write-back left under a uuid gives way to the one sent since, wherever each lies.</summary>
    [Theory]
    [InlineData("profile")]
    [InlineData("food")]
    public async Task AnOlderCopyOfADocumentWriteBackSentSince_IsNotImported(string collection)
    {
        const string uuid = "0194f6a0-7c1e-7d3a-9b2f-5e4d3c2b1a09";
        await SeedAsync(collection);
        var source = Source.GetCollection<BsonDocument>(collection);
        var older = await source.Find(d => d["_id"] == ObjectIdOf(1)).SingleAsync();
        await source.DeleteOneAsync(d => d["_id"] == ObjectIdOf(1));
        older["_id"] = uuid.ToUpperInvariant();
        var sent = older.DeepClone().AsBsonDocument;
        sent["_id"] = ObjectId.Parse("0194f6a07c1e7d3a9b2f5e4d");
        sent["identifier"] = uuid;
        if (collection == "food")
            sent["carbs"] = 20;
        else
            sent["store"]["Day"]["dia"] = 6;
        await source.InsertManyAsync([older, sent]);

        await StartAsync(collection);
        await RunToEndAsync();

        await using var db = Database();
        if (collection == "food")
            (await db.Foods.Select(f => f.Carbs).ToListAsync()).Should().BeEquivalentTo([10d, 20d]);
        else
            (await db.TherapySettings.Select(t => t.Dia).ToListAsync()).Should().BeEquivalentTo(new double?[] { 5, 6 });
    }

    /// <summary>
    /// The store is held while a batch waits to be written, and the host stops there. The batch was not stored, so
    /// the run may not count it as read or as failed.
    /// </summary>
    [Theory]
    [InlineData("devicestatus", "uploader_snapshots")]
    [InlineData("profile", "therapy_settings")]
    [InlineData("food", "foods")]
    public async Task ABatchTheHostStoppedInTheMiddleOf_IsReadAgain(string collection, string table)
    {
        await SeedAsync(collection);
        var job = await StartAsync(collection);

        await using (var holder = new NpgsqlConnection(Fixture.MigratorConnectionString))
        {
            await holder.OpenAsync();
            await using var hold = await holder.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand($"LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE", holder, hold))
                await command.ExecuteNonQueryAsync();

            using var stop = new CancellationTokenSource();
            var slice = RunSliceAsync(stop.Token);
            await using var waiting = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE relation = @table::regclass AND NOT granted)", holder, hold);
            waiting.Parameters.AddWithValue("table", table);
            await Eventually.UntilAsync("the slice to wait for the table", async () => (bool)(await waiting.ExecuteScalarAsync())!);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slice);
        }

        (await RunRecordAsync(job)).State.Should().Be(nameof(MigrationJobState.Running));
        await RunToEndAsync();

        var progress = await CompletedAsync(job, collection);
        progress.DocumentsMigrated.Should().Be(2);
        progress.DocumentsFailed.Should().Be(0);
        (await StoredAsync(collection)).Should().HaveCount(2);
    }

    /// <summary>
    /// The store takes no write of one document. Its part, or it alone where each document is stored on its own, is
    /// left out and the collection says so, and the next import brings it across.
    /// </summary>
    [Theory]
    [InlineData("entries", "sensor_glucose", "legacy_id", 2 * MigrationJob.StorePartSize + 5, MigrationJob.StorePartSize)]
    [InlineData("profile", "therapy_settings", "legacy_id", 2, 1)]
    [InlineData("food", "foods", "original_id", 2, 1)]
    public async Task DocumentsThatCouldNotBeStored_GiveACauseAndAreImportedAgain(
        string collection, string table, string idColumn, int documents, int failed)
    {
        if (collection == "entries")
        {
            await Source.GetCollection<BsonDocument>(collection).InsertManyAsync(Enumerable.Range(1, documents).Select(n => new BsonDocument
            {
                ["_id"] = ObjectIdOf(n),
                ["type"] = "sgv",
                ["sgv"] = 120,
                ["date"] = new DateTimeOffset(Start.AddMinutes(-5 * n)).ToUnixTimeMilliseconds(),
            }));
        }
        else
        {
            await SeedAsync(collection);
        }

        MigrationJobStatus status;
        await ExecuteAsMigratorAsync(
            $"ALTER TABLE {table} ADD CONSTRAINT takes_no_second CHECK ({idColumn} NOT LIKE '{ObjectIdOf(2)}%') NOT VALID");
        try
        {
            var job = await StartAsync(collection);
            await RunToEndAsync();
            status = await Service.GetStatusAsync(Fixture.TenantId, job);
        }
        finally
        {
            await ExecuteAsMigratorAsync($"ALTER TABLE {table} DROP CONSTRAINT takes_no_second");
        }

        status.State.Should().Be(MigrationJobState.Completed);
        status.HasUnimportedCollections.Should().BeTrue();
        var progress = status.CollectionProgress[collection];
        progress.FailureCause.Should().Be(MigrationFailureCause.Internal);
        (progress.DocumentsMigrated, progress.DocumentsFailed).Should().Be((documents - failed, failed));
        (await CountAsync()).Should().Be(documents - failed);

        var again = await StartAsync(collection);
        await RunToEndAsync();

        (await CompletedAsync(again, collection)).DocumentsFailed.Should().Be(0);
        (await CountAsync()).Should().Be(documents);

        async Task<int> CountAsync()
        {
            await using var db = Database();
            return collection switch
            {
                "entries" => await db.SensorGlucose.CountAsync(),
                "profile" => await db.TherapySettings.CountAsync(),
                _ => await db.Foods.CountAsync(),
            };
        }
    }

    private async Task ExecuteAsMigratorAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(Fixture.MigratorConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// A version that knew no position left the counts of the collection it was in and none, or, where it took over
    /// from one that did, the tally of the pull without it. Either way the collection starts over.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACheckpointWithoutAPosition_StartsTheCollectionOver(bool keepsThePull)
    {
        await SeedStatusesAsync(Enumerable.Range(1, 1200).Select(ObjectIdOf));
        var job = await StartAsync("devicestatus");
        (await RunSliceAsync()).Should().BeTrue();
        await StoreCheckpointAsync(job, checkpoint => keepsThePull
            ? checkpoint["pulls"]!["devicestatus"]!.AsObject().Remove("position")
            : checkpoint["pulls"]!.AsObject().Remove("devicestatus"));

        await RunToEndAsync();

        var progress = await CompletedAsync(job, "devicestatus");
        progress.DocumentsMigrated.Should().Be(1200, "what was read before is tallied again, not twice");
        progress.TotalDocuments.Should().Be(1200);
        await using var db = Database();
        (await db.UploaderSnapshots.CountAsync()).Should().Be(1200);
    }

    /// <summary>
    /// Of every type and every edge value a server takes as an <c>_id</c>: the documents after each position are
    /// those that sort after it.
    /// </summary>
    [Fact]
    public async Task EveryPosition_IsFollowedByAllThatSortsAfterIt()
    {
        BsonValue[] ids =
        [
            BsonMinKey.Value, BsonNull.Value, double.NaN, double.NegativeInfinity, -1, 0.5, 7L,
            new BsonDecimal128(Decimal128.Parse("7.5")), double.PositiveInfinity, "", "a", "a\0b", "b",
            new BsonDocument(), new BsonDocument("a", 1), new BsonBinaryData([1, 2]),
            new BsonBinaryData(Guid.Parse("0197a000-0000-7000-8000-000000000001"), GuidRepresentation.Standard),
            ObjectId.Empty, ObjectIdOf(5), false, true, new BsonDateTime(-1), new BsonDateTime(long.MaxValue),
            new BsonTimestamp(1, 2), new BsonJavaScript("x"), new BsonJavaScriptWithScope("x", new BsonDocument("a", 1)),
            BsonMaxKey.Value,
        ];
        var collection = Source.GetCollection<BsonDocument>("ids");
        foreach (var id in ids)
            await collection.InsertOneAsync(new BsonDocument("_id", id), new InsertOneOptions());
        await collection.InsertOneAsync(new BsonDocument("_id", BsonSymbolTable.Lookup("symbol")));

        async Task<List<BsonValue>> AfterAsync(string? position) =>
            (await collection.Find(MongoIdPosition.After(position)).Sort(new BsonDocument("_id", 1)).ToListAsync())
            .ConvertAll(d => d["_id"]);

        var sorted = await AfterAsync(null);
        sorted.Should().HaveCount(ids.Length + 1);
        for (var i = 0; i < sorted.Count; i++)
        {
            var after = await AfterAsync(MongoIdPosition.Of(new BsonDocument("_id", sorted[i])));
            after.Should().Equal(sorted.Skip(i + 1), "the position is {0} ({1})", i, sorted[i].BsonType);
        }
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("/a/")]
    [InlineData("undefined")]
    public async Task ATypeThePositionDoesNotName_IsNoIdAtAll(string id)
    {
        var insert = () => Source.GetCollection<BsonDocument>("refused")
            .InsertOneAsync(BsonDocument.Parse($$"""{ "_id": {{id}} }"""));

        await insert.Should().ThrowAsync<MongoWriteException>();
    }

    /// <summary>A resumed read starts at the position: an index scan that began anywhere else would read the collection again.</summary>
    [Fact]
    public async Task AReadFromAPosition_ExaminesOnlyWhatFollowsIt()
    {
        await SeedStatusesAsync(Enumerable.Range(1, 1000).SelectMany(n => new[] { ObjectIdOf(n), TextIdOf(n) }));

        foreach (var (last, following) in new[] { (TextIdOf(900), 1100), (ObjectIdOf(900), 100) })
        {
            var explained = await Source.RunCommandAsync<BsonDocument>(new BsonDocument
            {
                ["explain"] = new BsonDocument
                {
                    ["find"] = "devicestatus",
                    ["filter"] = MongoIdPosition.After(MongoIdPosition.Of(new BsonDocument("_id", last))),
                    ["sort"] = new BsonDocument("_id", 1),
                },
                ["verbosity"] = "executionStats",
            });

            var read = explained["executionStats"];
            read["nReturned"].ToInt32().Should().Be(following);
            read["totalDocsExamined"].ToInt32().Should().Be(following);
        }
    }

    private Task SeedAsync(string collection) => Source.GetCollection<BsonDocument>(collection).InsertManyAsync(
        Enumerable.Range(1, 2).Select(n => collection switch
        {
            "devicestatus" => Status(ObjectIdOf(n), n),
            "profile" => new BsonDocument
            {
                ["_id"] = ObjectIdOf(n),
                ["defaultProfile"] = "Day",
                ["startDate"] = $"2026-06-0{n}T00:00:00.000Z",
                ["units"] = "mg/dl",
                ["store"] = new BsonDocument("Day", BsonDocument.Parse(
                    """{ "dia": 5, "basal": [{ "time": "00:00", "value": 1 }], "carbratio": [{ "time": "00:00", "value": 10 }] }""")),
            },
            _ => new BsonDocument { ["_id"] = ObjectIdOf(n), ["type"] = "food", ["name"] = $"Food {n}", ["carbs"] = 10 },
        }));

    /// <summary>The row and record ids a collection's documents were stored as, over every table its writer fills here.</summary>
    private async Task<List<string>> StoredAsync(string collection)
    {
        await using var db = Database();
        if (collection == "devicestatus")
            return await db.UploaderSnapshots.Select(s => s.Id + " " + s.LegacyId).ToListAsync();
        if (collection == "food")
            return await db.Foods.Select(f => f.Id + " " + f.OriginalId).ToListAsync();

        (await db.BasalSchedules.CountAsync()).Should().Be(2);
        (await db.CarbRatioSchedules.CountAsync()).Should().Be(2);
        return await db.TherapySettings.Select(s => s.Id + " " + s.LegacyId).ToListAsync();
    }
}
