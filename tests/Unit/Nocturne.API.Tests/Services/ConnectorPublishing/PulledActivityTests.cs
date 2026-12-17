using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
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
    private readonly FakeHttpHandler _upstream = new(_ => new HttpResponseMessage(HttpStatusCode.OK));
    private readonly ActivityService _activities;
    private readonly MetadataPublisher _publisher;

    public PulledActivityTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        _context = _db.CreateContext();
        var contexts = new TestNocturneDbContextFactory(_context);
        var audit = new TestAuditActor();
        var spans = new StateSpanRepository(contexts, Mock.Of<IDuplicateLinker>(), audit, NullLogger<StateSpanRepository>.Instance);

        var loader = new Mock<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>();
        loader.Setup(l => l.LoadForTenantAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NightscoutConnectorConfiguration
            {
                Url = "https://nightscout.example.com",
                ApiSecret = "test-secret-12345",
                WriteBackEnabled = true,
                WriteBackBatchSize = 50,
            });
        _activities = new ActivityService(
            new StateSpanService(spans, NullLogger<StateSpanService>.Instance),
            Mock.Of<ISleepService>(),
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            Mock.Of<ISignalRBroadcastService>(),
            new NightscoutActivityWriteBackSink(
                new HttpClient(_upstream), loader.Object, new NightscoutCircuitBreaker(new FakeTimeProvider()),
                Mock.Of<ITenantAccessor>(), NullLogger<NightscoutActivityWriteBackSink>.Instance),
            new ActivityDecomposer(
                Mock.Of<IActivityRecordRepository>(), spans, Mock.Of<ISleepService>(), TimeProvider.System,
                NullLogger<ActivityDecomposer>.Instance),
            Mock.Of<IHeartRateService>(),
            Mock.Of<IStepCountService>(),
            NullLogger<ActivityService>.Instance);
        _publisher = new MetadataPublisher(
            Mock.Of<IProfileWriteService>(),
            Mock.Of<IFoodService>(),
            Mock.Of<IConnectorFoodEntryService>(),
            _activities,
            Mock.Of<IStateSpanService>(),
            Mock.Of<ISystemEventRepository>(),
            Mock.Of<INoteRepository>(),
            Mock.Of<IBodyWeightService>(),
            Mock.Of<IStepCountService>(),
            Mock.Of<IHeartRateService>(),
            Mock.Of<ISleepService>(),
            Mock.Of<ITenantOwnerResolver>(),
            new SettableTenantAccessor(),
            new DecomposedActivityKeys(contexts),
            Mock.Of<IProfileActivationRepository>(),
            new ProfileActivationWriter(Mock.Of<IProfileActivationRepository>(), TempBasalTestDeps.NoReresolution()),
            audit,
            new PublishSkipTally(),
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<MetadataPublisher>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>An unchanged activity is announced too, and each sync pulls the newest one again.</summary>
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

    [Fact]
    public async Task AnUploadBesideAPulledActivity_IsTheOnlyOneWrittenBack()
    {
        await UploadAsync(30, WriteOrigin.Backfill);
        var pulled = Activity("act-1", 30, Source);
        var uploaded = Activity("act-2", 30, "xdrip");

        var announced = await _activities.CreateActivitiesAsync([pulled, uploaded], WriteOrigin.Live);

        announced.Select(a => (a.Id, a.DataSource, a.PulledFromNightscout)).Should().Equal(
            ("act-1", "xdrip", true), ("act-2", "xdrip", false));
        _upstream.Requests.Should().ContainSingle().Which.Body.Should().Contain("act-2").And.NotContain("act-1");
    }

    /// <summary>
    /// The uploader's restatement reaches the source too, so the copy the source serves next is the activity
    /// as it stands rather than an edit of it.
    /// </summary>
    [Fact]
    public async Task AnActivityAnotherUploaderRestates_IsTheBaselineItsSourceIsComparedWithNext()
    {
        await PullAsync(30);
        await UploadAsync(45, WriteOrigin.Live);
        var restated = await StoredAsync();
        (Minutes(restated), restated.Source, restated.UpstreamFingerprint).Should().Be((45, Source, null));

        (await PullRecentAsync(46)).Should().Be(0, "the source's copy is taken as the baseline");
        Minutes(await StoredAsync()).Should().Be(45);

        (await PullRecentAsync(60)).Should().Be(1, "the source changed the activity after that");
        Minutes(await StoredAsync()).Should().Be(60);
    }

    private static Activity Activity(string id, double minutes, string source) => new()
    {
        Id = id,
        Type = "exercise",
        CreatedAt = "2026-03-01T09:00:00.000Z",
        Duration = minutes,
        DataSource = source,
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
