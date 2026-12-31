using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Health;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// A regular activity the Nightscout connector pulls and another uploader sends too, through the real
/// publisher, activity service, state span store and write-back sink.
/// </summary>
[Trait("Category", "Unit")]
public class PulledActivityTests : IDisposable
{
    private const string Source = DataSources.NightscoutConnector;

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly FakeHttpHandler _upstream;
    private string _heldUpstream = "[]";
    private readonly ActivityService _activities;
    private readonly IMetadataPublisher _publisher;
    private readonly PublishSkipTally _skips = new();

    public PulledActivityTests()
    {
        _upstream = new FakeHttpHandler(request => FakeHttpHandler.Json(request.Method == HttpMethod.Get ? _heldUpstream : "[]"));
        _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        _context = _db.CreateContext();
        var contexts = new TestNocturneDbContextFactory(_context);
        var audit = new AuditContext();
        var spans = new StateSpanRepository(
            contexts, Mock.Of<IDuplicateLinker>(), audit, NullLogger<StateSpanRepository>.Instance, held: _skips);

        var keys = new DecomposedActivityKeys(contexts, TimeProvider.System);

        var loader = new Mock<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>();
        loader.Setup(l => l.LoadForTenantAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NightscoutConnectorConfiguration
            {
                Url = "https://nightscout.example.com",
                ApiSecret = "test-secret-12345",
                WriteBackEnabled = true,
                WriteBackBatchSize = 50,
            });
        var decomposer = ActivityDecomposerDoubles.Build(stateSpans: spans, keys: keys);
        _activities = new ActivityService(
            new StateSpanService(spans, NullLogger<StateSpanService>.Instance),
            Mock.Of<ISleepService>(),
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            Mock.Of<ISignalRBroadcastService>(),
            new NightscoutActivityWriteBackSink(
                new HttpClient(_upstream), loader.Object, new NightscoutCircuitBreaker(new FakeTimeProvider()),
                Mock.Of<ITenantAccessor>(), keys, NullLogger<NightscoutActivityWriteBackSink>.Instance),
            decomposer,
            Mock.Of<IHeartRateService>(),
            Mock.Of<IStepCountService>(),
            NullLogger<ActivityService>.Instance);
        _publisher = ConnectorStoreFailures<IMetadataPublisher>.Over(new MetadataPublisher(
            Mock.Of<IProfileWriteService>(),
            Mock.Of<IFoodService>(),
            Mock.Of<IConnectorFoodEntryService>(),
            _activities,
            decomposer,
            Mock.Of<IStateSpanService>(),
            Mock.Of<ISystemEventRepository>(),
            Mock.Of<INoteRepository>(),
            Mock.Of<IBodyWeightService>(),
            Mock.Of<IStepCountService>(),
            Mock.Of<IHeartRateService>(),
            Mock.Of<ISleepService>(),
            Mock.Of<ITenantOwnerResolver>(),
            new SettableTenantAccessor(),
            keys,
            Mock.Of<IProfileActivationRepository>(),
            ProfileActivationTestDeps.Writer(Mock.Of<IProfileActivationRepository>(), TempBasalTestDeps.NoReresolution()),
            Mock.Of<IBasalScheduleRepository>(),
            Mock.Of<ITherapySettingsRepository>(),
            TestAuditHorizon.NeverPurged(),
            audit,
            _skips,
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<MetadataPublisher>.Instance));
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Each sync pulls the newest activity again, changed or not.</summary>
    [Theory]
    [InlineData(30)]
    [InlineData(45)]
    public async Task APullOfAnotherUploadersActivity_IsStoredAndNeverWrittenBack(double pulledMinutes)
    {
        await UploadAsync(30, WriteOrigin.Backfill);

        await PullAsync(pulledMinutes);
        await PullAsync(pulledMinutes);

        _upstream.Requests.Should().BeEmpty();
        var stored = await StoredAsync();
        (Minutes(stored), stored.Source, stored.WrittenLive).Should().Be((pulledMinutes, "xdrip", false));
    }

    /// <summary>
    /// A Nightscout pull restates the site every uploader sent the activity to; another connector sending an
    /// activity under the id the uploader stored it by is a writer the row does not belong to.
    /// </summary>
    [Fact]
    public async Task Another_connectors_activity_under_an_uploaders_id_is_refused_and_counted()
    {
        await UploadAsync(30, WriteOrigin.Backfill);

        await _publisher.PublishActivityAsync(
            [Activity("act-1", 45, DataSources.GlookoConnector)], DataSources.GlookoConnector, WriteOrigin.Live);

        var stored = await StoredAsync();
        (Minutes(stored), stored.Source).Should().Be((30, "xdrip"));
        _skips.HeldByAnotherSource.Should().Be(1);
    }

    /// <summary>
    /// The uploader's restatement reaches the source too, so a copy the source serves next is an edit of it
    /// only when it is neither what was sent nor what the source held before.
    /// </summary>
    [Fact]
    public async Task APulledActivityAnotherUploaderRestates_IsSentOnce_AndItsSourceIsComparedWithThatSend()
    {
        await PullAsync(30);
        _heldUpstream = """[{"_id":"65f0a1b2c3d4e5f601234567","type":"exercise","created_at":"2026-03-01T09:00:00.000Z","duration":30,"identifier":"act-1"}]""";
        await UploadAsync(45, WriteOrigin.Live);
        var restated = await StoredAsync();
        (Minutes(restated), restated.Source).Should().Be((45, Source));
        Writes().Should().ContainSingle().Which.Body.Should().Contain("\"duration\":45").And.Contain("65f0a1b2c3d4e5f601234567");

        (await PullRecentAsync(45)).Should().Be(0, "the source serves what was sent");
        (await PullRecentAsync(30)).Should().Be(0, "a pull may have read the source before the edit reached it");
        Minutes(await StoredAsync()).Should().Be(45);

        (await PullRecentAsync(60)).Should().Be(1, "the source changed the activity after that");
        Minutes(await StoredAsync()).Should().Be(60);
        Writes().Should().ContainSingle();
    }

    /// <summary>The recent path is what a catch-up hands an activity it found outside its window to.</summary>
    [Fact]
    public async Task APulledActivityTheSourceMovedByWeeks_KeepsItsRow_AndTakesItsNewTime()
    {
        await PullAsync(30);
        var before = await StoredAsync();

        var moved = Activity("act-1", 30, Source);
        moved.CreatedAt = "2026-02-08T09:00:00.000Z";
        (await _publisher.PublishRecentActivityAsync([moved], Source, WriteOrigin.Live)).Should().Be(1);

        var after = await StoredAsync();
        after.Id.Should().Be(before.Id);
        after.StartTimestamp.Should().Be(new DateTime(2026, 2, 8, 9, 0, 0, DateTimeKind.Utc));
        Minutes(after).Should().Be(30);
        Writes().Should().BeEmpty();
    }

    /// <summary>
    /// A Nightscout import stores an activity that names no source with none, whoever entered it, which the
    /// connector claims when it sends the activity, so the connector's edits and deletes reach it.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("xdrip")]
    public async Task AnImportedActivityWithNoSource_IsClaimedByThePull_FollowsAnUpstreamEdit_AndGoesWithAnUpstreamDelete(string? enteredBy)
    {
        await _activities.CreateActivitiesAsync([Activity("act-1", 30, source: null, enteredBy)], WriteOrigin.Backfill);
        (await StoredAsync()).Source.Should().BeNull();

        await PullAsync(30);
        (await StoredAsync()).Source.Should().Be(Source);

        (await PullRecentAsync(45)).Should().Be(1);
        Minutes(await StoredAsync()).Should().Be(45);

        var stored = await _publisher.GetStoredActivityIdsAsync(Source, DateTime.MinValue, DateTime.MaxValue);
        (await _publisher.DeleteActivityAsync(Source, new HashSet<string>(stored.Keys))).Should().Be(1);
        _context.ChangeTracker.Clear();
        (await _context.StateSpans.IgnoreQueryFilters().AsNoTracking().SingleAsync(s => s.LegacyId == "act-1"))
            .DeletedAt.Should().NotBeNull();
    }

    /// <summary>
    /// Write-back sent the activity, so Nightscout serves it under the <c>enteredBy</c> a client is served for an
    /// activity no uploader named, which names no one who sent it to Nocturne.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("xdrip")]
    public async Task AnActivityWithNoSourceThatWriteBackSent_TakesAnUpstreamEdit_AndKeepsNoSource(string? enteredBy)
    {
        await _activities.CreateActivitiesAsync([Activity("act-1", 30, source: null, enteredBy)], WriteOrigin.Live);
        Writes().Should().ContainSingle();

        await _publisher.PublishActivityAsync(
            [Activity("act-1", 45, Source, enteredBy: ActivityStateSpanMapper.UnsourcedEnteredBy)], Source, WriteOrigin.Live);

        var stored = await StoredAsync();
        (Minutes(stored), stored.Source).Should().Be((45, null));
    }

    [Fact]
    public async Task AWriteThatOnlyNamesWhoEnteredIt_LeavesTheStoredSource()
    {
        await PullAsync(30);

        await _activities.UpdateActivityAsync("act-1", Activity("act-1", 40, source: null, enteredBy: "xdrip"), WriteOrigin.Live);
        var updated = await StoredAsync();
        await _activities.CreateActivitiesAsync([Activity("act-1", 50, source: null, enteredBy: "xdrip")], WriteOrigin.Live);
        var sentAgain = await StoredAsync();

        (Minutes(updated), updated.Source).Should().Be((40, Source));
        (Minutes(sentAgain), sentAgain.Source).Should().Be((50, Source));
    }

    /// <summary>
    /// An edit or a second send replaces the whole document, as in Nightscout, so a name it leaves out is gone.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWriteWithNoName_RemovesTheStoredName_AndIsServedAsUnsourced(bool update)
    {
        await _activities.CreateActivitiesAsync([Activity("act-1", 30, source: null, enteredBy: "xdrip")], WriteOrigin.Live);
        (await ServedAsync()).EnteredBy.Should().Be("xdrip");

        var unnamed = Activity("act-1", 40, source: null);
        if (update)
            await _activities.UpdateActivityAsync("act-1", unnamed, WriteOrigin.Live);
        else
            await _activities.CreateActivitiesAsync([unnamed], WriteOrigin.Live);

        var served = await ServedAsync();
        (served.Duration, served.EnteredBy, served.DataSource)
            .Should().Be((40, ActivityStateSpanMapper.UnsourcedEnteredBy, null));
    }

    private async Task<Activity> ServedAsync() =>
        (await _activities.GetStoredActivitiesAsync("act-1")).Should().ContainSingle().Subject;

    private List<RecordedRequest> Writes() => [.. _upstream.Requests.Where(r => r.Method != HttpMethod.Get)];

    private static Activity Activity(string id, double minutes, string? source, string? enteredBy = null) => new()
    {
        Id = id,
        Type = "exercise",
        CreatedAt = "2026-03-01T09:00:00.000Z",
        Duration = minutes,
        DataSource = source,
        EnteredBy = enteredBy,
    };

    private Task UploadAsync(double minutes, WriteOrigin origin) =>
        _activities.CreateActivitiesAsync([Activity("act-1", minutes, "xdrip")], origin);

    private Task PullAsync(double minutes) =>
        _publisher.PublishActivityAsync([Activity("act-1", minutes, Source)], Source, WriteOrigin.Live);

    private Task<int?> PullRecentAsync(double minutes) =>
        _publisher.PublishRecentActivityAsync([Activity("act-1", minutes, Source)], Source, WriteOrigin.Live);

    private Task<StateSpanEntity> StoredAsync() => _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "act-1");

    private static double Minutes(StateSpanEntity span) => (span.EndTimestamp!.Value - span.StartTimestamp).TotalMinutes;
}
