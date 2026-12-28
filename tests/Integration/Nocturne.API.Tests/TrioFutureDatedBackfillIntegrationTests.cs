using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Trio's backfill of a Dexcom G6 session, which dated 400 mg/dL readings decades ahead (2027 to
/// 2161) and sent them in the same batch as current readings, reaching the store directly by a v1
/// upload and from another Nightscout by the connector. The future dates and ids are the ones
/// production received; the 2027 and 2029 ones are left out, since the real clock will pass them.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class TrioFutureDatedBackfillIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string ConnectorSource = "nightscout-connector";

    private static readonly (string Id, long Mills, string Direction)[] ConnectorBackfill =
    [
        ("6b2177a5576f225474e518c3", 3486204289776, "NONE"),
        ("6b2177a5576f225474e518c2", 4057658282776, "SingleDown"),
        ("6b2177a5576f225474e518c1", 4720628776776, "NONE"),
        ("6b2177a5576f225474e518c0", 5674962955776, "DoubleUp"),
        ("6b2177a5576f225474e518bf", 6031657831776, "DoubleDown"),
    ];

    [Fact]
    public async Task A_Trio_upload_stores_its_current_readings_and_echoes_the_future_ones_without_storing_them()
    {
        var now = DateTimeOffset.UtcNow;
        var first = now.AddMinutes(-5).AddSeconds(-20).ToUnixTimeMilliseconds();
        var second = now.AddSeconds(-20).ToUnixTimeMilliseconds();
        const long backfillA = 5119372808101;
        const long backfillB = 5678634083101;
        var batch = new JsonArray(
            TrioSgv(first, 69, "FortyFiveDown"),
            TrioSgv(second, 64, "FortyFiveDown"),
            TrioSgv(backfillA, 400, "SingleDown"),
            TrioSgv(backfillB, 400, "NONE"));
        long[] sent = [first, second, backfillA, backfillB];

        (await EchoedDatesAsync(batch)).Should().Equal(sent,
            "NightscoutKit resends a batch whose response is shorter than what it sent");
        (await StoredMillsAsync(sent)).Should().BeEquivalentTo([first, second]);

        (await EchoedDatesAsync(batch)).Should().Equal(sent, "Trio's resend is answered the same way");
        (await StoredMillsAsync(sent)).Should().BeEquivalentTo([first, second]);

        var current = await AuthenticatedClient.GetFromJsonAsync<JsonArray>("/api/v1/entries/current.json");
        current.Should().ContainSingle();
        ((long)current![0]!["date"]!).Should().Be(second);
        ((double)current[0]!["sgv"]!).Should().Be(64);
    }

    [Fact]
    public async Task A_connector_pull_of_a_Trio_backfill_stores_the_current_reading_and_none_of_the_future_ones()
    {
        var upstream = new FakeNightscoutEntries();
        var currentId = MongoObjectId.NewObjectId();
        upstream.Add(currentId, DateTimeOffset.UtcNow.AddMinutes(-3), Sgv(196, "Flat"));
        foreach (var (id, mills, direction) in ConnectorBackfill)
            upstream.Add(id, DateTimeOffset.FromUnixTimeMilliseconds(mills), Sgv(400, direction));
        var state = new InMemoryConnectorStateStore();
        var config = new NightscoutConnectorConfiguration
        {
            Url = $"https://{Guid.NewGuid():N}.nightscout.example",
            ApiSecret = "integration-secret-0001",
        };

        for (var run = 0; run < 2; run++)
            (await CatchUpAsync(upstream, state, config)).Success.Should().BeTrue();

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var stored = await db.SensorGlucose
            .Where(e => e.DataSource == ConnectorSource)
            .Select(e => e.LegacyId)
            .ToListAsync();
        stored.Should().Equal(currentId);
    }

    private static JsonObject TrioSgv(long mills, double sgv, string direction) => new()
    {
        ["sgv"] = sgv,
        ["date"] = mills,
        ["dateString"] = DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        ["direction"] = direction,
        ["type"] = "sgv",
        ["filtered"] = sgv,
        ["unfiltered"] = sgv,
        ["utcOffset"] = 0,
    };

    private async Task<long[]> EchoedDatesAsync(JsonArray batch)
    {
        var response = await AuthenticatedClient.PostAsync("/api/v1/entries",
            new StringContent(batch.ToJsonString(), Encoding.UTF8, "application/json"));
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        var echoed = await response.Content.ReadFromJsonAsync<JsonArray>();
        return [.. echoed!.Select(e => (long)e!["date"]!)];
    }

    private async Task<long[]> StoredMillsAsync(long[] mills)
    {
        var timestamps = mills
            .Select(m => DateTimeOffset.FromUnixTimeMilliseconds(m).UtcDateTime)
            .ToList();
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var stored = await db.SensorGlucose
            .Where(e => timestamps.Contains(e.Timestamp))
            .Select(e => e.Timestamp)
            .ToListAsync();
        return [.. stored.Select(t => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToUnixTimeMilliseconds())];
    }

    private static Action<JsonObject> Sgv(double sgv, string direction) => e =>
    {
        e["type"] = "sgv";
        e["sgv"] = sgv;
        e["filtered"] = sgv;
        e["unfiltered"] = sgv;
        e["direction"] = direction;
    };

    /// <summary>An open-ended sync from ten minutes ago, which reads the source with no upper bound on `date`.</summary>
    private async Task<SyncResult> CatchUpAsync(
        FakeNightscoutEntries upstream, InMemoryConnectorStateStore state, NightscoutConnectorConfiguration config)
    {
        await using var scope = TenantJobScope.Open(
            Fixture.Services,
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
            "test:trio-future-dated-backfill");
        var store = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();

        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(store.Glucose);
        publisher.Setup(p => p.Treatments).Returns(store.Treatments);
        publisher.Setup(p => p.Device).Returns(store.Device);
        publisher.Setup(p => p.Metadata).Returns(store.Metadata);
        publisher.Setup(p => p.State).Returns(state);

        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

        var connector = new NightscoutConnectorService(
            new HttpClient(upstream),
            Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
            NullLogger<NightscoutConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            registration.Object,
            new RecordLookups(),
            SettableTenantAccessor.Resolved(),
            TimeProvider.System,
            publisher.Object);
        return await connector.SyncDataAsync(
            new SyncRequest { From = DateTime.UtcNow.AddMinutes(-10), DataTypes = [SyncDataType.Glucose] },
            config, CancellationToken.None);
    }
}
