using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Caching;
using Nocturne.Connectors.Core.Models;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Nocturne.Infrastructure.Data;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

[Trait("Category", "Unit")]
public class MetadataPublisherTests
{
    private readonly Mock<IProfileWriteService> _mockProfileDataService;
    private readonly Mock<IFoodService> _mockFoodService;
    private readonly Mock<IConnectorFoodEntryService> _mockConnectorFoodEntryService;
    private readonly Mock<IActivityService> _mockActivityService;
    private readonly Mock<IStateSpanService> _mockStateSpanService;
    private readonly Mock<INoteRepository> _mockNoteRepository;
    private readonly Mock<ISystemEventRepository> _mockSystemEventRepository;
    private readonly Mock<ISleepService> _mockSleepService;
    private readonly PublishSkipTally _skips = new();
    private readonly Mock<IRejectedUploadRecorder> _rejected = new();
    private readonly Mock<ITenantOwnerResolver> _mockTenantOwnerResolver;
    private readonly SettableTenantAccessor _tenantAccessor;

    private static readonly Guid TenantId = Guid.NewGuid();
    private const string OwnerSubjectId = "0199aaaa-bbbb-cccc-dddd-eeeeffff0000";

    public MetadataPublisherTests()
    {
        _mockProfileDataService = new Mock<IProfileWriteService>();
        _mockFoodService = new Mock<IFoodService>();
        _mockConnectorFoodEntryService = new Mock<IConnectorFoodEntryService>();
        _mockActivityService = new Mock<IActivityService>();
        _mockStateSpanService = new Mock<IStateSpanService>();
        _mockNoteRepository = new Mock<INoteRepository>();
        _mockSystemEventRepository = new Mock<ISystemEventRepository>();
        _mockSleepService = new Mock<ISleepService>();

        _mockProfileDataService
            .Setup(s => s.ReplaceProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<RemoteControlStamp>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _mockFoodService
            .Setup(s => s.CreateFoodAsync(It.IsAny<IEnumerable<Food>>(), It.IsAny<FoodWriteMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _mockActivityService
            .Setup(s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _tenantAccessor = SettableTenantAccessor.Resolved(TenantId);

        _mockTenantOwnerResolver = new Mock<ITenantOwnerResolver>();
        _mockTenantOwnerResolver
            .Setup(r => r.GetOwnerSubjectIdAsync(TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(OwnerSubjectId);
    }

    private MetadataPublisher CreatePublisher(
        IBodyWeightService? bodyWeights = null, IStepCountService? stepCounts = null, IHeartRateService? heartRates = null,
        ITherapySettingsRepository? therapySettings = null)
    {
        var contexts = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase($"metadata-publisher-{Guid.NewGuid():N}").Options).AsFactory();
        return new MetadataPublisher(
            _mockProfileDataService.Object,
            _mockFoodService.Object,
            _mockConnectorFoodEntryService.Object,
            _mockActivityService.Object,
            ActivityDecomposerDoubles.Build(),
            _mockStateSpanService.Object,
            _mockSystemEventRepository.Object,
            _mockNoteRepository.Object,
            bodyWeights ?? Mock.Of<IBodyWeightService>(),
            stepCounts ?? Mock.Of<IStepCountService>(),
            heartRates ?? Mock.Of<IHeartRateService>(),
            _mockSleepService.Object,
            _mockTenantOwnerResolver.Object,
            _tenantAccessor,
            new DecomposedActivityKeys(contexts, TimeProvider.System),
            Mock.Of<IProfileActivationRepository>(),
            ProfileActivationTestDeps.Writer(Mock.Of<IProfileActivationRepository>(), TempBasalTestDeps.NoReresolution()),
            Mock.Of<IBasalScheduleRepository>(),
            therapySettings ?? Mock.Of<ITherapySettingsRepository>(),
            TestAuditHorizon.NeverPurged(),
            new AuditContext(),
            _skips,
            Mock.Of<IDocumentProcessingService>(), NullLogger<MetadataPublisher>.Instance, _rejected.Object
        );
    }

    [Theory]
    [InlineData("gluroo-connector", true)]
    [InlineData("another-connector", false)]
    public async Task HoldsProfileAsync_AsksForAProfileOfThatSource(string source, bool holds)
    {
        var therapySettings = new Mock<ITherapySettingsRepository>();
        therapySettings
            .Setup(t => t.GetAsync(null, null, null, It.IsAny<string?>(), It.IsAny<int>(), 0, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? _, DateTime? _, string? _, string? asked, int _, int _, bool _, CancellationToken _) =>
                asked is null or "gluroo-connector" ? [new TherapySettings()] : []);

        (await CreatePublisher(therapySettings: therapySettings.Object).HoldsProfileAsync(source)).Should().Be(holds);
    }

    [Fact]
    public async Task PublishConnectorFoodEntriesAsync_AttributesEntriesToTheTenantOwner()
    {
        // Notifications are keyed by subject id and the UI lists them for the signed-in subject, so
        // a connector filing them under anything else raises suggestions nobody can see.
        await CreatePublisher().PublishConnectorFoodEntriesAsync(
            [new ConnectorFoodEntryImport()], "myfitnesspal-connector", WriteOrigin.Live);

        _mockConnectorFoodEntryService.Verify(
            s => s.ImportAsync(
                OwnerSubjectId,
                It.IsAny<IEnumerable<ConnectorFoodEntryImport>>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ReconcileConnectorFoodEntriesAsync_AttributesWithdrawalsToTheTenantOwner()
    {
        await CreatePublisher().ReconcileConnectorFoodEntriesAsync(
            ["entry-1"], DateTimeOffset.UtcNow.AddDays(-7), DateTimeOffset.UtcNow,
            "myfitnesspal-connector", WriteOrigin.Live);

        _mockConnectorFoodEntryService.Verify(
            s => s.MarkMissingAsDeletedAsync(
                OwnerSubjectId,
                "myfitnesspal-connector",
                It.IsAny<DateTimeOffset>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task FindMissingConnectorFoodEntriesAsync_AStoreFailure_IsNullAndNotAnEmptyAnswer()
    {
        _mockConnectorFoodEntryService
            .Setup(s => s.FindMissingAsync(
                It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(),
                It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(Mock.Of<System.Data.Common.DbException>());

        (await CreatePublisher().FindMissingConnectorFoodEntriesAsync(
            [], DateTimeOffset.UtcNow.AddDays(-7), DateTimeOffset.UtcNow, "myfitnesspal-connector")).Should().BeNull();
    }

    [Fact]
    public async Task PublishConnectorFoodEntriesAsync_StillImportsWhenTheTenantHasNoOwner()
    {
        _mockTenantOwnerResolver
            .Setup(r => r.GetOwnerSubjectIdAsync(TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        await CreatePublisher().PublishConnectorFoodEntriesAsync(
            [new ConnectorFoodEntryImport()], "myfitnesspal-connector", WriteOrigin.Live);

        // The data still lands; only the suggestions it would have raised are skipped.
        _mockConnectorFoodEntryService.Verify(
            s => s.ImportAsync(
                null,
                It.IsAny<IEnumerable<ConnectorFoodEntryImport>>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task PublishProfilesAsync_DelegatesToProfileDataService()
    {
        var profiles = new List<Profile> { new() };

        var publisher = CreatePublisher();
        var result = await publisher.PublishProfilesAsync(profiles, "test-source", WriteOrigin.Live);

        result.Should().BeTrue();
        _mockProfileDataService.Verify(
            s => s.ReplaceProfilesAsync(It.IsAny<IEnumerable<Profile>>(), RemoteControlStamp.DocumentTime, It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Fact]
    public async Task PublishProfilesAsync_OfAFirstFullSync_LeavesTheRemoteControlFieldsUnstamped()
    {
        var publisher = CreatePublisher();
        (await publisher.PublishProfilesAsync([new Profile()], "test-source", WriteOrigin.Backfill)).Should().BeTrue();

        _mockProfileDataService.Verify(
            s => s.ReplaceProfilesAsync(It.IsAny<IEnumerable<Profile>>(), RemoteControlStamp.None, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task PublishFoodAsync_DelegatesToFoodService()
    {
        var foods = new List<Food> { new() };

        var publisher = CreatePublisher();
        var result = await publisher.PublishFoodAsync(foods, "test-source", WriteOrigin.Live);

        result.Should().BeTrue();
        _mockFoodService.Verify(
            s => s.CreateFoodAsync(It.IsAny<IEnumerable<Food>>(), FoodWriteMode.Native, It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Fact]
    public async Task PublishConnectorFoodEntriesAsync_DelegatesToConnectorFoodEntryService()
    {
        var entries = new List<ConnectorFoodEntryImport> { new() };
        _mockConnectorFoodEntryService
            .Setup(s => s.ImportAsync(OwnerSubjectId, It.IsAny<IEnumerable<ConnectorFoodEntryImport>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ConnectorFoodEntry> { new() });

        var publisher = CreatePublisher();
        var result = await publisher.PublishConnectorFoodEntriesAsync(entries, "test-source", WriteOrigin.Live);

        result.Should().NotBeNull();
        result.Should().HaveCount(1);
        _mockConnectorFoodEntryService.Verify(
            s => s.ImportAsync(OwnerSubjectId, It.IsAny<IEnumerable<ConnectorFoodEntryImport>>(), It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Theory]
    [InlineData(WriteOrigin.Backfill)]
    [InlineData(WriteOrigin.Live)]
    public async Task PublishActivityAsync_WritesWithTheOriginItIsGiven(WriteOrigin origin)
    {
        var activities = new List<Activity> { new() };

        var publisher = CreatePublisher();
        var result = await publisher.PublishActivityAsync(activities, "test-source", origin);

        result.Should().BeTrue();
        _mockActivityService.Verify(
            s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), origin, It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Fact]
    public async Task PublishStateSpansAsync_UpsertEachSpanIndividually()
    {
        var spans = new List<StateSpan> { new(), new(), new() };
        var publisher = CreatePublisher();

        var result = await publisher.PublishStateSpansAsync(spans, "test-source", WriteOrigin.Live);

        result.Should().BeTrue();
        _mockStateSpanService.Verify(
            s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3)
        );
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task PublishStateSpansAsync_WritesEachSpanWithTheOriginOfThePublish(WriteOrigin origin)
    {
        var publisher = CreatePublisher();

        await publisher.PublishStateSpansAsync([new StateSpan()], "test-source", origin);

        _mockStateSpanService.Verify(
            s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), origin, It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Fact]
    public async Task PublishStateSpansAsync_WritesTheRestOfTheSpans_WhenOneWouldBeADataExclusionWithNoEnd()
    {
        var open = new StateSpan { OriginalId = "open", Category = StateSpanCategory.DataExclusion };
        var next = new StateSpan { OriginalId = "next" };
        _mockStateSpanService
            .Setup(s => s.UpsertStateSpanAsync(open, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DataExclusionWithoutEndException());
        var publisher = CreatePublisher();

        var result = await publisher.PublishStateSpansAsync([open, next], "test-source", WriteOrigin.Live);

        result.Should().BeTrue("a failed publish would hold the resume point at a span that is never stored");
        _mockStateSpanService.Verify(
            s => s.UpsertStateSpanAsync(next, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PublishStateSpansAsync_WritesTheRestOfTheSpans_WhenARowOfAnotherSourceHoldsOne()
    {
        var held = new StateSpan { OriginalId = "held" };
        _mockStateSpanService
            .Setup(s => s.UpsertStateSpanAsync(held, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RecreationBlockedException(nameof(StateSpan), RecreationBlockedException.LegacyIdIdentity("held")));
        var publisher = CreatePublisher();

        var result = await publisher.PublishStateSpansAsync([held, new StateSpan()], "test-source", WriteOrigin.Live);

        result.Should().BeTrue();
        _mockStateSpanService.Verify(
            s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task PublishStateSpansAsync_ReturnsFalse_OnAStoreFailure(Exception failure)
    {
        _mockStateSpanService
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var publisher = CreatePublisher();

        var result = await publisher.PublishStateSpansAsync(new List<StateSpan> { new() }, "test-source", WriteOrigin.Live);

        result.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.Defects), MemberType = typeof(StoreFailureTests))]
    public async Task PublishStateSpansAsync_Propagates_ADefect(Exception defect)
    {
        _mockStateSpanService
            .Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);
        var publisher = CreatePublisher();

        var act = () => publisher.PublishStateSpansAsync(new List<StateSpan> { new() }, "test-source", WriteOrigin.Live);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task PublishSleepSessionsAsync_UpsertsEachSession_ThroughTheSleepService()
    {
        var sessions = new List<SleepSession>
        {
            new() { OriginalId = "a" },
            new() { OriginalId = "b" },
        };

        var result = await CreatePublisher().PublishSleepSessionsAsync(sessions, "test-source");

        result.Should().BeTrue();
        _mockSleepService.Verify(s => s.UpsertSessionAsync(sessions[0], It.IsAny<CancellationToken>()), Times.Once);
        _mockSleepService.Verify(s => s.UpsertSessionAsync(sessions[1], It.IsAny<CancellationToken>()), Times.Once);
        sessions.Should().OnlyContain(s => s.DataSource == "test-source", "a delete of the connector's data finds them by it");
    }

    [Fact]
    public async Task PublishSleepSessionsAsync_WithNoSessions_WritesNothing()
    {
        var result = await CreatePublisher().PublishSleepSessionsAsync([], "test-source");

        result.Should().BeTrue();
        _mockSleepService.Verify(
            s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PublishSleepSessionsAsync_WhenTheUserDeletedASession_LeavesItOutAndWritesTheRest()
    {
        var deleted = new SleepSession { OriginalId = "deleted" };
        var kept = new SleepSession { OriginalId = "kept" };
        _mockSleepService
            .Setup(s => s.UpsertSessionAsync(deleted, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RecreationBlockedException("sleep session", "original id 'deleted'"));

        var result = await CreatePublisher().PublishSleepSessionsAsync([deleted, kept], "test-source");

        result.Should().BeTrue();
        _mockSleepService.Verify(s => s.UpsertSessionAsync(kept, It.IsAny<CancellationToken>()), Times.Once);
        _skips.SkippedDeleted.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task PublishSleepSessionsAsync_ReturnsFalse_OnAStoreFailure(Exception failure)
    {
        _mockSleepService
            .Setup(s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var result = await CreatePublisher().PublishSleepSessionsAsync([new SleepSession()], "test-source");

        result.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.Defects), MemberType = typeof(StoreFailureTests))]
    public async Task PublishSleepSessionsAsync_Propagates_ADefect(Exception defect)
    {
        _mockSleepService
            .Setup(s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);
        var publisher = CreatePublisher();

        var act = () => publisher.PublishSleepSessionsAsync([new SleepSession()], "test-source");

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
    }

    [Theory]
    [InlineData(WriteOrigin.Backfill)]
    [InlineData(WriteOrigin.Live)]
    public async Task PublishHeartRatesAsync_WritesWithTheOriginItIsGiven(WriteOrigin origin)
    {
        var service = new Mock<IHeartRateService>();
        var heartRates = new List<HeartRate> { new() { Bpm = 60 } };

        (await CreatePublisher(heartRates: service.Object).PublishHeartRatesAsync(heartRates, "test-source", origin)).Should().BeTrue();

        service.Verify(
            s => s.CreateHeartRatesAsync(It.IsAny<IEnumerable<HeartRate>>(), origin, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(WriteOrigin.Backfill)]
    [InlineData(WriteOrigin.Live)]
    public async Task PublishStepCountsAsync_WritesWithTheOriginItIsGiven(WriteOrigin origin)
    {
        var service = new Mock<IStepCountService>();
        var stepCounts = new List<StepCount> { new() { Metric = 100 } };

        (await CreatePublisher(stepCounts: service.Object).PublishStepCountsAsync(stepCounts, "test-source", origin)).Should().BeTrue();

        service.Verify(
            s => s.CreateStepCountsAsync(It.IsAny<IEnumerable<StepCount>>(), origin, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(WriteOrigin.Backfill)]
    [InlineData(WriteOrigin.Live)]
    public async Task PublishBodyWeightsAsync_WritesWithTheOriginItIsGiven(WriteOrigin origin)
    {
        var service = new Mock<IBodyWeightService>();
        var bodyWeights = new List<BodyWeight> { new() { WeightKg = 70m } };

        (await CreatePublisher(bodyWeights: service.Object).PublishBodyWeightsAsync(bodyWeights, "test-source", origin)).Should().BeTrue();

        service.Verify(
            s => s.CreateBodyWeightsAsync(It.IsAny<IEnumerable<BodyWeight>>(), origin, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task A_record_the_service_refuses_is_counted_and_the_publish_succeeds()
    {
        var food = new Food { Name = "Rice" };
        _mockFoodService
            .Setup(s => s.CreateFoodAsync(It.IsAny<IEnumerable<Food>>(), It.IsAny<FoodWriteMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWrite<Food>([], 0) { Rejected = [new BulkWriteRejection<Food>(0, food, "too long")] });

        (await CreatePublisher().PublishFoodAsync([food], "connector", WriteOrigin.Live)).Should().BeTrue();

        _skips.Refused.Should().Be(1);
    }

    [Fact]
    public async Task A_system_event_whose_id_is_longer_than_its_column_is_left_out_alone()
    {
        SystemEvent Event(string id) => new() { OriginalId = id, Code = "c" };

        (await CreatePublisher().PublishSystemEventsAsync(
            [Event(new string('i', 256)), Event(new string('j', 255))], "connector", WriteOrigin.Live)).Should().BeTrue();

        _mockSystemEventRepository.Verify(r => r.BulkUpsertAsync(
            It.Is<IEnumerable<SystemEvent>>(e => e.Single().OriginalId == new string('j', 255)), It.IsAny<CancellationToken>()));
        _rejected.Verify(r => r.RecordAsync(
            It.Is<IReadOnlyList<RefusedUpload>>(u => u.Single().RecordType == "system event"), It.IsAny<CancellationToken>()));
    }

    [Theory]
    [InlineData("entry")]
    [InlineData("food")]
    [InlineData("named food")]
    public async Task A_connector_meal_whose_id_is_longer_than_its_column_is_refused_alone_and_kept(string id)
    {
        var tooLong = new string('i', 256);
        var refused = new ConnectorFoodEntryImport { ConnectorSource = "c", ExternalEntryId = id == "entry" ? tooLong : "bad" };
        if (id == "food")
            refused.Food = new ConnectorFoodImport { ExternalId = tooLong };
        else if (id == "named food")
            refused.ExternalFoodId = tooLong;
        var good = new ConnectorFoodEntryImport { ConnectorSource = "c", ExternalEntryId = new string('g', 255) };

        await CreatePublisher().PublishConnectorFoodEntriesAsync([refused, good], "c", WriteOrigin.Live);

        _mockConnectorFoodEntryService.Verify(s => s.ImportAsync(
            OwnerSubjectId, It.Is<IEnumerable<ConnectorFoodEntryImport>>(e => e.Single() == good), It.IsAny<CancellationToken>()));
        _rejected.Verify(r => r.RecordAsync(
            It.Is<IReadOnlyList<RefusedUpload>>(u => u.Single().RecordType == "food entry" && u.Single().Origin == "c"), It.IsAny<CancellationToken>()));
        _skips.Refused.Should().Be(1);
    }

    [Fact]
    public async Task WithdrawStateSpansAsync_WithdrawsOnlyTheSpansTheSourceStored()
    {
        HashSet<string> ids = ["a", "b"];
        _mockStateSpanService
            .Setup(s => s.GetStateSpansKeyedAsync(ids, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StateSpan { Id = "row-a", Source = "glooko-connector", Category = StateSpanCategory.DataExclusion }, new StateSpan { Id = "row-b", Source = "other" }]);
        _mockStateSpanService
            .Setup(s => s.WithdrawStateSpanAsync(It.IsAny<string>(), It.IsAny<StateSpanCategory>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StateSpan()]);

        (await CreatePublisher().WithdrawStateSpansAsync("glooko-connector", StateSpanCategory.PumpMode, ids)).Should().Be(1);

        _mockStateSpanService.Verify(
            s => s.WithdrawStateSpanAsync("row-a", StateSpanCategory.PumpMode, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        _mockStateSpanService.Verify(
            s => s.WithdrawStateSpanAsync("row-b", It.IsAny<StateSpanCategory>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
