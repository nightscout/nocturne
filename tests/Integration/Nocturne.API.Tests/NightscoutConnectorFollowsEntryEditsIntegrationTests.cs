using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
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
/// The Nightscout connector, publishing into the real store, following entries the source changes
/// or deletes days after their date. Entries are imported by a ranged sync, a reading from five
/// minutes ago among them, so the open-ended sync after it crawls only the last minutes, and only its
/// hourly full reconcile reads the older ones again.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class NightscoutConnectorFollowsEntryEditsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = "nightscout-connector";
    private const string FullReconcileKey = "EntriesFullReconcile";

    private readonly FakeNightscoutEntries _upstream = new();
    private readonly InMemoryConnectorStateStore _state = new();
    private readonly NightscoutLookups _lookups = new();
    private readonly DateTimeOffset _old = DateTimeOffset.UtcNow.AddDays(-2).AddMinutes(-Random.Shared.Next(0, 600));
    private readonly NightscoutConnectorConfiguration _config = new()
    {
        Url = $"https://{Guid.NewGuid():N}.nightscout.example",
        ApiSecret = "integration-secret-0001",
    };

    private AsyncServiceScope OpenScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:nightscout-follows-entry-edits");

    private async Task<SyncResult> SyncAsync(SyncRequest request)
    {
        await using var scope = OpenScope();
        var store = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();

        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(store.Glucose);
        publisher.Setup(p => p.Treatments).Returns(store.Treatments);
        publisher.Setup(p => p.Device).Returns(store.Device);
        publisher.Setup(p => p.Metadata).Returns(store.Metadata);
        publisher.Setup(p => p.State).Returns(_state);

        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

        var connector = new NightscoutConnectorService(
            new HttpClient(_upstream),
            Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
            NullLogger<NightscoutConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            registration.Object,
            _lookups,
            SettableTenantAccessor.Resolved(),
            TimeProvider.System,
            publisher.Object);
        return await connector.SyncDataAsync(request, _config, CancellationToken.None);
    }

    private async Task ImportAsync() =>
        (await SyncAsync(new SyncRequest
        {
            From = _old.UtcDateTime.AddHours(-1),
            To = DateTime.UtcNow,
            DataTypes = [SyncDataType.Glucose],
        })).Success.Should().BeTrue();

    /// <summary>An open-ended sync from ten minutes ago; it reconciles 72 hours back unless one did in the last hour.</summary>
    private async Task CatchUpAsync() =>
        (await SyncAsync(new SyncRequest { From = DateTime.UtcNow.AddMinutes(-10), DataTypes = [SyncDataType.Glucose] }))
        .Success.Should().BeTrue();

    /// <summary>Seeds the old reading under test and a reading from five minutes ago, and imports both.</summary>
    private async Task<string> ImportOldReadingAsync(Action<JsonObject>? fill = null)
    {
        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, _old, fill ?? Sgv(120));
        _upstream.Add(MongoObjectId.NewObjectId(), DateTimeOffset.UtcNow.AddMinutes(-5), Sgv(110));
        await ImportAsync();
        return id;
    }

    private static Action<JsonObject> Sgv(double sgv) => e =>
    {
        e["type"] = "sgv";
        e["sgv"] = sgv;
        e["direction"] = "Flat";
        e["device"] = "xDrip-DexcomG6";
    };

    private async Task<double?> StoredMgdlAsync(string id)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.SensorGlucose.Where(e => e.LegacyId == id && e.DataSource == Source)
            .Select(e => (double?)e.Mgdl).SingleOrDefaultAsync();
    }

    [Fact]
    public async Task An_entry_deleted_upstream_two_days_after_its_date_is_deleted()
    {
        var id = await ImportOldReadingAsync();
        (await StoredMgdlAsync(id)).Should().Be(120);

        _upstream.Remove(id);
        await CatchUpAsync();

        (await StoredMgdlAsync(id)).Should().BeNull();
        _upstream.IdReads.Should().Contain(read => read.EndsWith($"find[_id]={id}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_meter_reading_deleted_upstream_is_deleted()
    {
        var id = await ImportOldReadingAsync(e =>
        {
            e["type"] = "mbg";
            e["mbg"] = 140;
            e["device"] = "Contour";
        });
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.MeterGlucose.AnyAsync(e => e.LegacyId == id)).Should().BeTrue();

        _upstream.Remove(id);
        await CatchUpAsync();

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.MeterGlucose.AnyAsync(e => e.LegacyId == id)).Should().BeFalse();
    }

    [Fact]
    [Trait("Compatibility", "TrioSync")]
    public async Task An_entry_edited_in_place_upstream_is_updated()
    {
        var clientId = Guid.NewGuid().ToString().ToUpperInvariant();
        var id = await ImportOldReadingAsync(e =>
        {
            Sgv(120)(e);
            e["device"] = "Trio";
            e["id"] = clientId;
        });
        _upstream.Edit(id, e => e["sgv"] = 180);
        await CatchUpAsync();

        var date = _old.ToUnixTimeMilliseconds();
        var rows = await AuthenticatedClient.GetFromJsonAsync<JsonArray>(
            $"/api/v1/entries.json?find[date][$gte]={date}&find[date][$lte]={date}");
        var reading = rows.Should().ContainSingle().Which!;
        reading["id"]!.GetValue<string>().Should().Be(clientId);
        (await StoredMgdlAsync(id)).Should().Be(180);
        _state.Resume.Should().ContainKey(FullReconcileKey);
    }

    [Fact]
    public async Task An_entry_the_source_marked_invalid_is_deleted()
    {
        var id = await ImportOldReadingAsync();

        _upstream.Edit(id, e => e["isValid"] = false);
        await CatchUpAsync();

        (await StoredMgdlAsync(id)).Should().BeNull();
    }

    [Fact]
    public async Task An_entry_the_source_marked_invalid_is_deleted_even_when_its_row_has_no_fingerprint()
    {
        var id = await ImportOldReadingAsync();
        await SetStoredAsync(id, 150, keepFingerprint: false);

        _upstream.Edit(id, e => e["isValid"] = false);
        await CatchUpAsync();

        (await StoredMgdlAsync(id)).Should().BeNull();
    }

    [Fact]
    public async Task An_edit_made_in_nocturne_stays_until_the_source_changes_the_entry()
    {
        var id = await ImportOldReadingAsync();
        await SetStoredAsync(id, 150, keepFingerprint: true);

        await CatchUpAsync();
        (await StoredMgdlAsync(id)).Should().Be(150, "the source has not changed the entry since it was stored");

        _upstream.Edit(id, e => e["sgv"] = 200);
        _state.Resume.Remove(FullReconcileKey);
        await CatchUpAsync();
        (await StoredMgdlAsync(id)).Should().Be(200);
    }

    /// <summary>
    /// A row stored before entries had a fingerprint is taken as matching what the source serves now:
    /// the first reconcile stamps it rather than writing it again, and a later change is followed.
    /// </summary>
    [Fact]
    public async Task A_row_stored_without_a_fingerprint_is_stamped_and_then_follows_the_source()
    {
        var id = await ImportOldReadingAsync();
        await SetStoredAsync(id, 150, keepFingerprint: false);

        await CatchUpAsync();
        (await StoredMgdlAsync(id)).Should().Be(150);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.SensorGlucose.Where(e => e.LegacyId == id).Select(e => e.UpstreamFingerprint).SingleAsync())
                .Should().NotBeNull();

        _upstream.Edit(id, e => e["sgv"] = 200);
        _state.Resume.Remove(FullReconcileKey);
        await CatchUpAsync();
        (await StoredMgdlAsync(id)).Should().Be(200);
    }

    [Fact]
    public async Task Another_uploaders_reading_at_the_same_time_is_left_alone()
    {
        var id = await ImportOldReadingAsync();
        var other = MongoObjectId.NewObjectId();
        (await AuthenticatedClient.PostAsync("/api/v1/entries", new StringContent(
            $$"""[{"_id":"{{other}}","type":"sgv","sgv":99,"date":{{_old.ToUnixTimeMilliseconds()}},"device":"other-uploader"}]""",
            Encoding.UTF8, "application/json"))).IsSuccessStatusCode.Should().BeTrue();

        _upstream.Remove(id);
        await CatchUpAsync();

        (await StoredMgdlAsync(id)).Should().BeNull();
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.SensorGlucose.AnyAsync(e => e.LegacyId == other)).Should().BeTrue();
    }

    [Fact]
    public async Task A_failed_lookup_deletes_nothing()
    {
        var id = await ImportOldReadingAsync();

        _upstream.Remove(id);
        _upstream.IdReadAnswer = HttpStatusCode.BadGateway;
        await CatchUpAsync();

        (await StoredMgdlAsync(id)).Should().Be(120);
    }

    private async Task SetStoredAsync(string id, double mgdl, bool keepFingerprint)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var rows = db.SensorGlucose.Where(e => e.LegacyId == id && e.DataSource == Source);
        (keepFingerprint
            ? await rows.ExecuteUpdateAsync(s => s.SetProperty(e => e.Mgdl, mgdl))
            : await rows.ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Mgdl, mgdl)
                .SetProperty(e => e.UpstreamFingerprint, (string?)null))).Should().Be(1);
    }

    /// <summary>
    /// The entries collection of a cgm-remote-monitor instance: a find bounds `date` in Unix
    /// milliseconds, `find[_id]` of a 24-hex value matches that ObjectId and any other value is a 500,
    /// and reads serve newest `date` first and honour `count`.
    /// </summary>
    private sealed class FakeNightscoutEntries : HttpMessageHandler
    {
        private static readonly Regex ObjectIdShape = new("^[0-9a-fA-F]{24}$");

        private readonly List<JsonObject> _documents = [];
        private readonly List<string> _reads = [];

        /// <summary>The finds that named an id, as unescaped queries.</summary>
        public IEnumerable<string> IdReads => _reads.Where(q => q.Contains("find[_id]", StringComparison.Ordinal));

        /// <summary>When set, the status every find naming an id answers with.</summary>
        public HttpStatusCode? IdReadAnswer { get; set; }

        public void Add(string id, DateTimeOffset at, Action<JsonObject> fill)
        {
            var doc = new JsonObject
            {
                ["_id"] = id,
                ["date"] = at.ToUnixTimeMilliseconds(),
                ["dateString"] = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            };
            fill(doc);
            _documents.Add(doc);
        }

        public void Edit(string id, Action<JsonObject> edit) => edit(_documents.Single(d => (string)d["_id"]! == id));

        public void Remove(string id) => _documents.RemoveAll(d => (string)d["_id"]! == id);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Get || !request.RequestUri!.AbsolutePath.EndsWith("/api/v1/entries.json", StringComparison.Ordinal))
                return Task.FromResult(Json(HttpStatusCode.OK, new JsonArray()));

            var query = Uri.UnescapeDataString(request.RequestUri.Query.TrimStart('?'));
            _reads.Add(query);
            var find = query.Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=', 2))
                .ToDictionary(p => p[0], p => p.ElementAtOrDefault(1) ?? "");

            var id = find.GetValueOrDefault("find[_id]");
            if (id is not null && IdReadAnswer is { } answer)
                return Task.FromResult(Json(answer, new JsonObject()));
            if (id is not null && !ObjectIdShape.IsMatch(id))
                return Task.FromResult(Json(HttpStatusCode.InternalServerError, new JsonObject()));

            long? Bound(string op) => find.TryGetValue($"find[date][{op}]", out var v) ? long.Parse(v, CultureInfo.InvariantCulture) : null;
            var (gte, lte, gt, lt) = (Bound("$gte"), Bound("$lte"), Bound("$gt"), Bound("$lt"));
            var count = find.TryGetValue("count", out var c) ? int.Parse(c, CultureInfo.InvariantCulture) : 10;

            var found = _documents
                .Where(d => id is null || (string)d["_id"]! == id)
                .Where(d =>
                {
                    var date = (long)d["date"]!;
                    return (gte is null || date >= gte) && (lte is null || date <= lte)
                        && (gt is null || date > gt) && (lt is null || date < lt);
                })
                .OrderByDescending(d => (long)d["date"]!)
                .Take(count)
                .Select(d => d.DeepClone());
            return Task.FromResult(Json(HttpStatusCode.OK, new JsonArray([.. found])));
        }

        private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
            new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}
