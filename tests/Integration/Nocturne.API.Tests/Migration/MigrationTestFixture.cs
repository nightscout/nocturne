using System.Text.Json;
using Microsoft.AspNetCore.Http;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Nocturne.Tests.Shared.Infrastructure;
using Testcontainers.MongoDb;
using Xunit;

namespace Nocturne.API.Tests.Integration.Migration;

/// <summary>
/// A MongoDB database of its own, seeded with real Nightscout fixture data, and a lightweight mock
/// Nightscout API server, for testing both migration paths.
/// </summary>
/// <remarks>
/// Every fixture's database is on one MongoDB container per test process, started by the first
/// fixture to need it; a start that fails is tried again by the next fixture. Testcontainers' reaper
/// removes it when the process exits (unless Ryuk is disabled, e.g. TESTCONTAINERS_RYUK_DISABLED).
/// </remarks>
public class MigrationTestFixture : IAsyncLifetime
{
    private static readonly Lock SharedMongoLock = new();
    private static Task<MongoDbContainer>? _sharedMongo;

    private MongoDbContainer? _mongoContainer;
    private FakeNightscout? _mockNightscout;
    private TaskCompletionSource? _entriesGate;

    public const string TestApiSecret = "test-migration-secret-12345";

    /// <summary>The database seeded with the fixture data; no other fixture's tests write to it.</summary>
    public string DatabaseName { get; } = $"nightscout_test_{Guid.NewGuid():N}";

    /// <summary>
    /// MongoDB connection string accessible from the host (where the API under test runs)
    /// </summary>
    public string MongoConnectionString =>
        _mongoContainer?.GetConnectionString() ?? throw new InvalidOperationException("MongoDB not started");

    /// <summary>
    /// URL of the mock Nightscout API server
    /// </summary>
    public string MockNightscoutUrl =>
        _mockNightscout?.Url ?? throw new InvalidOperationException("Mock server not started");

    /// <summary>
    /// Number of entries loaded from fixtures
    /// </summary>
    public int EntryCount { get; private set; }

    /// <summary>
    /// Number of treatments loaded from fixtures
    /// </summary>
    public int TreatmentCount { get; private set; }

    /// <summary>
    /// Holds every request for entries until the returned handle is disposed, so a test can
    /// observe an API migration while it is still running.
    /// </summary>
    public IDisposable HoldEntries()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _entriesGate, gate);
        return new EntriesHold(this, gate);
    }

    private sealed class EntriesHold(MigrationTestFixture fixture, TaskCompletionSource gate) : IDisposable
    {
        public void Dispose()
        {
            Interlocked.CompareExchange(ref fixture._entriesGate, null, gate);
            gate.TrySetResult();
        }
    }

    private static Task<MongoDbContainer> SharedMongoAsync()
    {
        lock (SharedMongoLock)
        {
            if (_sharedMongo is null || _sharedMongo.IsFaulted || _sharedMongo.IsCanceled)
                _sharedMongo = StartMongoAsync();
            return _sharedMongo;
        }
    }

    private static async Task<MongoDbContainer> StartMongoAsync()
    {
        // Without a user: to create one, the image starts a first server and then the real one on the same port,
        // and the second start can find the port still taken.
        var container = new MongoDbBuilder(TestImages.Mongo).WithUsername("").WithPassword("").Build();
        var started = false;
        try
        {
            await ContainerStart.WithinLimitAsync("The MongoDB container of the migration tests", container.StartAsync);
            started = true;
            return container;
        }
        finally
        {
            if (!started)
                await container.DisposeAsync();
        }
    }

    public async Task InitializeAsync()
    {
        _mongoContainer = await SharedMongoAsync();

        // Seed MongoDB with fixture data
        var client = new MongoClient(MongoConnectionString);
        var database = client.GetDatabase(DatabaseName);

        EntryCount = await SeedCollectionAsync(database, "entries", "nightscout-entries.json");
        TreatmentCount = await SeedCollectionAsync(database, "treatments", "nightscout-treatments.json");

        // Start mock Nightscout API server
        await StartMockNightscoutServerAsync();
    }

    public async Task DisposeAsync()
    {
        if (_mockNightscout != null)
            await _mockNightscout.DisposeAsync();

        if (_mongoContainer != null)
        {
            using var client = new MongoClient(MongoConnectionString);
            await client.DropDatabaseAsync(DatabaseName);
        }
    }

    private async Task<int> SeedCollectionAsync(
        IMongoDatabase database,
        string collectionName,
        string fixtureFileName)
    {
        var json = await LoadFixtureAsync(fixtureFileName);
        var documents = BsonSerializer.Deserialize<BsonArray>(json)
            .Select(v => v.AsBsonDocument)
            .ToList();

        if (documents.Count > 0)
        {
            var collection = database.GetCollection<BsonDocument>(collectionName);
            await collection.InsertManyAsync(documents);
        }

        return documents.Count;
    }

    private static async Task<string> LoadFixtureAsync(string fileName)
    {
        var assembly = typeof(MigrationTestFixture).Assembly;
        var basePath = Path.GetDirectoryName(assembly.Location)!;

        // Try file-based loading first (fixture files copied to output)
        var filePath = Path.Combine(basePath, "Migration", "Fixtures", fileName);
        if (File.Exists(filePath))
        {
            return await File.ReadAllTextAsync(filePath);
        }

        // Fallback: search relative to the test project directory
        var projectDir = FindProjectDirectory();
        if (projectDir != null)
        {
            filePath = Path.Combine(projectDir, "Migration", "Fixtures", fileName);
            if (File.Exists(filePath))
            {
                return await File.ReadAllTextAsync(filePath);
            }
        }

        throw new FileNotFoundException(
            $"Fixture file '{fileName}' not found. Searched: {filePath}");
    }

    private static string? FindProjectDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (dir.GetFiles("*.csproj").Length > 0)
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private async Task StartMockNightscoutServerAsync()
    {
        // Load fixture data as standard JSON for the mock Nightscout API responses
        var entriesJson = await LoadFixtureAsync("nightscout-entries.json");
        var treatmentsJson = await LoadFixtureAsync("nightscout-treatments.json");

        // Convert EJSON ObjectIds to plain string _id for Nightscout API compatibility
        var entriesApiJson = ConvertEjsonToNightscoutApiJson(entriesJson);
        var treatmentsApiJson = ConvertEjsonToNightscoutApiJson(treatmentsJson);

        _mockNightscout = await FakeNightscout.StartAsync(new Dictionary<string, Func<HttpContext, Task<string>>>
        {
            ["/api/v1/entries.json"] = async context =>
            {
                if (Volatile.Read(ref _entriesGate) is { } gate)
                    await gate.Task.WaitAsync(context.RequestAborted);
                return entriesApiJson;
            },
            ["/api/v1/treatments.json"] = FakeNightscout.Body(treatmentsApiJson),
        });
    }

    /// <summary>
    /// Converts EJSON format (with {"$oid": "..."}) to standard Nightscout API JSON format
    /// where _id is a plain string field.
    /// </summary>
    private static string ConvertEjsonToNightscoutApiJson(string ejson)
    {
        using var doc = JsonDocument.Parse(ejson);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartArray();
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject())
                {
                    if (prop.Name == "_id" && prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        // Convert {"$oid": "hex"} to plain string "_id": "hex"
                        if (prop.Value.TryGetProperty("$oid", out var oidValue))
                        {
                            writer.WriteString("_id", oidValue.GetString());
                        }
                    }
                    else
                    {
                        prop.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
