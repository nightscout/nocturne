using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Helpers;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.Migration;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.API.Tests.Integration.Migration;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A treatment written back to Nightscout, then pulled back by the connector, against Postgres. The
/// pulled copy of what write-back sent is its echo: it stores nothing, raises nothing and sends
/// nothing. A copy edited upstream, such as AAPS changing a dose, reaches Nocturne under the record's
/// own data source and is not sent back, and the pull after it is an echo again. A copy marked invalid
/// upstream deletes the record. An import of the same Nightscout matches each copy the same way, and removes
/// nothing: what an edit left out is the next pull's to remove.
/// </summary>
[Collection(ApiIntegrationShards.Eleven)]
[Trait("Category", "Integration")]
public class WriteBackUpstreamEditIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string UpstreamUrl = "https://nightscout.example.com";
    private const string Uploader = "aaps-uploader";

    /// <summary>
    /// A slot no other test writes into, since the fixture's tenant is shared, and years old: an import's range ends
    /// when it starts, so a slot still to come would be turned away.
    /// </summary>
    private static DateTimeOffset UniqueSlot() =>
        new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(Random.Shared.Next(0, 150_000) * 20);

    private static string At(DateTimeOffset slot) => slot.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private AsyncServiceScope OpenTenantScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:write-back-upstream-edit");

    private static NightscoutTreatmentWriteBackSink WriteBack(HttpMessageHandler upstream, IServiceProvider services)
    {
        var loader = new Mock<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>();
        loader.Setup(l => l.LoadForTenantAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new NightscoutConnectorConfiguration
        {
            Url = UpstreamUrl,
            ApiSecret = "integration-secret-0001",
            WriteBackEnabled = true,
            WriteBackBatchSize = 50,
        });
        return new NightscoutTreatmentWriteBackSink(
            new HttpClient(upstream, disposeHandler: false),
            loader.Object,
            new NightscoutCircuitBreaker(TimeProvider.System),
            Mock.Of<ITenantAccessor>(),
            services.GetRequiredService<IWriteBackSentRecords>(),
            NullLogger<NightscoutTreatmentWriteBackSink>.Instance);
    }

    private async Task CreateAsync(HttpMessageHandler upstream, Treatment treatment)
    {
        await using var scope = OpenTenantScope();
        var service = ActivatorUtilities.CreateInstance<TreatmentService>(
            scope.ServiceProvider, (IDataEventSink<Treatment>)WriteBack(upstream, scope.ServiceProvider));
        await service.CreateTreatmentsAsync([treatment]);
    }

    private async Task UpdateAsync(HttpMessageHandler upstream, string legacyId, Treatment edit)
    {
        await using var scope = OpenTenantScope();
        var service = ActivatorUtilities.CreateInstance<TreatmentService>(
            scope.ServiceProvider, (IDataEventSink<Treatment>)WriteBack(upstream, scope.ServiceProvider));
        (await service.UpdateTreatmentAsync(legacyId, edit)).Should().NotBeNull();
    }

    private async Task DeleteAsync(HttpMessageHandler upstream, string legacyId)
    {
        await using var scope = OpenTenantScope();
        var writeBack = WriteBack(upstream, scope.ServiceProvider);
        var service = ActivatorUtilities.CreateInstance<TreatmentService>(
            scope.ServiceProvider, (IDataEventSink<Treatment>)writeBack, (ITreatmentUpstreamDeletion)writeBack);
        (await service.DeleteTreatmentAsync(legacyId)).Should().BeTrue();
    }

    /// <summary>The events a pull raised, besides the write-back each one is handed to.</summary>
    private sealed class Raised(IDataEventSink<Treatment> writeBack) : IDataEventSink<Treatment>
    {
        public List<Treatment> Created { get; } = [];
        public List<Treatment> Updated { get; } = [];

        public Task OnCreatedAsync(IReadOnlyList<Treatment> items, CancellationToken ct = default)
        {
            Created.AddRange(items);
            return writeBack.OnCreatedAsync(items, ct);
        }

        public Task OnUpdatedAsync(Treatment item, CancellationToken ct = default)
        {
            Updated.Add(item);
            return writeBack.OnUpdatedAsync(item, ct);
        }
    }

    /// <summary>Publishes <paramref name="served"/> as the Nightscout connector's pull does, writing back to <paramref name="upstream"/>.</summary>
    /// <param name="recent">Whether the pull reads again what a crawl before it stored.</param>
    private async Task<Raised> PullAsync(HttpMessageHandler upstream, IEnumerable<JsonObject> served, bool recent = false)
    {
        await using var scope = OpenTenantScope();
        var raised = new Raised(WriteBack(upstream, scope.ServiceProvider));
        await PublishPulledAsync(
            served, ActivatorUtilities.CreateInstance<TreatmentService>(scope.ServiceProvider, (IDataEventSink<Treatment>)raised), scope, recent);
        return raised;
    }

    private static async Task PublishPulledAsync(
        IEnumerable<JsonObject> served, TreatmentService service, AsyncServiceScope scope, bool recent = false)
    {
        var pulled = Pulled(served);
        var publisher = ConnectorStoreFailures<ITreatmentPublisher>.Over(
            ActivatorUtilities.CreateInstance<TreatmentPublisher>(scope.ServiceProvider, (ITreatmentService)service));
        if (recent)
            (await publisher.PublishRecentTreatmentsAsync(pulled, DataSources.NightscoutConnector, WriteOrigin.Live)).Should().NotBeNull();
        else
            (await publisher.PublishTreatmentsAsync(pulled, DataSources.NightscoutConnector, WriteOrigin.Live)).Should().BeTrue();
    }

    private static List<Treatment> Pulled(IEnumerable<JsonObject> served) =>
    [
        .. served.Select(document =>
        {
            var treatment = JsonSerializer.Deserialize<Treatment>(document.ToJsonString(), UpstreamIdentityJson.ReadOptions)!;
            treatment.UpstreamIdentifier = (string?)document["identifier"];
            treatment.DataSource = DataSources.NightscoutConnector;
            return treatment;
        }),
    ];

    /// <summary>Imports <paramref name="served"/> from a Nightscout that serves them, and answers how the run went.</summary>
    private async Task<CollectionProgress> ImportAsync(IReadOnlyCollection<JsonObject> served)
    {
        var progress = await ImportAsync(FakeNightscout.Body(BodyOf(served)), until: null);
        (progress.DocumentsProcessed + progress.DocumentsFailed).Should().BeGreaterThanOrEqualTo(
            served.Count, "a document outside the import's range is not counted, and the import was served {0}", BodyOf(served));
        return progress;
    }

    /// <summary>
    /// Imports up to <paramref name="until"/> from a Nightscout that serves <paramref name="held"/> newest first, under
    /// the read's date filter and count. The first page holds the newest of <paramref name="held"/> alone: the
    /// rest of it is records later than <paramref name="until"/>, which the import is served and turns away.
    /// </summary>
    private async Task<CollectionProgress> ImportAcrossAPageEdgeAsync(IReadOnlyList<JsonObject> held, DateTimeOffset until)
    {
        var later = At(until.AddHours(1));
        JsonObject[] all =
        [
            .. Enumerable.Range(1, LegacyReadLimits.MaxMergedCount - 1).Select(i => new JsonObject
            {
                ["_id"] = $"later-{i}", ["eventType"] = "Note", ["notes"] = "later", ["created_at"] = later,
            }),
            .. held.OrderByDescending(d => (string)d["created_at"]!, StringComparer.Ordinal),
        ];

        return await ImportAsync(context =>
        {
            var (from, to) = ((string?)context.Request.Query["find[created_at][$gte]"], (string?)context.Request.Query["find[created_at][$lte]"]);
            var count = int.Parse((string)context.Request.Query["count"]!, CultureInfo.InvariantCulture);
            return Task.FromResult(BodyOf(all
                .Where(d => (string)d["created_at"]! is var at
                    && (from is null || string.CompareOrdinal(at, from) >= 0) && (to is null || string.CompareOrdinal(at, to) <= 0))
                .Take(count)));
        }, until.UtcDateTime);
    }

    private static string BodyOf(IEnumerable<JsonObject> documents) =>
        new JsonArray([.. documents.Select(d => d.DeepClone())]).ToJsonString();

    private async Task<CollectionProgress> ImportAsync(Func<Microsoft.AspNetCore.Http.HttpContext, Task<string>> treatments, DateTime? until)
    {
        await using var source = await FakeNightscout.StartAsync(
            new Dictionary<string, Func<Microsoft.AspNetCore.Http.HttpContext, Task<string>>>
            {
                ["/api/v1/treatments.json"] = treatments,
            });
        var start = await AuthenticatedClient.PostAsJsonAsync("/api/v4/migration/start", new StartMigrationRequest
        {
            Mode = MigrationMode.Api,
            NightscoutUrl = source.Url,
            Collections = ["treatments"],
            EndDate = until,
        });
        start.StatusCode.Should().Be(HttpStatusCode.Accepted, await start.Content.ReadAsStringAsync());
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var job = (await start.Content.ReadFromJsonAsync<MigrationJobInfo>(options))!;
        await MigrationJobPump.RunAsync(Fixture);

        var status = (await AuthenticatedClient.GetFromJsonAsync<MigrationJobStatus>($"/api/v4/migration/{job.Id}/status", options))!;
        status.State.Should().Be(MigrationJobState.Completed);
        return status.CollectionProgress["treatments"];
    }

    private readonly InMemoryConnectorStateStore _connectorState = new();
    private readonly string _connectorUrl = $"https://{Guid.NewGuid():N}.nightscout.example";

    /// <summary>
    /// Syncs the Nightscout connector's treatments from <paramref name="upstream"/> into the store, as a catch-up does,
    /// reading pages of <paramref name="maxCount"/> and writing back to <paramref name="upstream"/>.
    /// </summary>
    /// <param name="from">
    /// A start no later than the resume point, so that what other tests stored in the shared tenant cannot move it.
    /// </param>
    /// <param name="recentRefused">Whether the store refuses the recent publish.</param>
    /// <param name="succeeds">Whether the sync is expected to succeed.</param>
    /// <param name="recentOneAtATime">Whether the store refuses a recent publish of more than one record.</param>
    /// <param name="scheduled">
    /// Whether the sync is a scheduled one, which alone reads owed history. The store then says that its newest treatment is
    /// where <paramref name="from"/> is the resume point.
    /// </param>
    private async Task<Raised> SyncAsync(
        HttpMessageHandler upstream, int maxCount = 1000, DateTime? from = null, bool recentRefused = false, bool succeeds = true,
        bool recentOneAtATime = false, bool scheduled = false)
    {
        await using var scope = OpenTenantScope();
        var store = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();
        var raised = new Raised(WriteBack(upstream, scope.ServiceProvider));
        var treatments = ConnectorStoreFailures<ITreatmentPublisher>.Over(ActivatorUtilities.CreateInstance<TreatmentPublisher>(
            scope.ServiceProvider,
            (ITreatmentService)ActivatorUtilities.CreateInstance<TreatmentService>(scope.ServiceProvider, (IDataEventSink<Treatment>)raised)));
        if (scheduled)
            treatments = NewestAt.Over(treatments, from!.Value.AddMinutes(5));
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(store.Glucose);
        publisher.Setup(p => p.Treatments).Returns(
            recentRefused || recentOneAtATime ? RecentRefused.Over(treatments, takesOne: recentOneAtATime) : treatments);
        publisher.Setup(p => p.Device).Returns(store.Device);
        publisher.Setup(p => p.Metadata).Returns(store.Metadata);
        publisher.Setup(p => p.State).Returns(_connectorState);
        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

        var connector = new NightscoutConnectorService(
            new HttpClient(upstream, disposeHandler: false),
            Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
            NullLogger<NightscoutConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            registration.Object,
            new RecordLookups(),
            SettableTenantAccessor.Resolved(),
            TimeProvider.System,
            publisher.Object);
        var result = await connector.SyncDataAsync(
            new SyncRequest { From = scheduled ? null : from, DataTypes = [.. NightscoutTreatmentSwitches.Types] },
            new NightscoutConnectorConfiguration { Url = _connectorUrl, ApiSecret = "integration-secret-0001", MaxCount = maxCount },
            CancellationToken.None);
        result.Success.Should().Be(succeeds);
        return raised;
    }

    /// <summary>A treatments store that names a given time as that of its newest treatment.</summary>
    public class NewestAt : DispatchProxy
    {
        private ITreatmentPublisher _store = null!;
        private DateTime _newest;

        public static ITreatmentPublisher Over(ITreatmentPublisher store, DateTime newest)
        {
            var proxy = Create<ITreatmentPublisher, NewestAt>();
            ((NewestAt)(object)proxy)._store = store;
            ((NewestAt)(object)proxy)._newest = newest;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(ITreatmentPublisher.GetLatestTreatmentTimestampAsync)
                ? Task.FromResult<DateTime?>(_newest)
                : targetMethod.Invoke(_store, args);
    }

    /// <summary>
    /// A treatments store whose recent publish is refused, as one that timed out, or refused only for more than one record.
    /// </summary>
    public class RecentRefused : DispatchProxy
    {
        private ITreatmentPublisher _store = null!;
        private bool _takesOne;

        public static ITreatmentPublisher Over(ITreatmentPublisher store, bool takesOne)
        {
            var proxy = Create<ITreatmentPublisher, RecentRefused>();
            ((RecentRefused)(object)proxy)._store = store;
            ((RecentRefused)(object)proxy)._takesOne = takesOne;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(ITreatmentPublisher.PublishRecentTreatmentsAsync)
            && !(_takesOne && ((IEnumerable<Treatment>)args![0]!).Count() == 1)
                ? Task.FromResult<int?>(null)
                : targetMethod.Invoke(_store, args);
    }

    private static void Correction(JsonObject document, double insulin)
    {
        document["eventType"] = "Correction Bolus";
        document["insulin"] = insulin;
        document["enteredBy"] = "Loop";
    }

    /// <param name="SentFingerprint">The sends upstream may hold (<see cref="WriteBackFingerprint.Sends"/>), without the earlier ones.</param>
    private sealed record StoredRow(double Amount, string? DataSource, bool WrittenLive, string? SentFingerprint);

    private static StoredRow Row(double amount, string? dataSource, bool writtenLive, string? stored) =>
        new(amount, dataSource, writtenLive,
            stored is null ? null : string.Join(';', WriteBackFingerprint.Sends(stored).Select(WriteBackFingerprint.Stored)));

    private async Task<List<StoredRow>> BolusesAsync(string legacyId)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return [.. (await db.Boluses.AsNoTracking().Where(b => b.LegacyId == legacyId).ToListAsync())
            .Select(b => Row(b.Insulin, b.DataSource, b.WrittenLive, b.WriteBackSentFingerprint))];
    }

    private async Task<List<StoredRow>> CarbIntakesAsync(string legacyId)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return [.. (await db.CarbIntakes.AsNoTracking().Where(c => c.LegacyId == legacyId).ToListAsync())
            .Select(c => Row(c.Carbs, c.DataSource, c.WrittenLive, c.WriteBackSentFingerprint))];
    }

    private static string FingerprintOf(JsonObject document) =>
        WriteBackFingerprint.Of(JsonSerializer.Deserialize<Treatment>(document.ToJsonString(), UpstreamIdentityJson.ReadOptions)!);

    private static Treatment Meal(string legacyId, DateTimeOffset slot, double? preBolus = null) => new()
    {
        Id = legacyId,
        EventType = "Meal Bolus",
        Insulin = 2,
        Carbs = 30,
        PreBolus = preBolus,
        CreatedAt = At(slot),
        DataSource = Uploader,
    };

    private static List<JsonObject> Held(FakeNightscoutTreatments upstream) => [.. upstream.Documents.Select(d => d.Document)];

    /// <summary>What <paramref name="upstream"/> holds now, as a pull reads it: later writes upstream leave it as it is.</summary>
    private static List<JsonObject> Copied(FakeNightscoutTreatments upstream) => [.. Held(upstream).Select(d => d.DeepClone().AsObject())];

    private static Treatment SiteChange(string legacyId, DateTimeOffset slot) => new()
    {
        Id = legacyId,
        EventType = "Site Change",
        CreatedAt = At(slot),
        DataSource = Uploader,
        Location = "Front Left Lower Abdomen",
        Arrow = "Up Left",
    };

    /// <summary>The data source of the device event <paramref name="legacyId"/> names, and its live placement.</summary>
    private async Task<(string? Source, string? BodySite, string? Arrow)> SiteAsync(string legacyId)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var deviceEvent = await db.DeviceEvents.AsNoTracking().SingleAsync(e => e.LegacyId == legacyId);
        var placement = await db.SitePlacements.AsNoTracking().SingleAsync(p => p.DeviceEventId == deviceEvent.Id);
        return (deviceEvent.DataSource, placement.BodySite, placement.Arrow);
    }

    /// <summary>
    /// A site change write-back sent, moved at Nightscout to another location and nothing else: the pull
    /// moves its placement under the record's own source, sends nothing, and the next pull is an echo.
    /// </summary>
    [Fact]
    public async Task AnUpstreamEditOfOnlyASitesLocation_MovesItsPlacement_IsNotSentBack_AndTheNextPullIsAnEcho()
    {
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await CreateAsync(upstream, SiteChange(legacyId, UniqueSlot()));
        var copy = Held(upstream).Should().ContainSingle().Subject.DeepClone().AsObject();
        ((string?)copy["location"]).Should().Be("Front Left Lower Abdomen");
        copy["location"] = "Side Right Upper Thigh";
        var writes = upstream.Writes.Count;

        var raised = await PullAsync(upstream, [copy]);

        (await SiteAsync(legacyId)).Should().Be((Uploader, nameof(BodySite.SideRightUpperThigh), nameof(SiteArrow.UpLeft)));
        raised.Updated.Should().ContainSingle().Which.Location.Should().Be("Side Right Upper Thigh");
        upstream.Writes.Count.Should().Be(writes);

        var again = await PullAsync(upstream, [copy]);

        again.Created.Should().BeEmpty();
        again.Updated.Should().BeEmpty();
        upstream.Writes.Count.Should().Be(writes);
    }

    /// <summary>
    /// A site change only the connector pulled, whose location changes at Nightscout: the pull moves its
    /// placement and sends nothing, and pulling the same document again changes and raises nothing.
    /// </summary>
    [Fact]
    public async Task APulledSiteMovedAtNightscout_MovesItsPlacement_AndSendsNothing()
    {
        var upstream = new FakeNightscoutTreatments("15.0.8");
        var legacyId = MongoObjectId.NewObjectId();
        var document = new JsonObject
        {
            ["_id"] = legacyId,
            ["eventType"] = "Site Change",
            ["created_at"] = At(UniqueSlot()),
            ["enteredBy"] = "other-app",
            ["location"] = "Front Left Lower Abdomen",
            ["arrow"] = "Up Left",
        };
        await PullAsync(upstream, [document]);
        (await SiteAsync(legacyId)).Should().Be(
            (DataSources.NightscoutConnector, nameof(BodySite.FrontLeftLowerAbdomen), nameof(SiteArrow.UpLeft)));

        var moved = document.DeepClone().AsObject();
        moved["location"] = "Side Right Upper Thigh";
        var raised = await PullAsync(upstream, [moved]);

        (await SiteAsync(legacyId)).Should().Be(
            (DataSources.NightscoutConnector, nameof(BodySite.SideRightUpperThigh), nameof(SiteArrow.UpLeft)));
        raised.Updated.Should().ContainSingle().Which.Location.Should().Be("Side Right Upper Thigh");

        var again = await PullAsync(upstream, [moved]);

        again.Created.Should().BeEmpty();
        again.Updated.Should().BeEmpty();
        upstream.Writes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("15.0.8")]
    [InlineData("15.0.6")]
    public async Task AnUnchangedCopy_StoresNothing_RaisesNothing_AndSendsNothing(string version)
    {
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments(version);
        await CreateAsync(upstream, Meal(legacyId, UniqueSlot()));
        var before = await BolusesAsync(legacyId);
        var writes = upstream.Writes.Count;

        var raised = await PullAsync(upstream, Held(upstream));

        before.Should().ContainSingle().Which.SentFingerprint.Should().Be(FingerprintOf(Held(upstream).Single()));
        (await BolusesAsync(legacyId)).Should().Equal(before);
        raised.Created.Should().BeEmpty();
        raised.Updated.Should().BeEmpty();
        upstream.Writes.Count.Should().Be(writes);
    }

    /// <summary>Nightscout minted the copy an <c>_id</c> of its own, so only its <c>identifier</c> names the stored meal.</summary>
    [Fact]
    public async Task AnImportedUnchangedCopy_AddsNoSecondRow_AndLeavesALaterEditMadeInNocturne()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await CreateAsync(upstream, Meal(legacyId, slot));
        var copy = Copied(upstream);
        ((string?)copy.Single()["_id"]).Should().NotBe(legacyId);
        await UpdateAsync(upstream, legacyId, new Treatment
        {
            Id = legacyId,
            EventType = "Meal Bolus",
            Insulin = 5,
            Carbs = 30,
            CreatedAt = At(slot),
            DataSource = Uploader,
        });

        var progress = await ImportAsync(copy);

        progress.DocumentsFailed.Should().Be(0);
        (await BolusesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(5);
        (await CarbIntakesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(30);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Boluses.CountAsync(b => b.Timestamp == slot.UtcDateTime)).Should().Be(1);
    }

    [Theory]
    [InlineData("15.0.8")]
    [InlineData("15.0.6")]
    public async Task AnImportedUpstreamEdit_UpdatesTheRecordUnderItsOwnSource_AndTheNextPullIsAnEcho(string version)
    {
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments(version);
        await CreateAsync(upstream, Meal(legacyId, UniqueSlot()));
        var copy = Held(upstream).Single();
        copy["insulin"] = 3.5;

        await ImportAsync([copy]);

        var bolus = (await BolusesAsync(legacyId)).Should().ContainSingle().Subject;
        (bolus.Amount, bolus.DataSource, bolus.SentFingerprint).Should().Be((3.5, Uploader, FingerprintOf(copy)));

        var again = await PullAsync(upstream, [copy]);
        again.Created.Should().BeEmpty();
        again.Updated.Should().BeEmpty();
    }

    [Fact]
    public async Task AnImportedUpstreamEditThatDropsTheCarbs_KeepsThemUntilTheNextPull()
    {
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await CreateAsync(upstream, Meal(legacyId, UniqueSlot()));
        var copy = Held(upstream).Single();
        copy["insulin"] = 3.5;
        copy.Remove("carbs");

        await ImportAsync([copy]);

        (await BolusesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(3.5);
        (await CarbIntakesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(30);

        await PullAsync(upstream, [copy]);

        (await BolusesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(3.5);
        (await CarbIntakesAsync(legacyId)).Should().BeEmpty();
    }

    private static JsonObject CarbsDocument(string id, DateTimeOffset at, string key, double carbs) => new()
    {
        ["_id"] = id,
        ["eventType"] = "Carb Correction",
        ["carbs"] = carbs,
        ["created_at"] = At(at),
        ["syncIdentifier"] = key,
    };

    private static JsonObject NoteDocument(string id, DateTimeOffset at) => new()
    {
        ["_id"] = id,
        ["eventType"] = "Note",
        ["notes"] = "re-typed",
        ["created_at"] = At(at),
    };

    private async Task<List<(Guid Id, string Table, string? LegacyId)>> RowsAsync(params string[] legacyIds)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var carbs = await db.CarbIntakes.AsNoTracking().Where(c => legacyIds.Contains(c.LegacyId!)).ToListAsync();
        var notes = await db.Notes.AsNoTracking().Where(n => legacyIds.Contains(n.LegacyId!)).ToListAsync();
        return [.. carbs.Select(c => (c.Id, "carbs", c.LegacyId)).Concat(notes.Select(n => (n.Id, "note", n.LegacyId))).OrderBy(r => r.Item1)];
    }

    /// <summary>
    /// The other record is written onto the row that holds its sync key, which is the re-typed treatment's, so the row
    /// takes the record's id: a pull that reads the re-typed treatment alone removes only what that treatment held.
    /// </summary>
    [Fact]
    public async Task AnImportedRecordOnTheRowOfARetypedTreatment_OutlivesAPullOfThatTreatmentAlone()
    {
        var slot = UniqueSlot();
        string retyped = MongoObjectId.NewObjectId(), other = MongoObjectId.NewObjectId(), key = Guid.NewGuid().ToString();
        await ImportAsync([CarbsDocument(retyped, slot, key, 30)]);
        JsonObject[] served = [NoteDocument(retyped, slot), CarbsDocument(other, slot.AddMinutes(5), key, 45)];

        await ImportAsync(served);

        var rows = await RowsAsync(retyped, other);
        rows.Select(r => (r.Table, r.LegacyId)).Should().BeEquivalentTo([("note", retyped), ("carbs", other)]);
        await ImportAsync(served);
        (await RowsAsync(retyped, other)).Should().Equal(rows, "a second import finds each record under its own id");

        await PullAsync(new FakeNightscoutTreatments("15.0.8"), [NoteDocument(retyped, slot)]);

        (await RowsAsync(retyped, other)).Should().Equal(rows);
        (await CarbIntakesAsync(other)).Should().ContainSingle().Which.Amount.Should().Be(45);
    }

    [Fact]
    public async Task APulledRecordWithTheSyncKeyOfOneRetypedInTheSamePull_IsStoredUnderItsOwnId()
    {
        var slot = UniqueSlot();
        string retyped = MongoObjectId.NewObjectId(), other = MongoObjectId.NewObjectId(), key = Guid.NewGuid().ToString();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await PullAsync(upstream, [CarbsDocument(retyped, slot, key, 30)]);

        await PullAsync(upstream, [NoteDocument(retyped, slot), CarbsDocument(other, slot.AddMinutes(5), key, 45)]);

        (await RowsAsync(retyped, other)).Select(r => (r.Table, r.LegacyId))
            .Should().BeEquivalentTo([("note", retyped), ("carbs", other)]);
        (await CarbIntakesAsync(other)).Should().ContainSingle().Which.Amount.Should().Be(45);
    }

    /// <summary>
    /// Write-back sent an edit of the treatment before upstream re-typed it. What the row keeps of that send stays with
    /// the treatment, on its note, so the other record reads as never sent: a changed copy of it is applied.
    /// </summary>
    [Fact]
    public async Task AnImportedRecordOnTheRowOfASentTreatmentRetypedUpstream_ReadsAsNeverSent_AndTheTreatmentAsSent()
    {
        var slot = UniqueSlot();
        string retyped = MongoObjectId.NewObjectId(), other = MongoObjectId.NewObjectId(), key = Guid.NewGuid().ToString();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        var original = CarbsDocument(retyped, slot, key, 30);
        upstream.Documents.Add(new FakeNightscoutTreatments.Stored(retyped, IsObjectId: true, original));
        await ImportAsync([original]);
        await UpdateAsync(upstream, retyped, new Treatment
        {
            Id = retyped,
            EventType = "Carb Correction",
            Carbs = 35,
            CreatedAt = At(slot),
            DataSource = DataSources.NightscoutApiImport,
            SyncIdentifier = key,
        });
        var sent = (await CarbIntakesAsync(retyped)).Should().ContainSingle().Subject;
        (sent.Amount, sent.WrittenLive).Should().Be((35d, true));
        sent.SentFingerprint.Should().NotBeNull();
        var writes = upstream.Writes.Count;
        var note = Copied(upstream).Single();
        note["eventType"] = "Note";
        note["notes"] = "re-typed";
        note.Remove("carbs");

        await ImportAsync([note, CarbsDocument(other, slot.AddMinutes(5), key, 45)]);

        (await CarbIntakesAsync(retyped)).Should().BeEmpty();
        (await CarbIntakesAsync(other)).Should().Equal(new StoredRow(45, DataSources.NightscoutApiImport, false, null));

        var echo = await PullAsync(upstream, [note]);
        echo.Created.Should().BeEmpty();
        echo.Updated.Should().BeEmpty();
        upstream.Writes.Count.Should().Be(writes);
        await PullAsync(upstream, [CarbsDocument(other, slot.AddMinutes(5), key, 60)]);
        (await CarbIntakesAsync(other)).Should().ContainSingle().Which.Amount.Should().Be(60);
    }

    [Fact]
    public async Task AnImportedInvalidation_OrEmptiedDose_DeletesNothing()
    {
        var invalidated = MongoObjectId.NewObjectId();
        var emptied = MongoObjectId.NewObjectId();
        var slot = UniqueSlot();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await CreateAsync(upstream, Meal(invalidated, slot));
        await CreateAsync(upstream, new Treatment
        {
            Id = emptied,
            EventType = "Correction Bolus",
            Insulin = 1.5,
            CreatedAt = At(slot.AddMinutes(5)),
            DataSource = Uploader,
        });
        var copies = Copied(upstream);
        copies.Single(c => c["carbs"] is not null)["isValid"] = false;
        copies.Single(c => c["carbs"] is null).Remove("insulin");

        var progress = await ImportAsync(copies);

        progress.DocumentsSkippedEmptyDose.Should().Be(1);
        (await BolusesAsync(invalidated)).Should().ContainSingle().Which.Amount.Should().Be(2);
        (await CarbIntakesAsync(invalidated)).Should().ContainSingle();
        (await BolusesAsync(emptied)).Should().ContainSingle().Which.Amount.Should().Be(1.5);
    }

    [Fact]
    public async Task AnImportedSplitMeal_Unchanged_LeavesTheMealAsItIs()
    {
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new PreBolusSplittingNightscout();
        await CreateAsync(upstream, Meal(legacyId, UniqueSlot(), preBolus: 15));
        var served = JsonNode.Parse(upstream.Served())!.AsArray().Select(d => d!.AsObject()).ToList();
        served.Should().HaveCount(2);
        var bolus = await BolusesAsync(legacyId);
        var carbs = await CarbIntakesAsync(legacyId);

        await ImportAsync(served);

        (await BolusesAsync(legacyId)).Should().ContainSingle().And.Equal(bolus);
        (await CarbIntakesAsync(legacyId)).Should().ContainSingle().And.Equal(carbs);
    }

    [Fact]
    public async Task AnImportedDoseNocturneNeverSent_IsStoredUnderTheImportsSource_AndAnEmptyOneIsNot()
    {
        var slot = UniqueSlot();
        JsonObject Dose(string id, int minute, double? insulin)
        {
            var document = new JsonObject { ["_id"] = id, ["eventType"] = "Correction Bolus", ["created_at"] = At(slot.AddMinutes(minute)) };
            if (insulin is not null)
                document["insulin"] = insulin;
            return document;
        }
        string stored = MongoObjectId.NewObjectId(), zero = MongoObjectId.NewObjectId(), empty = MongoObjectId.NewObjectId();

        var progress = await ImportAsync([Dose(stored, 0, 2), Dose(zero, 1, 0), Dose(empty, 2, null)]);

        progress.DocumentsSkippedEmptyDose.Should().Be(1);
        (await BolusesAsync(stored)).Should().ContainSingle().Which.DataSource.Should().Be(DataSources.NightscoutApiImport);
        (await BolusesAsync(zero)).Should().ContainSingle().Which.Amount.Should().Be(0);
        (await BolusesAsync(empty)).Should().BeEmpty();
    }

    /// <summary>
    /// The copy that names the record by its <c>identifier</c> is served first, on a page of its own, and the record
    /// under its <c>_id</c> after it. The record is the only row, whether or not Nocturne held it before.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnImportedCopy_ServedOnThePageBeforeItsRecord_AddsNoSecondRow_AndChangesNothing(bool sent)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var record = new JsonObject
        {
            ["_id"] = legacyId,
            ["eventType"] = "Correction Bolus",
            ["insulin"] = 3,
            ["created_at"] = At(slot),
        };
        if (sent)
        {
            var upstream = new FakeNightscoutTreatments("15.0.6");
            await CreateAsync(upstream, new Treatment
            {
                Id = legacyId,
                EventType = "Correction Bolus",
                Insulin = 3,
                CreatedAt = At(slot),
                DataSource = Uploader,
            });
            record = Copied(upstream).Single();
            ((string?)record["_id"]).Should().Be(legacyId);
        }
        var before = await BolusesAsync(legacyId);
        before.Should().HaveCount(sent ? 1 : 0);
        var copy = new JsonObject
        {
            ["_id"] = MongoObjectId.NewObjectId(),
            ["identifier"] = legacyId,
            ["eventType"] = "Correction Bolus",
            ["insulin"] = 5,
            ["created_at"] = At(slot.AddMinutes(1)),
        };

        var progress = await ImportAcrossAPageEdgeAsync([record, copy], until: slot.AddMinutes(2));

        progress.DocumentsFailed.Should().Be(0);
        progress.DocumentsMigrated.Should().BeGreaterThanOrEqualTo(2);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var (from, to) = (slot.UtcDateTime, slot.AddMinutes(1).UtcDateTime);
        var stored = await db.Boluses.AsNoTracking().Where(b => b.Timestamp >= from && b.Timestamp <= to).ToListAsync();
        stored.Should().ContainSingle().Which.Should().Match<Nocturne.Infrastructure.Data.Entities.V4.BolusEntity>(
            b => b.LegacyId == legacyId && b.Insulin == 3);
        if (sent)
            (await BolusesAsync(legacyId)).Should().Equal(before);
    }

    [Fact]
    public async Task AnImportedDoseWhoseInsulinIsNotTaken_IsCounted_AndStoresNoBolus()
    {
        var slot = UniqueSlot();
        var ids = Enumerable.Range(0, 6).Select(_ => MongoObjectId.NewObjectId()).ToArray();
        JsonObject Dose(int index, string eventType, JsonNode? carbs = null, JsonNode? amount = null, JsonNode? insulin = null)
        {
            var document = new JsonObject
            {
                ["_id"] = ids[index],
                ["eventType"] = eventType,
                ["created_at"] = At(slot.AddMinutes(index)),
            };
            if (carbs is not null) document["carbs"] = carbs;
            if (amount is not null) document["amount"] = amount;
            if (insulin is not null) document["insulin"] = insulin;
            return document;
        }

        var progress = await ImportAsync(
        [
            Dose(0, "Meal Bolus", carbs: 30, amount: 2),
            Dose(1, "Correction Bolus", carbs: 0, amount: 2),
            Dose(2, "Bolus Wizard", amount: 2),
            Dose(3, "Unlisted Kind", amount: 2),
            Dose(4, "Meal Bolus", carbs: 30, insulin: "2,5"),
            Dose(5, "Correction Bolus", insulin: "2,5"),
        ]);

        progress.DosesNotTaken.Should().Be(6);
        progress.DocumentsSkippedUnreadDose.Should().Be(3);
        (progress.DocumentsSkippedEmptyDose, progress.DocumentsSkippedUnsupported, progress.DocumentsFailed).Should().Be((0, 0, 0));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Boluses.CountAsync(b => ids.Contains(b.LegacyId!))).Should().Be(0);
        (await db.CarbIntakes.CountAsync(c => ids.Contains(c.LegacyId!))).Should().Be(2);
    }

    public static TheoryData<string, string> Edits => new()
    {
        { "15.0.8", "insulin" },
        { "15.0.6", "insulin" },
        { "15.0.8", "carbs" },
        { "15.0.6", "carbs" },
    };

    [Theory]
    [MemberData(nameof(Edits))]
    public async Task AnUpstreamEdit_IsAppliedUnderTheRecordsOwnSource_IsNotSentBack_AndTheNextPullIsAnEcho(string version, string field)
    {
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments(version);
        await CreateAsync(upstream, Meal(legacyId, UniqueSlot()));
        var copy = Held(upstream).Single();
        copy[field] = field == "insulin" ? 3.5 : 55;
        var writes = upstream.Writes.Count;

        var raised = await PullAsync(upstream, [copy]);

        var bolus = (await BolusesAsync(legacyId)).Should().ContainSingle().Subject;
        var carbs = (await CarbIntakesAsync(legacyId)).Should().ContainSingle().Subject;
        bolus.Amount.Should().Be(field == "insulin" ? 3.5 : 2);
        carbs.Amount.Should().Be(field == "carbs" ? 55 : 30);
        new[] { bolus, carbs }.Should().AllSatisfy(row =>
        {
            row.DataSource.Should().Be(Uploader);
            row.WrittenLive.Should().BeTrue();
            row.SentFingerprint.Should().Be(FingerprintOf(copy));
        });
        raised.Updated.Should().ContainSingle();
        upstream.Writes.Count.Should().Be(writes);

        var again = await PullAsync(upstream, [copy]);

        again.Created.Should().BeEmpty();
        again.Updated.Should().BeEmpty();
        upstream.Writes.Count.Should().Be(writes);
    }

    /// <summary>
    /// Write-back sends a meal as one document, whoever wrote its carbs. An edit of it there changes the carbs a person
    /// added in Nocturne and leaves them theirs, so the app of the bolus cannot take them back with it.
    /// </summary>
    [Theory]
    [InlineData("insulin")]
    [InlineData("carbs")]
    public async Task AnUpstreamEditOfAMeal_LeavesTheCarbsAPersonAddedTheirs(string field)
    {
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        var bolus = Meal(legacyId, UniqueSlot());
        (bolus.EventType, bolus.Carbs) = ("Correction Bolus", null);
        await CreateAsync(upstream, bolus);
        Guid carbsId;
        await using (var scope = OpenTenantScope())
        {
            var stored = (await scope.ServiceProvider.GetRequiredService<IBolusRepository>().GetByLegacyIdAsync(legacyId))!;
            carbsId = (await scope.ServiceProvider.GetRequiredService<ICarbIntakeRepository>().CreateAsync(
                new CarbIntake { Timestamp = stored.Timestamp, Carbs = 30, CorrelationId = stored.CorrelationId }, WriteOrigin.Live)).Id;
        }

        Treatment served;
        await using (var scope = OpenTenantScope())
            served = (await scope.ServiceProvider.GetRequiredService<ITreatmentService>().GetTreatmentByIdAsync(legacyId))!;
        served.Carbs.Should().Be(30);
        await UpdateAsync(upstream, legacyId, served);
        var copy = Held(upstream).Should().ContainSingle().Subject;
        copy[field] = field == "insulin" ? 3.5 : 55;
        var writes = upstream.Writes.Count;

        await PullAsync(upstream, [copy]);

        var expected = (LegacyId: (string?)null, Carbs: field == "carbs" ? 55.0 : 30.0);
        (await CarbsAsync()).Should().Be(expected);
        (await BolusesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(field == "insulin" ? 3.5 : 2);
        var again = await PullAsync(upstream, [copy]);
        again.Created.Concat(again.Updated).Should().BeEmpty();
        upstream.Writes.Count.Should().Be(writes);

        await using (var scope = OpenTenantScope())
        {
            bolus.Id = legacyId;
            bolus.IsValid = false;
            await scope.ServiceProvider.GetRequiredService<ITreatmentService>().CreateTreatmentsAsync([bolus]);
        }

        (await BolusesAsync(legacyId)).Should().BeEmpty();
        (await CarbsAsync()).Should().Be(expected);

        async Task<(string? LegacyId, double Carbs)> CarbsAsync()
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            var row = await db.CarbIntakes.AsNoTracking().SingleAsync(c => c.Id == carbsId);
            return (row.LegacyId, row.Carbs);
        }
    }

    /// <summary>
    /// <c>isValid: false</c> ends as it does on a record write-back never sent: the upload names the
    /// record by its id, so the record is deleted. Write-back sends no delete, and the next pull stores
    /// nothing.
    /// </summary>
    [Theory]
    [InlineData("15.0.8")]
    [InlineData("15.0.6")]
    public async Task AnUpstreamInvalidation_DeletesTheRecord_AndIsNotSentBack(string version)
    {
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments(version);
        await CreateAsync(upstream, Meal(legacyId, UniqueSlot()));
        var copy = Held(upstream).Single();
        copy["isValid"] = false;
        var writes = upstream.Writes.Count;

        var raised = await PullAsync(upstream, [copy]);

        (await BolusesAsync(legacyId)).Should().BeEmpty();
        (await CarbIntakesAsync(legacyId)).Should().BeEmpty();
        raised.Created.Should().BeEmpty();
        raised.Updated.Should().BeEmpty();
        upstream.Writes.Count.Should().Be(writes);

        var again = await PullAsync(upstream, [copy]);

        again.Created.Should().BeEmpty();
        again.Updated.Should().BeEmpty();
        (await BolusesAsync(legacyId)).Should().BeEmpty();
        upstream.Writes.Count.Should().Be(writes);
    }

    /// <summary>
    /// The pull restamps a record it applies an upstream edit to, so the record still counts as sent
    /// and its delete removes the edited copy.
    /// </summary>
    [Fact]
    public async Task ARecordAnUpstreamEditWasAppliedTo_DeletedInNocturne_LosesTheEditedCopyUpstream()
    {
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await CreateAsync(upstream, Meal(legacyId, UniqueSlot()));
        var copy = Held(upstream).Single();
        copy["insulin"] = 3.5;
        await PullAsync(upstream, [copy]);
        (await BolusesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(3.5);

        await DeleteAsync(upstream, legacyId);

        upstream.Documents.Should().BeEmpty();
    }

    /// <summary>
    /// An upstream edit that changes a record's kind moves it into another table, whose row the edit writes. The
    /// record still went upstream, so its delete removes the edited copy.
    /// </summary>
    [Fact]
    public async Task ARecordWhoseKindChangedUpstream_DeletedInNocturne_LosesTheEditedCopyUpstream()
    {
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await CreateAsync(upstream, new Treatment
        {
            Id = legacyId,
            EventType = "Correction Bolus",
            Insulin = 1.5,
            CreatedAt = At(UniqueSlot()),
            DataSource = Uploader,
        });
        var changed = Held(upstream).Single();
        changed["eventType"] = "Carb Correction";
        changed.Remove("insulin");
        changed.Remove("amount");
        changed["carbs"] = 15;
        await PullAsync(upstream, [changed]);
        (await BolusesAsync(legacyId)).Should().BeEmpty();
        (await CarbIntakesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(15);

        await DeleteAsync(upstream, legacyId);

        upstream.Writes.Count(m => m == HttpMethod.Delete).Should().Be(1);
        upstream.Documents.Should().BeEmpty();
    }

    /// <summary>
    /// A meal stored as one record goes upstream as its bolus and its carbs. Each document pulled back
    /// unchanged is an echo. One changed upstream names the whole meal's record, which it cannot be
    /// written to alone, so the meal is kept as it is.
    /// </summary>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "insulin")]
    [InlineData(false, "carbs")]
    [InlineData(true, "carbs")]
    public async Task ASplitMealsDocuments_EachLeaveTheMealAsItIs(bool v15_0_8, string? changed)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new PreBolusSplittingNightscout(v15_0_8);
        await CreateAsync(upstream, Meal(legacyId, slot, preBolus: 15));
        var served = JsonNode.Parse(upstream.Served())!.AsArray().Select(d => d!.AsObject()).ToList();
        served.Should().HaveCount(2);
        if (changed is not null)
            served.Single(d => d[changed] is not null)[changed] = 99;
        var bolusBefore = await BolusesAsync(legacyId);
        var carbsBefore = await CarbIntakesAsync(legacyId);

        var raised = await PullAsync(upstream, served);

        var sent = WriteBackFingerprint.Stored(
            [.. JsonNode.Parse(upstream.Served())!.AsArray().OrderBy(d => d!["carbs"] is null ? 0 : 1).Select(d => FingerprintOf(d!.AsObject()))]);
        bolusBefore.Should().ContainSingle().Which.SentFingerprint.Should().Be(sent);
        carbsBefore.Should().ContainSingle().Which.SentFingerprint.Should().Be(sent);
        (await BolusesAsync(legacyId)).Should().Equal(bolusBefore);
        (await CarbIntakesAsync(legacyId)).Should().Equal(carbsBefore);
        raised.Created.Should().BeEmpty();
        raised.Updated.Should().BeEmpty();
    }

    /// <summary>
    /// An upstream edit applied to a record keeps it the record's own, so an edit made in Nocturne
    /// afterwards is still written back, and the pull after that is an echo.
    /// </summary>
    [Fact]
    public async Task ANocturneEditAfterAnAppliedUpstreamEdit_IsWrittenBack()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await CreateAsync(upstream, Meal(legacyId, slot));
        var copy = Held(upstream).Single();
        copy["insulin"] = 3.5;
        await PullAsync(upstream, [copy]);
        var writes = upstream.Writes.Count;

        var edit = Meal(legacyId, slot);
        edit.Insulin = 5;
        await UpdateAsync(upstream, legacyId, edit);

        upstream.Writes.Count.Should().BeGreaterThan(writes);
        var held = Held(upstream).Single();
        ((double)held["insulin"]!).Should().Be(5);
        (await BolusesAsync(legacyId)).Should().ContainSingle()
            .Which.Should().Be(new StoredRow(5, Uploader, true, KeptFieldsFingerprint.Without(FingerprintOf(held))));
        var again = await PullAsync(upstream, [held]);
        again.Updated.Should().BeEmpty();
    }

    /// <summary>
    /// A temp basal a V4 client wrote with its own sync identifier serves it through the Nightscout API, so an
    /// edit sent back as it was read keeps it, and write-back sends it upstream with the edit.
    /// </summary>
    [Fact]
    public async Task ATempBasalAV4ClientWroteWithASyncIdentifier_ServesIt_AndItsEditTakesItUpstream()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        await using (var scope = OpenTenantScope())
        {
            await scope.ServiceProvider.GetRequiredService<ITempBasalRepository>().CreateAsync(new TempBasal
            {
                StartTimestamp = slot.UtcDateTime,
                EndTimestamp = slot.UtcDateTime.AddMinutes(30),
                Rate = 1.25,
                Origin = TempBasalOrigin.Algorithm,
                LegacyId = legacyId,
                DataSource = "v4-client",
                SyncIdentifier = "v4-sync-1",
            }, WriteOrigin.Live);
        }
        var upstream = new FakeNightscoutTreatments("15.0.8");
        upstream.Seed(new JsonObject
        {
            ["_id"] = legacyId,
            ["eventType"] = "Temp Basal",
            ["absolute"] = 1.25,
            ["duration"] = 30,
            ["created_at"] = At(slot),
        }, asObjectId: true);

        Treatment served;
        await using (var scope = OpenTenantScope())
            served = (await scope.ServiceProvider.GetRequiredService<ITreatmentService>().GetTreatmentByIdAsync(legacyId))!;
        served.SyncIdentifier.Should().Be("v4-sync-1");

        served.Absolute = 1.5;
        served.Rate = 1.5;
        await UpdateAsync(upstream, legacyId, served);

        var held = upstream.Documents.Should().ContainSingle().Which.Document;
        ((double)held["absolute"]!).Should().Be(1.5);
        ((string?)held["syncIdentifier"]).Should().Be("v4-sync-1");
    }

    /// <summary>
    /// An upstream edit that turns a meal into a correction drops its carbs: the record keeps no live
    /// carb intake, what is left matches the edited document, and the next pull is an echo.
    /// </summary>
    [Fact]
    public async Task AnUpstreamEditThatDropsTheCarbs_LeavesOnlyTheBolus()
    {
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await CreateAsync(upstream, Meal(legacyId, UniqueSlot()));
        var copy = Held(upstream).Single();
        copy["eventType"] = "Correction Bolus";
        copy.Remove("carbs");
        var writes = upstream.Writes.Count;

        var raised = await PullAsync(upstream, [copy]);

        (await BolusesAsync(legacyId)).Should().ContainSingle()
            .Which.Should().Be(new StoredRow(2, Uploader, true, FingerprintOf(copy)));
        (await CarbIntakesAsync(legacyId)).Should().BeEmpty();
        raised.Updated.Should().HaveCount(1);
        upstream.Writes.Count.Should().Be(writes);

        var again = await PullAsync(upstream, [copy]);

        again.Created.Should().BeEmpty();
        again.Updated.Should().BeEmpty();
    }

    /// <summary>
    /// A meal a connector stored with its carbs under a legacy id of their own, both halves sent upstream.
    /// </summary>
    /// <returns>
    /// The copies upstream holds, each under the ObjectId its half was sent as: the carbs as sent, the meal
    /// edited there since.
    /// </returns>
    private async Task<(JsonObject EditedMeal, JsonObject Carbs)> SentApartMealAsync(
        string mealId, string carbsId, DateTimeOffset? at = null)
    {
        var slot = at ?? UniqueSlot();
        JsonObject Document(string id, string eventType, string dose, double amount) => new()
        {
            ["_id"] = MongoObjectId.Coerce(id),
            ["eventType"] = eventType,
            [dose] = amount,
            ["created_at"] = At(slot),
        };
        var meal = Document(mealId, "Meal Bolus", "insulin", 2);
        var carbs = Document(carbsId, "Carb Correction", "carbs", 30);

        await using var scope = OpenTenantScope();
        var correlation = Guid.CreateVersion7();
        await scope.ServiceProvider.GetRequiredService<IBolusRepository>().CreateAsync(new Bolus
        {
            Timestamp = slot.UtcDateTime,
            Insulin = 2,
            LegacyId = mealId,
            CorrelationId = correlation,
            DataSource = Uploader,
        }, WriteOrigin.Live);
        await scope.ServiceProvider.GetRequiredService<ICarbIntakeRepository>().CreateAsync(new CarbIntake
        {
            Timestamp = slot.UtcDateTime,
            Carbs = 30,
            LegacyId = carbsId,
            CorrelationId = correlation,
            DataSource = Uploader,
        }, WriteOrigin.Live);
        await scope.ServiceProvider.GetRequiredService<IWriteBackSentRecords>().RecordSentAsync(
        [
            new WriteBackSentRecord(mealId, null, [FingerprintOf(meal)]),
            new WriteBackSentRecord(carbsId, null, [FingerprintOf(carbs)]),
        ]);

        meal["insulin"] = 3.5;
        return (meal, carbs);
    }

    [Theory]
    [InlineData("objectid", false)]
    [InlineData("uuid", false)]
    [InlineData("uuid upper-case identifier", false)]
    [InlineData("other", false)]
    [InlineData("objectid", true)]
    [InlineData("uuid", true)]
    public async Task AMealPulledWithoutCarbs_KeepsThoseStoredApart_WhenTheyComeBackAsAnEcho(string shape, bool recent)
    {
        var mealId = MongoObjectId.NewObjectId();
        var carbsId = shape switch
        {
            "objectid" => MongoObjectId.NewObjectId(),
            "other" => $"integration-carbs-{Guid.NewGuid():N}",
            _ => Guid.NewGuid().ToString(),
        };
        var upstream = new FakeNightscoutTreatments("15.0.8");
        var (meal, carbs) = await SentApartMealAsync(mealId, carbsId);
        if (shape == "uuid upper-case identifier")
        {
            carbs["_id"] = MongoObjectId.NewObjectId();
            carbs["identifier"] = carbsId.ToUpperInvariant();
        }
        var before = await CarbIntakesAsync(carbsId);

        var raised = await PullAsync(upstream, [meal, carbs], recent);

        (await BolusesAsync(mealId)).Should().ContainSingle().Which.Amount.Should().Be(3.5);
        before.Should().ContainSingle().Which.Amount.Should().Be(30);
        (await CarbIntakesAsync(carbsId)).Should().Equal(before);
        (await CarbIntakesAsync((string)carbs["_id"]!)).Should().HaveCount(shape == "objectid" ? 1 : 0);
        raised.Created.Should().BeEmpty();
        raised.Updated.Should().ContainSingle("only the meal is announced").Which.Insulin.Should().Be(3.5);
        upstream.Writes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMealPulledWithoutCarbs_LosesThoseStoredApart_WhenTheyDoNotComeBack(bool recent)
    {
        var mealId = MongoObjectId.NewObjectId();
        var carbsId = MongoObjectId.NewObjectId();
        var (meal, _) = await SentApartMealAsync(mealId, carbsId);

        await PullAsync(new FakeNightscoutTreatments("15.0.8"), [meal], recent);

        (await BolusesAsync(mealId)).Should().ContainSingle().Which.Amount.Should().Be(3.5);
        (await CarbIntakesAsync(carbsId)).Should().BeEmpty();
    }

    /// <summary>
    /// 51 documents of one sync, years before the recent window: 49 newer doses, then the edited meal and its carbs at
    /// one time, on both sides of the edge of a batch of 50 or of a crawled page of 50.
    /// </summary>
    /// <returns>The meal's id, the carbs' id, and the time the sync reads from.</returns>
    private async Task<(string MealId, string CarbsId, DateTimeOffset Slot)> SeedMealAcrossABatchEdgeAsync(
        FakeNightscoutTreatments upstream, bool mealFirst, bool carbsUpstream = true)
    {
        var (mealId, carbsId, slot) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId(), UniqueSlot());
        for (var i = 1; i <= (carbsUpstream ? 49 : 50); i++)
            upstream.Add(MongoObjectId.NewObjectId(), slot.AddSeconds(10 * i), d => Correction(d, i / 10.0));
        var (meal, carbs) = await SentApartMealAsync(mealId, carbsId, slot);
        JsonObject[] served = !carbsUpstream ? [meal] : mealFirst ? [meal, carbs] : [carbs, meal];
        foreach (var document in served)
            upstream.Seed(document, asObjectId: true);
        return (mealId, carbsId, slot);
    }

    [Theory]
    [InlineData(false, 1000)]
    [InlineData(true, 1000)]
    [InlineData(false, 50)]
    [InlineData(true, 50)]
    public async Task AMealSyncedWithoutCarbs_KeepsThoseStoredApart_WhenTheyAreInAnotherBatch(bool mealFirst, int maxCount)
    {
        var upstream = new FakeNightscoutTreatments("15.0.8");
        var (mealId, carbsId, slot) = await SeedMealAcrossABatchEdgeAsync(upstream, mealFirst);
        var before = await StoredCarbsIdsAsync(carbsId);

        await SyncAsync(upstream, maxCount, from: slot.UtcDateTime.AddMinutes(-5));

        (await BolusesAsync(mealId)).Should().ContainSingle().Which.Amount.Should().Be(3.5);
        before.Should().ContainSingle();
        (await StoredCarbsIdsAsync(carbsId)).Should().Equal(before, "the carbs are not deleted and stored again");
        upstream.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task AMealSyncedWithoutCarbs_LosesThoseStoredApart_WhenTheSourceNoLongerHoldsThem()
    {
        var upstream = new FakeNightscoutTreatments("15.0.8");
        var (mealId, carbsId, slot) = await SeedMealAcrossABatchEdgeAsync(upstream, mealFirst: true, carbsUpstream: false);

        await SyncAsync(upstream, from: slot.UtcDateTime.AddMinutes(-5));

        (await BolusesAsync(mealId)).Should().ContainSingle().Which.Amount.Should().Be(3.5);
        (await CarbIntakesAsync(carbsId)).Should().BeEmpty();
    }

    /// <summary>
    /// A source that fails the read for the carbs leaves the meal as it was. The page stays owed, so a later sync that
    /// starts above it still writes the meal.
    /// </summary>
    [Fact]
    public async Task AMealSyncedWithoutCarbs_IsWrittenByALaterSync_WhenTheSourceDoesNotAnswerForThem()
    {
        var upstream = new FakeNightscoutTreatments("15.0.8");
        var (mealId, carbsId, slot) = await SeedMealAcrossABatchEdgeAsync(upstream, mealFirst: false);
        var before = await StoredCarbsIdsAsync(carbsId);
        upstream.FailsWithBadGateway = query =>
            Regex.Match(query, @"find\[created_at\]\[\$lte\]=([^&]+)") is { Success: true } lte
            && DateTimeOffset.Parse(lte.Groups[1].Value, CultureInfo.InvariantCulture) < slot.AddDays(2);

        await SyncAsync(upstream, from: slot.UtcDateTime.AddMinutes(-5), succeeds: false);

        (await BolusesAsync(mealId)).Should().ContainSingle().Which.Amount.Should().Be(2);
        (await StoredCarbsIdsAsync(carbsId)).Should().Equal(before);

        upstream.FailsWithBadGateway = null;
        await SyncAsync(upstream, from: slot.UtcDateTime.AddDays(1), scheduled: true);

        (await BolusesAsync(mealId)).Should().ContainSingle().Which.Amount.Should().Be(3.5);
        (await StoredCarbsIdsAsync(carbsId)).Should().ContainSingle().And.Equal(before);
    }

    /// <summary>The store refuses the page that holds both, so the recent publish sends the meal and the carbs alone.</summary>
    [Fact]
    public async Task AMealSyncedWithoutCarbs_KeepsThoseStoredApart_WhenTheRecentPublishSendsOneRecordAtATime()
    {
        var upstream = new FakeNightscoutTreatments("15.0.8");
        var slot = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeMilliseconds());
        var (mealId, carbsId) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId());
        var (meal, carbs) = await SentApartMealAsync(mealId, carbsId, slot);
        upstream.Seed(meal, asObjectId: true);
        upstream.Seed(carbs, asObjectId: true);
        var before = await StoredCarbsIdsAsync(carbsId);

        await SyncAsync(upstream, from: slot.UtcDateTime.AddHours(1), recentOneAtATime: true);

        (await BolusesAsync(mealId)).Should().ContainSingle().Which.Amount.Should().Be(3.5);
        (await StoredCarbsIdsAsync(carbsId)).Should().ContainSingle().And.Equal(before);
    }

    private async Task<List<Guid>> StoredCarbsIdsAsync(string legacyId)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.CarbIntakes.AsNoTracking().Where(c => c.LegacyId == legacyId).Select(c => c.Id).ToListAsync();
    }

    [Fact]
    public async Task MealsPulledWithoutCarbs_OnlyKeepTheCarbsThatComeBack()
    {
        string[] carbsIds = [MongoObjectId.NewObjectId(), Guid.NewGuid().ToString(), MongoObjectId.NewObjectId()];
        var served = new List<JsonObject>();
        for (var i = 0; i < carbsIds.Length; i++)
        {
            var (meal, carbs) = await SentApartMealAsync(MongoObjectId.NewObjectId(), carbsIds[i]);
            served.Add(meal);
            if (i == 1)
                served.Add(carbs);
        }

        await PullAsync(new FakeNightscoutTreatments("15.0.8"), served);

        (await CarbIntakesAsync(carbsIds[0])).Should().BeEmpty();
        (await CarbIntakesAsync(carbsIds[1])).Should().ContainSingle().Which.Amount.Should().Be(30);
        (await CarbIntakesAsync(carbsIds[2])).Should().BeEmpty();
    }

    /// <summary>Carbs changed upstream since they were sent are an edit, not an echo.</summary>
    [Fact]
    public async Task AMealPulledWithoutCarbs_TakesTheUpstreamEditOfThoseStoredApart()
    {
        var carbsId = MongoObjectId.NewObjectId();
        var (meal, carbs) = await SentApartMealAsync(MongoObjectId.NewObjectId(), carbsId);
        carbs["carbs"] = 55;

        await PullAsync(new FakeNightscoutTreatments("15.0.8"), [meal, carbs]);

        (await CarbIntakesAsync(carbsId)).Should().ContainSingle().Which.Amount.Should().Be(55);
    }

    /// <summary>
    /// The user deleted a meal's carb intake in Nocturne, so its tombstone keeps what write-back sent
    /// before. Each later upstream edit still reaches the live bolus.
    /// </summary>
    [Fact]
    public async Task UpstreamEdits_ReachARecordWhoseCarbIntakeTheUserDeleted()
    {
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await CreateAsync(upstream, Meal(legacyId, UniqueSlot()));
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            await db.CarbIntakes.Where(c => c.LegacyId == legacyId).ExecuteUpdateAsync(u => u
                .SetProperty(c => c.DeletedAt, DateTime.UtcNow)
                .SetProperty(c => EF.Property<bool>(c, NocturneDbContext.DeletedByUserProperty), true));
        }

        foreach (var insulin in new[] { 3.5, 4.5 })
        {
            var copy = Held(upstream).Single();
            copy["insulin"] = insulin;

            var raised = await PullAsync(upstream, [copy]);

            raised.Updated.Should().HaveCount(1);
            (await BolusesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(insulin);
        }
    }

    /// <summary>
    /// A record written back before fingerprints were kept has none: any copy of it pulled back is
    /// still taken as its echo, until write-back next sends it.
    /// </summary>
    [Fact]
    public async Task ARecordWrittenBackBeforeFingerprintsWereKept_TakesAnyCopyAsItsEcho()
    {
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await CreateAsync(upstream, Meal(legacyId, UniqueSlot()));
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            await db.Boluses.Where(b => b.LegacyId == legacyId).ExecuteUpdateAsync(u => u.SetProperty(b => b.WriteBackSentFingerprint, (string?)null));
            await db.CarbIntakes.Where(c => c.LegacyId == legacyId).ExecuteUpdateAsync(u => u.SetProperty(c => c.WriteBackSentFingerprint, (string?)null));
        }
        var copy = Held(upstream).Single();
        copy["insulin"] = 3.5;

        var raised = await PullAsync(upstream, [copy]);

        (await BolusesAsync(legacyId)).Should().ContainSingle().Which.Should().Be(new StoredRow(2, Uploader, true, null));
        raised.Updated.Should().BeEmpty();
    }

    /// <summary>
    /// An upstream edit that removes a sent bolus's insulin leaves the record nothing, so the pull deletes it as the
    /// system. Clients are told that it is gone. The delete raises no write-back event and asks for no upstream delete,
    /// so nothing goes upstream.
    /// </summary>
    [Fact]
    public async Task AnUpstreamEditThatRemovesTheInsulin_DeletesTheBolus_AndSendsNothingUpstream()
    {
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await CreateAsync(upstream, new Treatment
        {
            Id = legacyId,
            EventType = "Correction Bolus",
            Insulin = 1.5,
            CreatedAt = At(UniqueSlot()),
            DataSource = Uploader,
        });
        var copy = Held(upstream).Single();
        copy.Remove("insulin");
        var writes = upstream.Writes.Count;
        var sink = new Mock<IDataEventSink<Treatment>>();
        var upstreamDeletion = new Mock<ITreatmentUpstreamDeletion>();

        await using (var scope = OpenTenantScope())
        {
            await PublishPulledAsync(
                [copy],
                ActivatorUtilities.CreateInstance<TreatmentService>(scope.ServiceProvider, sink.Object, upstreamDeletion.Object),
                scope);
        }

        (await BolusesAsync(legacyId)).Should().BeEmpty();
        sink.Verify(s => s.OnServedChangedAsync(
            It.Is<IReadOnlyList<Treatment>>(created => created.Count == 0),
            It.Is<IReadOnlyList<Treatment>>(updated => updated.Count == 0),
            It.Is<IReadOnlyList<Treatment>>(removed => removed.Count == 1 && removed[0].Insulin == 1.5),
            It.IsAny<CancellationToken>()), Times.Once);
        sink.VerifyNoOtherCalls();
        upstreamDeletion.VerifyNoOtherCalls();
        upstream.Writes.Count.Should().Be(writes);
    }

    /// <summary>
    /// The source holds a record under its <c>_id</c> and a copy that names it by <c>identifier</c> at another time.
    /// The connector publishes the <c>_id</c> copy alone, so the stored record follows it on every pull, whichever
    /// copy is newer.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APairOfCopies_LeavesTheStoredRecordEqualToTheIdCopy_OnEveryPull(bool idCopyNewer)
    {
        var key = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);
        var upstream = new FakeNightscoutTreatments("15.0.8");
        upstream.Add(key, at, d => Correction(d, 2));
        await SyncAsync(upstream);
        (await BolusesAsync(key)).Should().ContainSingle().Which.Amount.Should().Be(2);

        upstream.Add(MongoObjectId.NewObjectId(), at.AddMinutes(idCopyNewer ? -10 : 10), d =>
        {
            Correction(d, 5);
            d["identifier"] = key;
        });
        upstream.Edit(key, d => d["insulin"] = 3);

        foreach (var _ in Enumerable.Range(0, 2))
        {
            await SyncAsync(upstream);
            (await BolusesAsync(key)).Should().ContainSingle().Which.Amount.Should().Be(3);
        }
    }

    /// <summary>
    /// The echo rule comes first: the <c>_id</c> copy of a record write-back sent is its echo, and a copy that names it by
    /// <c>identifier</c> with another dose does not reach it, so the pull applies nothing. 15.0.6 keeps the <c>_id</c>
    /// write-back sends; 15.0.8 mints one, which leaves no <c>_id</c> copy.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APairWhoseIdCopyIsTheEcho_AppliesNothing(bool idCopyNewer)
    {
        var legacyId = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);
        var upstream = new FakeNightscoutTreatments("15.0.6");
        await CreateAsync(upstream, new Treatment
        {
            Id = legacyId,
            EventType = "Correction Bolus",
            Insulin = 1.5,
            CreatedAt = At(at),
            DataSource = Uploader,
        });
        var before = await BolusesAsync(legacyId);
        upstream.Documents.Should().ContainSingle().Which.Id.Should().Be(legacyId);
        upstream.Add(MongoObjectId.NewObjectId(), at.AddMinutes(idCopyNewer ? -10 : 10), d =>
        {
            Correction(d, 4);
            d["identifier"] = legacyId;
        });

        foreach (var _ in Enumerable.Range(0, 2))
        {
            await SyncAsync(upstream);
            (await BolusesAsync(legacyId)).Should().ContainSingle().And.Equal(before);
        }
    }

    private const int PageSize = 100;

    /// <summary>
    /// The pair of <see cref="APairWhoseIdCopyIsTheEcho_AppliesNothing"/> on two pages of one read, the copy that names
    /// the record newer and on the first. The crawl leaves that copy to the recent path, which holds the whole read and
    /// leaves it out, so neither its dose nor its lack of one, which would delete the bolus, reaches the record.
    /// </summary>
    [Theory]
    [InlineData(4.0)]
    [InlineData(null)]
    public async Task APairWhoseIdCopyIsTheEcho_OnTwoPages_WithTheOtherCopyNewer_AppliesNothing(double? otherCopysInsulin)
    {
        var legacyId = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        var upstream = new FakeNightscoutTreatments("15.0.6");
        await CreateAsync(upstream, new Treatment
        {
            Id = legacyId,
            EventType = "Correction Bolus",
            Insulin = 1.5,
            CreatedAt = At(at),
            DataSource = Uploader,
        });
        var before = await BolusesAsync(legacyId);
        await SyncAsync(upstream, PageSize);
        foreach (var i in Enumerable.Range(1, PageSize + 10))
            upstream.Add(MongoObjectId.NewObjectId(), at.AddSeconds(10 * i), d => Correction(d, 1));
        upstream.Add(MongoObjectId.NewObjectId(), at.AddSeconds(10 * (PageSize + 11)), d =>
        {
            Correction(d, otherCopysInsulin ?? 0);
            if (otherCopysInsulin is null)
                d.Remove("insulin");
            d["identifier"] = legacyId;
        });

        foreach (var _ in Enumerable.Range(0, 2))
        {
            await SyncAsync(upstream, PageSize);
            (await BolusesAsync(legacyId)).Should().ContainSingle().And.Equal(before);
        }
    }

    /// <summary>
    /// An edit upstream of an override or a pump suspend write-back sent, newer than where the crawl starts. On 15.0.8
    /// that copy names the record by <c>identifier</c> alone, so the crawl leaves it to the recent path, which applies
    /// it whatever its type, as the crawl would, and sends nothing back. The next pull is its echo.
    /// </summary>
    [Theory]
    [InlineData("Temporary Override")]
    [InlineData("Pump Suspend")]
    public async Task AnIdentifierOnlyEditOfASentSpanOrSuspend_IsApplied_AndNotSentBack(string eventType)
    {
        var legacyId = MongoObjectId.NewObjectId();
        var at = DateTimeOffset.UtcNow.AddHours(-3);
        var isOverride = eventType == "Temporary Override";
        var upstream = new FakeNightscoutTreatments("15.0.8");
        upstream.Add(MongoObjectId.NewObjectId(), at.AddHours(-1), d => Correction(d, 1));
        await SyncAsync(upstream);
        await CreateAsync(upstream, new Treatment
        {
            Id = legacyId,
            EventType = eventType,
            Duration = isOverride ? 60 : null,
            Reason = isOverride ? "Custom" : null,
            Notes = "Sent",
            CreatedAt = At(at),
            DataSource = Uploader,
        });
        var copy = upstream.Documents.Should().ContainSingle(d => (string?)d.Document["identifier"] == legacyId).Subject;
        copy.Id.Should().NotBe(legacyId);
        upstream.Edit(copy.Id, d =>
        {
            if (isOverride)
                d["duration"] = 30;
            else
                d["notes"] = "Edited upstream";
        });
        var writes = upstream.Writes.Count;

        await SyncAsync(upstream);

        (await EditedAsync()).Should().Be(isOverride ? "30" : "Edited upstream");
        upstream.Writes.Count.Should().Be(writes);

        var again = await SyncAsync(upstream);

        again.Created.Should().BeEmpty();
        again.Updated.Should().BeEmpty();
        (await EditedAsync()).Should().Be(isOverride ? "30" : "Edited upstream");
        upstream.Writes.Count.Should().Be(writes);

        async Task<string?> EditedAsync()
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            if (!isOverride)
                return (await db.DeviceEvents.AsNoTracking().SingleAsync(e => e.LegacyId == legacyId)).Notes;

            var span = await db.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == legacyId);
            return (span.EndTimestamp - span.StartTimestamp)?.TotalMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Every document an API v3 client uploads carries its <c>identifier</c> beside an ObjectId <c>_id</c> Nightscout
    /// minted, so the crawl leaves each one in the recent window to the recent path. One seen first is stored, the
    /// crawl's reach moves on with what it read though no stored watermark is given, and a change upstream to one
    /// stored is applied.
    /// </summary>
    [Fact]
    public async Task DocumentsAV3ClientUploaded_AreStored_MoveTheCrawlOn_AndTakeEdits()
    {
        var upstream = new FakeNightscoutTreatments("15.0.8");
        var first = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeMilliseconds());
        V3Upload(first, 1);
        await SyncAsync(upstream);

        var second = V3Upload(first.AddHours(1), 2);
        await SyncAsync(upstream);

        (await BolusesAsync(second)).Should().ContainSingle().Which.Amount.Should().Be(2);
        _connectorState.Resume.Should().Contain("Treatments.Through", first.AddHours(1).UtcDateTime);

        var third = V3Upload(first.AddHours(2), 3);
        upstream.Edit(second, d => d["insulin"] = 2.5);
        await SyncAsync(upstream);

        (await BolusesAsync(third)).Should().ContainSingle().Which.Amount.Should().Be(3);
        (await BolusesAsync(second)).Should().ContainSingle().Which.Amount.Should().Be(2.5);
        _connectorState.Resume.Should().Contain("Treatments.Through", first.AddHours(2).UtcDateTime);

        string V3Upload(DateTimeOffset at, double insulin)
        {
            var id = MongoObjectId.NewObjectId();
            upstream.Add(id, at, d =>
            {
                Correction(d, insulin);
                d["identifier"] = Guid.NewGuid().ToString();
            });
            return id;
        }
    }

    /// <summary>
    /// API v3 uploads over 16 hours after a stored one, read by one catch-up whose sync fails after the crawl: the store
    /// refuses the recent publish, or the low-water crawl of a deep import fails. The crawl's marks pass them all. The
    /// crawl stores the uploads the next sync's window does not reach, and holds back the rest. A failed crawl stores
    /// what it held back in the same sync; a refused recent publish leaves it to the next sync, a partial one or, after
    /// an outage, a full one. A low-water crawl that fails on every sync, with uploads older than a full reconcile
    /// reads, still stores every upload.
    /// </summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    public async Task V3UploadsOverMoreThanTheWindow_AreAllStored_WhenTheSyncFailsAfterTheCrawl(
        bool lowWaterFails, bool afterAnOutage, bool failsEverySync)
    {
        var upstream = new FakeNightscoutTreatments("15.0.8");
        var first = DateTimeOffset.FromUnixTimeMilliseconds(
            DateTimeOffset.UtcNow.AddHours(afterAnOutage ? -40 : failsEverySync ? -46 : -20).ToUnixTimeMilliseconds());
        var resumeFrom = first.UtcDateTime.AddMinutes(-5);
        V3Upload(first, 0.5);
        await SyncAsync(upstream, from: resumeFrom);
        await SyncAsync(upstream, from: resumeFrom);
        var uploads = Enumerable.Range(1, 16).Select(h => V3Upload(first.AddHours(h), h)).ToList();

        if (lowWaterFails)
        {
            _connectorState.Resume["Treatments"] = first.UtcDateTime.AddDays(-30);
            upstream.FailsWithBadGateway = query =>
                Regex.Match(query, @"find\[created_at\]\[\$lte\]=([^&]+)") is { Success: true } lte
                && DateTimeOffset.Parse(lte.Groups[1].Value, CultureInfo.InvariantCulture) < first.AddDays(-1);
        }
        await SyncAsync(upstream, from: resumeFrom, recentRefused: !lowWaterFails, succeeds: false, scheduled: lowWaterFails);

        (await BolusesAsync(uploads[0])).Should().ContainSingle("the next window does not reach it, so the crawl stores it");
        if (lowWaterFails)
            (await BolusesAsync(uploads[^2])).Should().ContainSingle("the crawl failed, so what it held back is stored");
        else
            (await BolusesAsync(uploads[^2])).Should().BeEmpty("the next window reads it again, so the crawl holds it back");
        _connectorState.Resume.Should().Contain("Treatments.Through", first.AddHours(16).UtcDateTime);

        if (!failsEverySync)
            upstream.FailsWithBadGateway = null;
        if (afterAnOutage)
            _connectorState.Resume["TreatmentsFullReconcile"] = DateTime.UtcNow.AddHours(-2);
        await SyncAsync(upstream, from: first.UtcDateTime.AddHours(16).AddMinutes(-5), succeeds: !failsEverySync, scheduled: lowWaterFails);

        foreach (var (upload, insulin) in uploads.Select((u, i) => (u, i + 1.0)))
            (await BolusesAsync(upload)).Should().ContainSingle().Which.Amount.Should().Be(insulin);

        string V3Upload(DateTimeOffset at, double insulin)
        {
            var id = MongoObjectId.NewObjectId();
            upstream.Add(id, at, d =>
            {
                Correction(d, insulin);
                d["identifier"] = Guid.NewGuid().ToString();
            });
            return id;
        }
    }

    [Fact]
    public async Task GetSentRowsAsync_NamesTheBolusRowOfAMealWriteBackSent_AndNotOneItRefused()
    {
        var sent = MongoObjectId.NewObjectId();
        var local = MongoObjectId.NewObjectId();
        await CreateAsync(new FakeNightscoutTreatments("15.0.8"), Meal(sent, UniqueSlot()));
        await CreateAsync(new Refusing(), Meal(local, UniqueSlot()));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var sentRow = await db.Boluses.AsNoTracking().Where(b => b.LegacyId == sent).Select(b => b.Id).SingleAsync();
        var localRow = await db.Boluses.AsNoTracking().Where(b => b.LegacyId == local).Select(b => b.Id).SingleAsync();

        await using var scope = OpenTenantScope();
        (await scope.ServiceProvider.GetRequiredService<IWriteBackSentRecords>().GetSentRowsAsync([sentRow, localRow]))
            .Should().BeEquivalentTo([sentRow]);
    }

    /// <summary>
    /// A meal sent whole is edited to split. Upstream takes its bolus, which holds no carbs, and refuses
    /// its carbs. The bolus pulled back is a document of the send Nocturne began, so the meal keeps its
    /// carbs.
    /// </summary>
    [Fact]
    public async Task AMealEditedIntoASplitWhoseCarbsUpstreamRefuses_KeepsItsCarbs()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var held = new FakeNightscoutTreatments("15.0.8");
        var upstream = new Interposed(held);
        await CreateAsync(upstream, Meal(legacyId, slot));
        upstream.RefuseCarbs = true;

        await UpdateAsync(upstream, legacyId, Meal(legacyId, slot, preBolus: 15));
        var bolusOnly = Held(held).Should().ContainSingle().Subject;
        bolusOnly["carbs"].Should().BeNull();

        var raised = await PullAsync(upstream, [bolusOnly]);

        raised.Updated.Should().BeEmpty();
        (await BolusesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(2);
        (await CarbIntakesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(30);
    }

    /// <summary>
    /// A pull that runs once upstream has taken a send and before Nocturne stamps it, here before the
    /// carbs of a meal edited to split are even sent, reads what upstream holds as an echo. The edit
    /// made in Nocturne stays, and so do the meal's carbs.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(15.0)]
    public async Task APullBetweenAnAcceptedSendAndItsStamp_AppliesNothing(double? preBolus)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var held = new FakeNightscoutTreatments("15.0.8");
        var upstream = new Interposed(held);
        await CreateAsync(upstream, Meal(legacyId, slot));
        Raised? raisedBetween = null;
        upstream.OnAccepted = async () => raisedBetween = await PullAsync(upstream, Held(held));
        var edit = Meal(legacyId, slot, preBolus);
        edit.Insulin = 5;

        await UpdateAsync(upstream, legacyId, edit);

        raisedBetween.Should().NotBeNull();
        raisedBetween!.Created.Should().BeEmpty();
        raisedBetween.Updated.Should().BeEmpty();
        (await BolusesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(5);
        (await CarbIntakesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(30);
        var again = await PullAsync(upstream, Held(held));
        again.Updated.Should().BeEmpty();
    }

    /// <summary>
    /// A send upstream refuses whole leaves a record never sent reading as never sent, and one sent
    /// before as sent. The copy upstream still holds of the latter is still its echo.
    /// </summary>
    [Fact]
    public async Task ASendUpstreamRefusesWhole_LeavesWhetherTheRecordWasSentAsItWas()
    {
        var neverSent = MongoObjectId.NewObjectId();
        var sentBefore = MongoObjectId.NewObjectId();
        var held = new FakeNightscoutTreatments("15.0.8");
        var neverSlot = UniqueSlot();
        var sentSlot = UniqueSlot();
        await CreateAsync(new Refusing(), Meal(neverSent, neverSlot));
        await CreateAsync(held, Meal(sentBefore, sentSlot));

        await UpdateAsync(new Refusing(), neverSent, Meal(neverSent, neverSlot, preBolus: 15));
        var sentEdit = Meal(sentBefore, sentSlot, preBolus: 15);
        sentEdit.Insulin = 5;
        await UpdateAsync(new Refusing(), sentBefore, sentEdit);

        (await BolusesAsync(neverSent)).Should().ContainSingle().Which.SentFingerprint.Should().BeNull();
        (await CarbIntakesAsync(neverSent)).Should().ContainSingle().Which.SentFingerprint.Should().BeNull();
        var raised = await PullAsync(held, Held(held));
        raised.Updated.Should().BeEmpty();
        (await BolusesAsync(sentBefore)).Should().ContainSingle().Which.Amount.Should().Be(5);
        (await CarbIntakesAsync(sentBefore)).Should().ContainSingle().Which.Amount.Should().Be(30);
    }

    /// <summary>
    /// A document under the id write-back sends a meal's split-off carbs under can only be such carbs,
    /// left upstream by an earlier send. Pulled back changed while the meal went upstream whole, it is
    /// not applied to the meal, which it would strip of its bolus.
    /// </summary>
    [Fact]
    public async Task ACopyUnderTheSplitOffCarbsId_IsNotAppliedToAMealSentWhole()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await CreateAsync(upstream, Meal(legacyId, slot));
        var carbsId = PreBolusSplit.WriteBackCarbsId(legacyId);
        var staleCarbs = new JsonObject
        {
            ["_id"] = MongoObjectId.Coerce(carbsId),
            ["identifier"] = carbsId,
            ["eventType"] = "Meal Bolus",
            ["carbs"] = 45,
            ["created_at"] = At(slot.AddMinutes(15)),
        };

        var raised = await PullAsync(upstream, [staleCarbs]);

        raised.Created.Should().BeEmpty();
        raised.Updated.Should().BeEmpty();
        (await BolusesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(2);
        (await CarbIntakesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(30);
    }

    /// <summary>
    /// A record created through v4 has no legacy id, so write-back sends it under its own uuid and
    /// stamps it by that uuid. An upstream edit of it takes the id it came back under as its legacy id,
    /// is applied and stamped under it, and the next pull is an echo.
    /// </summary>
    [Fact]
    public async Task AnUpstreamEditOfARecordWithNoLegacyId_IsAppliedOnce()
    {
        var slot = UniqueSlot();
        var created = await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/boluses", new { timestamp = slot, insulin = 2.5 });
        created.IsSuccessStatusCode.Should().BeTrue();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await using (var scope = OpenTenantScope())
        {
            var treatment = await scope.ServiceProvider.GetRequiredService<ITreatmentService>().GetTreatmentByIdAsync(id.ToString());
            treatment.Should().NotBeNull();
            treatment!.LegacyId.Should().BeNull();
            await WriteBack(upstream, scope.ServiceProvider).OnCreatedAsync([treatment]);
        }

        var copy = Held(upstream).Should().ContainSingle().Subject;
        (await BolusRowAsync(id)).SentFingerprint.Should().Be(FingerprintOf(copy));
        copy["insulin"] = 4;

        var raised = await PullAsync(upstream, [copy]);

        raised.Updated.Should().HaveCount(1);
        var row = await BolusRowAsync(id);
        row.Amount.Should().Be(4);
        row.SentFingerprint.Should().Be(FingerprintOf(copy));
        var again = await PullAsync(upstream, [copy]);
        again.Created.Should().BeEmpty();
        again.Updated.Should().BeEmpty();
    }

    /// <summary>A bolus of 2.5 U created through v4, which has no legacy id, as write-back sent it to <paramref name="upstream"/>.</summary>
    private async Task<Guid> SentUnkeyedBolusAsync(DateTimeOffset slot, HttpMessageHandler upstream)
    {
        var created = await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/boluses", new { timestamp = slot, insulin = 2.5 });
        created.IsSuccessStatusCode.Should().BeTrue();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await using (var scope = OpenTenantScope())
        {
            var treatment = await scope.ServiceProvider.GetRequiredService<ITreatmentService>().GetTreatmentByIdAsync(id.ToString());
            await WriteBack(upstream, scope.ServiceProvider).OnCreatedAsync([treatment!]);
        }

        return id;
    }

    /// <summary>
    /// A person's edit is saved and written back after a pull planned the copy it read and before it stores it. The edit
    /// stays, whether the copy was the echo or had been edited upstream, which the edit replaced there.
    /// </summary>
    [Theory]
    [InlineData(2.5)]
    [InlineData(3.0)]
    public async Task AnEditWrittenBackBetweenThePlanAndTheWriteOfAPull_Stays(double read)
    {
        var slot = UniqueSlot();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        var id = await SentUnkeyedBolusAsync(slot, upstream);
        upstream.Documents.Single().Document["insulin"] = read;
        var pulled = Pulled([
            .. Copied(upstream),
            new JsonObject { ["_id"] = MongoObjectId.NewObjectId(), ["eventType"] = "Correction Bolus", ["insulin"] = 1, ["created_at"] = At(slot.AddMinutes(10)) },
        ]);

        await using (var scope = OpenTenantScope())
        {
            var service = ActivatorUtilities.CreateInstance<TreatmentService>(
                scope.ServiceProvider, (IDataEventSink<Treatment>)WriteBack(upstream, scope.ServiceProvider));
            TreatmentRepublish selected;
            using (NightscoutPull.Begin())
                selected = await service.SelectForRepublishAsync(DataSources.NightscoutConnector, pulled);

            await UpdateAsync(upstream, MongoObjectId.FromGuid(id), new Treatment
            {
                Id = MongoObjectId.FromGuid(id),
                EventType = "Correction Bolus",
                Insulin = 4,
                CreatedAt = At(slot),
            });

            var publisher = ConnectorStoreFailures<ITreatmentPublisher>.Over(
                ActivatorUtilities.CreateInstance<TreatmentPublisher>(scope.ServiceProvider, (ITreatmentService)service));
            (await publisher.PublishTreatmentsAsync(
                [.. selected.Decompose, .. selected.Echoes], DataSources.NightscoutConnector, WriteOrigin.Live)).Should().BeTrue();
        }

        var row = await BolusRowAsync(id);
        row.Amount.Should().Be(4);
        row.DataSource.Should().NotBe(DataSources.NightscoutConnector);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Boluses.CountAsync(b => b.Timestamp == slot.UtcDateTime)).Should().Be(1);
    }

    /// <summary>
    /// v0.2.3 left a copy of a dose under its record's uuid, and the copy write-back keeps current is under that uuid's
    /// prefix. One pull of both follows the current one, in either order: the old one is no edit made upstream.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACopyUnderAnOlderNameOfTheRecord_IsNoUpstreamEdit(bool oldFirst)
    {
        var slot = UniqueSlot();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        var id = await SentUnkeyedBolusAsync(slot, upstream);

        var current = Held(upstream).Should().ContainSingle().Subject;
        var old = (JsonObject)current.DeepClone();
        old["_id"] = MongoObjectId.NewObjectId();
        old["identifier"] = id.ToString();
        old["insulin"] = 2;
        JsonObject[] both = oldFirst ? [old, current] : [current, old];

        foreach (var insulin in new[] { 2.5, 2.5, 3, 3 })
        {
            current["insulin"] = insulin;
            await PullAsync(upstream, both);

            var row = await BolusRowAsync(id);
            row.Amount.Should().Be(insulin);
            row.DataSource.Should().NotBe(DataSources.NightscoutConnector);
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            (await db.Boluses.CountAsync(b => b.Timestamp == slot.UtcDateTime)).Should().Be(1);
        }
    }

    /// <summary>
    /// The pull that reads the older copy of a dose does not read the current one: it is on another page of the crawl. The
    /// older copy is no edit while Nightscout holds the current one.
    /// </summary>
    [Theory]
    [InlineData(1000, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task AnOlderCopyOnAnotherPageThanTheCurrentOne_IsNoUpstreamEdit(int pageSize, bool oldIsNewer)
    {
        var slot = UniqueSlot();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        var id = await SentUnkeyedBolusAsync(slot, upstream);
        var older = slot.AddMinutes(oldIsNewer ? 3 : -3);
        upstream.Add(MongoObjectId.NewObjectId(), older, document =>
        {
            Correction(document, 2);
            document["identifier"] = id.ToString();
        });

        for (var sync = 0; sync < 2; sync++)
        {
            await SyncAsync(upstream, pageSize, slot.UtcDateTime.AddMinutes(-10));

            (await BolusRowAsync(id)).Amount.Should().Be(2.5);
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            (await db.Boluses.CountAsync(b => b.Timestamp == older.UtcDateTime)).Should().Be(0);
        }
    }

    /// <summary>A dose no later write-back sent again has its only copy under the older name, and an edit of that one is applied.</summary>
    [Fact]
    public async Task AnUpstreamEditOfTheOnlyCopy_IsAppliedUnderItsOlderName()
    {
        var slot = UniqueSlot();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        var id = await SentUnkeyedBolusAsync(slot, upstream);
        var only = upstream.Documents.Single().Document;
        only["identifier"] = id.ToString();
        only["_id"] = MongoObjectId.NewObjectId();
        only["insulin"] = 3;

        await SyncAsync(upstream, from: slot.UtcDateTime.AddMinutes(-10));

        (await BolusRowAsync(id)).Amount.Should().Be(3);
    }

    /// <summary>An import has no pull's source to ask, so the dose Nocturne holds stays.</summary>
    [Fact]
    public async Task AnOlderCopyWithNoSourceToAsk_LeavesTheDose()
    {
        var slot = UniqueSlot();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        var id = await SentUnkeyedBolusAsync(slot, upstream);
        var old = (JsonObject)Held(upstream).Single().DeepClone();
        old["_id"] = MongoObjectId.NewObjectId();
        old["identifier"] = id.ToString();
        old["insulin"] = 2;

        await ImportAsync([old]);

        (await BolusRowAsync(id)).Amount.Should().Be(2.5);
    }

    /// <summary>
    /// The sent meal of <see cref="SentApartMealAsync"/>, and a copy of its carbs that an earlier pull stored under
    /// <paramref name="copyId"/>, in one duplicate group with them.
    /// </summary>
    /// <returns>The meal edited upstream, and the copy as it comes back re-typed to a note.</returns>
    private async Task<(JsonObject EditedMeal, JsonObject RetypedCopy)> SentApartMealWithPulledCopyAsync(
        string mealId, string carbsId, string copyId, bool copyLed)
    {
        var (meal, _) = await SentApartMealAsync(mealId, carbsId);
        var createdAt = (string)meal["created_at"]!;
        await PullAsync(new FakeNightscoutTreatments("15.0.8"),
        [
            new JsonObject { ["_id"] = copyId, ["eventType"] = "Carb Correction", ["carbs"] = 30, ["created_at"] = createdAt },
        ], recent: true);

        var slot = DateTimeOffset.Parse(createdAt, CultureInfo.InvariantCulture);
        await LinkAsCopiesAsync<CarbIntakeEntity>(
            RecordType.CarbIntake, slot, await LiveIdAsync<CarbIntakeEntity>(carbsId),
            await LiveIdAsync<CarbIntakeEntity>(copyId), copyLed);

        return (meal, NoteDocument(copyId, slot));
    }

    private async Task<Guid> LiveIdAsync<TEntity>(string legacyId) where TEntity : class, ILegacyIdentified
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return (await db.Set<TEntity>().AsNoTracking().Where(e => e.LegacyId == legacyId).ToListAsync())
            .Should().ContainSingle().Subject.Id;
    }

    /// <summary>Makes the two records one duplicate group, whatever deduplication made of them when they were stored.</summary>
    private async Task LinkAsCopiesAsync<TEntity>(
        RecordType type, DateTimeOffset slot, Guid original, Guid copy, bool copyLed)
        where TEntity : class, IDuplicateFlagged
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        await db.LinkedRecords.Where(l => l.RecordId == original || l.RecordId == copy).ExecuteDeleteAsync();
        var canonical = Guid.CreateVersion7();
        foreach (var (record, leads) in new[] { (original, !copyLed), (copy, copyLed) })
        {
            await db.Set<TEntity>().Where(e => EF.Property<Guid>(e, "Id") == record)
                .ExecuteUpdateAsync(u => u.SetProperty(e => EF.Property<bool>(e, "IsDuplicate"), !leads));
            db.LinkedRecords.Add(new LinkedRecordEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = Fixture.TenantId,
                CanonicalId = canonical,
                RecordType = RecordTypeKeys.Key(type),
                RecordId = record,
                SourceTimestamp = slot.ToUnixTimeMilliseconds(),
                DataSource = record == copy ? DataSources.NightscoutConnector : Uploader,
                IsPrimary = leads,
            });
        }

        await db.SaveChangesAsync();
    }

    /// <summary>Whether the one live record under <paramref name="legacyId"/> leads its duplicate group.</summary>
    private async Task<bool> LeadsAsync<TEntity>(string legacyId) where TEntity : class, ILegacyIdentified, IDuplicateFlagged
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var row = (await db.Set<TEntity>().AsNoTracking().Where(e => e.LegacyId == legacyId).ToListAsync())
            .Should().ContainSingle().Subject;
        return !row.IsDuplicate
            && await db.LinkedRecords.Where(l => l.RecordId == row.Id).Select(l => l.IsPrimary).SingleAsync();
    }

    private static JsonObject DoseDocument(string eventType, string id, DateTimeOffset at)
    {
        var document = new JsonObject { ["_id"] = id, ["eventType"] = eventType, ["created_at"] = At(at) };
        switch (eventType)
        {
            case "Correction Bolus":
                document["insulin"] = 5;
                break;
            case "Carb Correction":
                document["carbs"] = 30;
                break;
            case "Temp Basal":
                (document["absolute"], document["duration"]) = (1.25, 30);
                break;
            case "Temporary Target":
                (document["targetTop"], document["targetBottom"], document["units"], document["duration"]) = (140, 120, "mg/dl", 30);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(eventType), eventType, null);
        }

        return document;
    }

    private const string CrawledEcho = "an echo a crawl leaves out";
    private const string RecentEcho = "an echo a recent pull leaves out";
    private const string Unchanged = "unchanged";
    private const string AnotherSources = "stored by an import";

    /// <summary>
    /// Stores a record as <paramref name="servedAs"/> leaves it out of a pull, and a copy an earlier pull stored under
    /// <paramref name="copyId"/>, in one duplicate group.
    /// </summary>
    /// <returns>The record's document as the source serves it, and the copy's, re-typed to a note.</returns>
    private async Task<(JsonObject Served, JsonObject RetypedCopy)> ServedWithPulledCopyAsync<TEntity>(
        RecordType type, string eventType, string servedAs, string id, string copyId, bool copyLed)
        where TEntity : class, ILegacyIdentified, IDuplicateFlagged
    {
        var slot = UniqueSlot();
        var served = DoseDocument(eventType, id, slot);
        if (servedAs == Unchanged)
        {
            await PullAsync(new FakeNightscoutTreatments("15.0.8"), [served], recent: true);
        }
        else
        {
            var imported = servedAs == AnotherSources;
            var upload = Pulled([served]).Single();
            upload.DataSource = imported ? DataSources.MongoDbImport : Uploader;
            await using var scope = OpenTenantScope();
            (await scope.ServiceProvider.GetRequiredService<ITreatmentService>()
                .CreateTreatmentsAsync([upload], imported ? WriteOrigin.Backfill : WriteOrigin.Live)).Rejected.Should().BeEmpty();
            if (!imported)
                await scope.ServiceProvider.GetRequiredService<IWriteBackSentRecords>()
                    .RecordSentAsync([new WriteBackSentRecord(id, null, [FingerprintOf(served)])]);
        }

        await PullAsync(new FakeNightscoutTreatments("15.0.8"), [DoseDocument(eventType, copyId, slot)], recent: true);
        await LinkAsCopiesAsync<TEntity>(type, slot, await LiveIdAsync<TEntity>(id), await LiveIdAsync<TEntity>(copyId), copyLed);
        return (served, NoteDocument(copyId, slot));
    }

    /// <summary>Each kind and reason to leave a document out, with the documents in both orders and either record leading.</summary>
    public static TheoryData<string, string, bool, bool> LeftOutOfAPull()
    {
        var data = new TheoryData<string, string, bool, bool>();
        foreach (var eventType in new[] { "Correction Bolus", "Temp Basal", "Carb Correction", "Temporary Target" })
            foreach (var servedAs in new[] { CrawledEcho, RecentEcho, Unchanged, AnotherSources })
                foreach (var copyFirst in new[] { false, true })
                    foreach (var copyLed in new[] { false, true })
                        data.Add(eventType, servedAs, copyFirst, copyLed);
        return data;
    }

    [Theory]
    [MemberData(nameof(LeftOutOfAPull))]
    public Task ARecordThePullServesAndLeavesOut_StaysAndLeads_WhenThePullRetypesItsCopy(
        string eventType, string servedAs, bool copyFirst, bool copyLed) => eventType switch
        {
            "Correction Bolus" => StaysAndLeadsAsync<BolusEntity>(RecordType.Bolus, eventType, servedAs, copyFirst, copyLed),
            "Temp Basal" => StaysAndLeadsAsync<TempBasalEntity>(RecordType.TempBasal, eventType, servedAs, copyFirst, copyLed),
            "Carb Correction" => StaysAndLeadsAsync<CarbIntakeEntity>(RecordType.CarbIntake, eventType, servedAs, copyFirst, copyLed),
            _ => StaysAndLeadsAsync<StateSpanEntity>(RecordType.StateSpan, eventType, servedAs, copyFirst, copyLed),
        };

    private async Task StaysAndLeadsAsync<TEntity>(
        RecordType type, string eventType, string servedAs, bool copyFirst, bool copyLed)
        where TEntity : class, ILegacyIdentified, IDuplicateFlagged
    {
        var (id, copyId) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId());
        var (served, note) = await ServedWithPulledCopyAsync<TEntity>(type, eventType, servedAs, id, copyId, copyLed);
        var record = await LiveIdAsync<TEntity>(id);
        var upstream = new FakeNightscoutTreatments("15.0.8");

        await PullAsync(upstream, copyFirst ? [note, served] : [served, note], recent: servedAs != CrawledEcho);

        (await LiveIdAsync<TEntity>(id)).Should().Be(record);
        (await LeadsAsync<TEntity>(id)).Should().BeTrue();
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<TEntity>().CountAsync(e => e.LegacyId == copyId)).Should().Be(0);
        (await db.Notes.CountAsync(n => n.LegacyId == copyId)).Should().Be(1);
        upstream.Writes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Correction Bolus", CrawledEcho)]
    [InlineData("Correction Bolus", Unchanged)]
    [InlineData("Temp Basal", CrawledEcho)]
    [InlineData("Temp Basal", Unchanged)]
    public Task Control_ARecordThePullDoesNotServe_GoesWithItsCopy_WhenThePullRetypesIt(string eventType, string servedAs) =>
        eventType == "Temp Basal"
            ? GoesWithItsCopyAsync<TempBasalEntity>(RecordType.TempBasal, eventType, servedAs)
            : GoesWithItsCopyAsync<BolusEntity>(RecordType.Bolus, eventType, servedAs);

    private async Task GoesWithItsCopyAsync<TEntity>(RecordType type, string eventType, string servedAs)
        where TEntity : class, ILegacyIdentified, IDuplicateFlagged
    {
        var (id, copyId) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId());
        var (_, note) = await ServedWithPulledCopyAsync<TEntity>(type, eventType, servedAs, id, copyId, copyLed: false);

        await PullAsync(new FakeNightscoutTreatments("15.0.8"), [note], recent: servedAs != CrawledEcho);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<TEntity>().CountAsync(e => e.LegacyId == id || e.LegacyId == copyId)).Should().Be(0);
    }

    /// <summary>
    /// A person made the pulled carbs a bolus, and the source has not changed them since, so the edit stands and its
    /// document still says carbs.
    /// </summary>
    [Fact]
    public async Task ARecordRetypedInNocturne_StaysAndLeads_WhenARecentPullRetypesItsCopy()
    {
        var slot = UniqueSlot();
        var (id, copyId) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId());
        var served = DoseDocument("Carb Correction", id, slot);
        await PullAsync(new FakeNightscoutTreatments("15.0.8"), [served], recent: true);
        await using (var scope = OpenTenantScope())
        {
            var edited = await scope.ServiceProvider.GetRequiredService<ITreatmentService>().UpdateTreatmentAsync(id, new Treatment
            {
                Id = id,
                EventType = "Correction Bolus",
                Insulin = 5,
                CreatedAt = At(slot),
                DataSource = DataSources.NightscoutConnector,
            });
            edited.Should().NotBeNull();
        }

        (await CarbIntakesAsync(id)).Should().BeEmpty();
        await PullAsync(new FakeNightscoutTreatments("15.0.8"), [DoseDocument("Correction Bolus", copyId, slot)], recent: true);
        await LinkAsCopiesAsync<BolusEntity>(
            RecordType.Bolus, slot, await LiveIdAsync<BolusEntity>(id), await LiveIdAsync<BolusEntity>(copyId), copyLed: true);

        await PullAsync(new FakeNightscoutTreatments("15.0.8"), [served, NoteDocument(copyId, slot)], recent: true);

        (await LeadsAsync<BolusEntity>(id)).Should().BeTrue();
        (await BolusesAsync(id)).Should().ContainSingle().Which.Amount.Should().Be(5);
        (await BolusesAsync(copyId)).Should().BeEmpty();
    }

    /// <summary>
    /// A bolus entered through v4 has no legacy id until its echo names it, and a recent pull can be the first to.
    /// </summary>
    [Fact]
    public async Task AnEchoedBolusWithNoLegacyId_StaysAndLeads_WhenARecentPullRetypesItsCopy()
    {
        var slot = UniqueSlot();
        var created = await AuthenticatedClient.PostAsJsonAsync("/api/v4/insulin/boluses", new { timestamp = slot, insulin = 5 });
        created.IsSuccessStatusCode.Should().BeTrue();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await using (var scope = OpenTenantScope())
        {
            var treatment = await scope.ServiceProvider.GetRequiredService<ITreatmentService>().GetTreatmentByIdAsync(id.ToString());
            await WriteBack(upstream, scope.ServiceProvider).OnCreatedAsync([treatment!]);
        }

        var echo = Copied(upstream).Should().ContainSingle().Subject;
        var copyId = MongoObjectId.NewObjectId();
        await PullAsync(new FakeNightscoutTreatments("15.0.8"), [DoseDocument("Correction Bolus", copyId, slot)], recent: true);
        await LinkAsCopiesAsync<BolusEntity>(RecordType.Bolus, slot, id, await LiveIdAsync<BolusEntity>(copyId), copyLed: true);

        await PullAsync(new FakeNightscoutTreatments("15.0.8"), [echo, NoteDocument(copyId, slot)], recent: true);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Boluses.AsNoTracking().SingleAsync(b => b.Id == id)).IsDuplicate.Should().BeFalse();
        (await db.LinkedRecords.Where(l => l.RecordId == id).Select(l => l.IsPrimary).SingleAsync()).Should().BeTrue();
        (await BolusesAsync(copyId)).Should().BeEmpty();
    }

    /// <summary>
    /// The pull does not serve the meal's carbs, and serves the meal as it was sent, so nothing says the meal lost them.
    /// </summary>
    [Theory]
    [InlineData("in the batch", false)]
    [InlineData("in the batch", true)]
    [InlineData("left out by a crawl", false)]
    [InlineData("left out by a crawl", true)]
    [InlineData("left out by a recent pull", false)]
    [InlineData("left out by a recent pull", true)]
    public async Task AnEchoedMeal_KeepsItsCarbsStoredApart_WhenAPullRetypesTheirCopy(string echo, bool copyLed)
    {
        var (mealId, carbsId, copyId) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId());
        var (meal, note) = await SentApartMealWithPulledCopyAsync(mealId, carbsId, copyId, copyLed);
        meal["insulin"] = 2;

        if (echo == "in the batch")
        {
            await using var scope = OpenTenantScope();
            using var pull = NightscoutPull.Begin();
            var written = await scope.ServiceProvider.GetRequiredService<ITreatmentService>()
                .CreateTreatmentsAsync(Pulled([meal, note]), WriteOrigin.Live);
            written.Rejected.Should().BeEmpty();
        }
        else
        {
            var upstream = new FakeNightscoutTreatments("15.0.8");
            await PullAsync(upstream, [meal, note], recent: echo == "left out by a recent pull");
            upstream.Writes.Should().BeEmpty();
        }

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var kept = await db.CarbIntakes.AsNoTracking().SingleAsync(c => c.LegacyId == carbsId);
        (kept.Carbs, kept.IsDuplicate).Should().Be((30.0, false));
        (await db.LinkedRecords.Where(l => l.RecordId == kept.Id).Select(l => l.IsPrimary).ToListAsync()).Should().Equal(true);
        (await CarbIntakesAsync(copyId)).Should().BeEmpty();
        (await db.Notes.CountAsync(n => n.LegacyId == copyId)).Should().Be(1);
        (await BolusesAsync(mealId)).Should().ContainSingle().Which.Amount.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Control_AMealEditedUpstream_LosesItsCarbsStoredApart_WhenAPullRetypesTheirCopy(bool recent)
    {
        var (mealId, carbsId, copyId) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId());
        var (meal, note) = await SentApartMealWithPulledCopyAsync(mealId, carbsId, copyId, copyLed: false);

        await PullAsync(new FakeNightscoutTreatments("15.0.8"), [meal, note], recent);

        (await BolusesAsync(mealId)).Should().ContainSingle().Which.Amount.Should().Be(3.5);
        (await CarbIntakesAsync(carbsId)).Should().BeEmpty();
        (await CarbIntakesAsync(copyId)).Should().BeEmpty();
    }

    /// <summary>The bolus is sent as it is stored, so only the carbs it loses make the meal worth sending.</summary>
    [Fact]
    public async Task AMealSentWithoutTheCarbsStoredApart_IsWrittenBackWithoutThem()
    {
        var slot = UniqueSlot();
        var (mealId, carbsId) = (MongoObjectId.NewObjectId(), MongoObjectId.NewObjectId());
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await CreateAsync(upstream, Meal(mealId, slot));
        ((double?)Held(upstream).Should().ContainSingle().Subject["carbs"]).Should().Be(30);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            await db.CarbIntakes.Where(c => c.LegacyId == mealId).ExecuteUpdateAsync(c => c.SetProperty(x => x.LegacyId, carbsId));
        var writes = upstream.Writes.Count;
        var insulinAlone = Meal(mealId, slot);
        insulinAlone.Carbs = null;

        await CreateAsync(upstream, insulinAlone);

        (await CarbIntakesAsync(carbsId)).Should().BeEmpty();
        upstream.Writes.Count.Should().BeGreaterThan(writes);
        ((double?)Held(upstream).Should().ContainSingle().Subject["carbs"] ?? 0).Should().Be(0);
    }

    public static TheoryData<string, string> StaleReads => new()
    {
        { "before the send", "whole" },
        { "before the send", "split to whole" },
        { "before the send", "whole to split" },
        { "between the send and its stamp", "whole" },
        { "between the send and its stamp", "split to whole" },
        { "between the send and its stamp", "whole to split" },
        { "after the stamp", "whole" },
        { "after the stamp", "split to whole" },
        { "after the stamp", "whole to split" },
    };

    /// <summary>
    /// A pull reads what upstream holds, then the user edits the meal in Nocturne and write-back sends
    /// it, and the pull plans what it read at some point of that send, as a reconcile pass that runs
    /// after its crawl does. What it read is a send Nocturne made, so it applies nothing: the edit
    /// stays, and so do the meal's carbs.
    /// </summary>
    [Theory]
    [MemberData(nameof(StaleReads))]
    public async Task APullReadBeforeAnEdit_AppliesNothing_WhenEverItIsPlanned(string planned, string shape)
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var held = new FakeNightscoutTreatments("15.0.8");
        var upstream = new Interposed(held);
        await CreateAsync(upstream, Meal(legacyId, slot, shape == "split to whole" ? 15 : null));
        var read = Copied(held);
        read.Should().HaveCount(shape == "split to whole" ? 2 : 1);
        Raised? stale = null;
        if (planned == "before the send")
            upstream.BeforeWrite = async () => stale = await PullAsync(upstream, read);
        else if (planned == "between the send and its stamp")
            upstream.OnAccepted = async () => stale = await PullAsync(upstream, read);
        var edit = Meal(legacyId, slot, shape == "whole to split" ? 15 : null);
        edit.Insulin = 5;

        await UpdateAsync(upstream, legacyId, edit);
        if (planned == "after the stamp")
            stale = await PullAsync(upstream, read);

        stale.Should().NotBeNull();
        stale!.Created.Should().BeEmpty();
        stale.Updated.Should().BeEmpty();
        (await BolusesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(5);
        (await CarbIntakesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(30);
        var again = await PullAsync(upstream, Held(held));
        again.Updated.Should().BeEmpty();
    }

    /// <summary>
    /// A pull reads what upstream holds, another applies an edit made upstream since, and then the first
    /// plans what it read. That is the send the applied edit replaced, so it reverts nothing.
    /// </summary>
    [Fact]
    public async Task APullReadBeforeAnAppliedUpstreamEdit_DoesNotRevertIt()
    {
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await CreateAsync(upstream, Meal(legacyId, UniqueSlot()));
        var read = Copied(upstream);
        var edited = Held(upstream).Single();
        edited["insulin"] = 3.5;
        (await PullAsync(upstream, [edited])).Updated.Should().HaveCount(1);

        var stale = await PullAsync(upstream, read);

        stale.Updated.Should().BeEmpty();
        (await BolusesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(3.5);
    }

    /// <summary>
    /// A pull that runs once upstream has taken the first send of a record and before Nocturne stamps
    /// it reads the copy as an echo, and the record reads as sent only once it is stamped.
    /// </summary>
    [Fact]
    public async Task APullBetweenAFirstSendAndItsStamp_AppliesNothing()
    {
        var legacyId = MongoObjectId.NewObjectId();
        var held = new FakeNightscoutTreatments("15.0.8");
        var upstream = new Interposed(held);
        Raised? between = null;
        StoredRow? stampBetween = null;
        upstream.OnAccepted = async () =>
        {
            between = await PullAsync(upstream, Held(held));
            stampBetween = (await BolusesAsync(legacyId)).Single();
        };

        await CreateAsync(upstream, Meal(legacyId, UniqueSlot()));

        between.Should().NotBeNull();
        between!.Created.Should().BeEmpty();
        between.Updated.Should().BeEmpty();
        stampBetween!.SentFingerprint.Should().BeNull();
        var stored = (await BolusesAsync(legacyId)).Should().ContainSingle().Subject;
        stored.Amount.Should().Be(2);
        stored.SentFingerprint.Should().Be(FingerprintOf(Held(held).Single()));
    }

    /// <summary>
    /// An edit into a split meal that upstream refuses whole leaves that send begun. Sending the meal
    /// again as it was before replaces it, so a later upstream edit of the whole meal is applied
    /// rather than read as a changed half of the split.
    /// </summary>
    [Fact]
    public async Task AMealSentAgainAsItWasAfterARefusedSplit_TakesUpstreamEditsAgain()
    {
        var slot = UniqueSlot();
        var legacyId = MongoObjectId.NewObjectId();
        var upstream = new FakeNightscoutTreatments("15.0.8");
        await CreateAsync(upstream, Meal(legacyId, slot));
        var first = FingerprintOf(Held(upstream).Single());
        await UpdateAsync(new Refusing(), legacyId, Meal(legacyId, slot, preBolus: 15));
        await UpdateAsync(upstream, legacyId, Meal(legacyId, slot));
        var copy = Held(upstream).Should().ContainSingle().Subject;
        FingerprintOf(copy).Should().Be(first);
        copy["carbs"] = 55;

        var raised = await PullAsync(upstream, [copy]);

        raised.Updated.Should().HaveCount(1);
        (await CarbIntakesAsync(legacyId)).Should().ContainSingle().Which.Amount.Should().Be(55);
    }

    private async Task<StoredRow> BolusRowAsync(Guid id)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var row = await db.Boluses.AsNoTracking().SingleAsync(b => b.Id == id);
        return Row(row.Insulin, row.DataSource, row.WrittenLive, row.WriteBackSentFingerprint);
    }

    /// <summary>
    /// An upstream that refuses a write holding carbs once <see cref="RefuseCarbs"/> is set, runs
    /// <see cref="BeforeWrite"/> once, before the next write reaches it, and runs <see cref="OnAccepted"/>
    /// once, after the next write it takes, before answering it.
    /// </summary>
    private sealed class Interposed(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public bool RefuseCarbs { get; set; }

        public Func<Task>? OnAccepted { get; set; }

        public Func<Task>? BeforeWrite { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get && BeforeWrite is { } before)
            {
                BeforeWrite = null;
                await before();
            }

            if (RefuseCarbs && request.Content is not null
                && JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken)) is { } body
                && (body is JsonArray array ? array.Select(d => d!) : [body]).Any(d => d["carbs"] is not null))
                return new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError) { Content = new StringContent("refused") };

            var response = await base.SendAsync(request, cancellationToken);
            if (request.Method != HttpMethod.Get && response.IsSuccessStatusCode && OnAccepted is { } accepted)
            {
                OnAccepted = null;
                await accepted();
            }

            return response;
        }
    }

    private sealed class Refusing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError) { Content = new StringContent("refused") });
    }
}
