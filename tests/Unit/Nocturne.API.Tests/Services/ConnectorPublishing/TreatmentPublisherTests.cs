using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.V4;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

[Trait("Category", "Unit")]
public class TreatmentPublisherTests
{
    private readonly Mock<ITreatmentService> _mockTreatmentService;
    private readonly Mock<IBolusRepository> _mockBolusRepository;
    private readonly Mock<ICarbIntakeRepository> _mockCarbIntakeRepository;
    private readonly Mock<IBGCheckRepository> _mockBGCheckRepository;
    private readonly Mock<IBolusCalculationRepository> _mockBolusCalculationRepository;
    private readonly Mock<ITempBasalRepository> _mockTempBasalRepository;
    private readonly Mock<IBasalInjectionRepository> _mockBasalInjectionRepository;
    private readonly Mock<INoteRepository> _mockNoteRepository;
    private readonly Mock<IDeviceEventRepository> _mockDeviceEventRepository;
    private readonly Mock<IPatientInsulinRepository> _mockPatientInsulinRepository;
    private readonly Mock<IBasalRateResolver> _mockBasalRateResolver;
    private readonly TreatmentPublisher _publisher;

    public TreatmentPublisherTests()
    {
        _mockTreatmentService = new Mock<ITreatmentService>().RunsConnectorWrites();
        _mockTreatmentService
            .Setup(s => s.ResolveStoredIdentitiesAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Treatment>());
        _mockBolusRepository = new Mock<IBolusRepository>();
        _mockCarbIntakeRepository = new Mock<ICarbIntakeRepository>();
        _mockBGCheckRepository = new Mock<IBGCheckRepository>();
        _mockBolusCalculationRepository = new Mock<IBolusCalculationRepository>();
        _mockTempBasalRepository = new Mock<ITempBasalRepository>();
        _mockTempBasalRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<TempBasal>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _mockBasalInjectionRepository = new Mock<IBasalInjectionRepository>();
        _mockNoteRepository = new Mock<INoteRepository>();
        _mockDeviceEventRepository = new Mock<IDeviceEventRepository>();
        _mockPatientInsulinRepository = new Mock<IPatientInsulinRepository>();
        _mockBasalRateResolver = new Mock<IBasalRateResolver>();

        // Default: resolver returns a constant 1.0 U/hr. Individual tests override as needed.
        _mockBasalRateResolver
            .Setup(r => r.BuildResolverAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Func<long, double?>)(_ => 1.0));

        _publisher = CreatePublisher(new AuditContext());
    }

    private TreatmentPublisher CreatePublisher(
        IAuditContext auditContext, TreatmentTelling? telling = null, MutationAuditHorizon? auditHorizon = null)
    {
        return new TreatmentPublisher(
            _mockTreatmentService.Object,
            TestLegacyRepositories.Of(
                boluses: _mockBolusRepository.Object,
                carbIntakes: _mockCarbIntakeRepository.Object,
                bgChecks: _mockBGCheckRepository.Object,
                bolusCalculations: _mockBolusCalculationRepository.Object,
                tempBasals: _mockTempBasalRepository.Object,
                notes: _mockNoteRepository.Object,
                deviceEvents: _mockDeviceEventRepository.Object),
            _mockBasalInjectionRepository.Object,
            _mockPatientInsulinRepository.Object,
            _mockBasalRateResolver.Object, new ScheduleConvention(),
            Mock.Of<IPatientDeviceStamper>(),
            auditHorizon ?? TestAuditHorizon.NeverPurged(),
            auditContext,
            new PublishSkipTally(),
            new SettableTenantAccessor(),
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<TreatmentPublisher>.Instance,
            telling: telling);
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task PublishTreatmentsAsync_StoresThemAsASync(WriteOrigin origin)
    {
        var telling = new TreatmentTelling();
        var ofASync = false;
        _mockTreatmentService
            .Setup(s => s.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), origin, It.IsAny<CancellationToken>()))
            .Callback(() => ofASync = telling.IsOfASync)
            .ReturnsAsync(new BulkWrite<Treatment>([], 0));

        await CreatePublisher(new AuditContext(), telling).PublishTreatmentsAsync([new Treatment { Id = "a" }], "nightscout-connector", origin);

        ofASync.Should().BeTrue();
        telling.IsOfASync.Should().BeFalse();
    }

    [Fact]
    public async Task PublishBolusesAsync_StoresThemAsASync()
    {
        var telling = new TreatmentTelling();
        var ofASync = false;
        _mockBolusRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<Bolus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(() => ofASync = telling.IsOfASync)
            .ReturnsAsync(new BulkWrite<Bolus>([], 0));

        await CreatePublisher(new AuditContext(), telling)
            .PublishBolusesAsync([new Bolus { Timestamp = DateTime.UtcNow, Insulin = 1 }], "glooko-connector", WriteOrigin.Backfill);

        ofASync.Should().BeTrue();
        telling.IsOfASync.Should().BeFalse();
    }

    [Fact]
    public async Task PublishTreatmentsAsync_DelegatesToTreatmentService()
    {
        var treatments = new List<Treatment> { new() { Id = "1" } };
        _mockTreatmentService
            .Setup(s => s.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. treatments]);

        var result = await _publisher.PublishTreatmentsAsync(treatments, "test-source", WriteOrigin.Live);

        result.Should().BeTrue();
        _mockTreatmentService.Verify(
            s => s.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    /// <summary>
    /// A connector's copy of another server's temp basal keeps no uploaded duration, so it serves whole
    /// on every read path, as every duration Nocturne writes does.
    /// </summary>
    [Fact]
    public async Task PublishTreatmentsAsync_StoresAFractionalDurationAsNocturnesOwn()
    {
        var copied = System.Text.Json.JsonSerializer.Deserialize<Treatment>(
            """{"eventType":"Temp Basal","duration":29.999999966,"created_at":"2026-01-15T08:30:00.000Z"}""")!;
        List<Treatment> written = [];
        _mockTreatmentService
            .Setup(s => s.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Treatment>, WriteOrigin, CancellationToken>((sent, _, _) => written = [.. sent])
            .ReturnsAsync([]);

        await _publisher.PublishTreatmentsAsync([copied], "nightscout-connector", WriteOrigin.Live);

        var stored = written.Should().ContainSingle().Subject;
        StateSpanMetadataExtensions.UploadedDurationOf(stored).Should().BeNull();
        stored.DurationOnWire.Should().Be(30);
    }

    [Fact]
    public async Task PublishRecentTreatmentsAsync_ComparesDurationsAsNocturnesOwn()
    {
        var copied = System.Text.Json.JsonSerializer.Deserialize<Treatment>(
            """{"eventType":"Temporary Target","duration":29.999999966,"created_at":"2026-01-15T08:30:00.000Z"}""")!;
        _mockTreatmentService
            .Setup(s => s.SelectForRepublishAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TreatmentRepublish([], []));

        await _publisher.PublishRecentTreatmentsAsync([copied], "nightscout-connector", WriteOrigin.Live);

        StateSpanMetadataExtensions.UploadedDurationOf(copied).Should().BeNull();
    }

    /// <summary>
    /// A connector's initial sync is a backfill, which the treatment service writes without
    /// announcing; see <c>TreatmentServiceTests.CreateTreatmentsAsync_AsABackfill_WritesWithThatOriginAndAnnouncesNothing</c>.
    /// </summary>
    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task PublishTreatmentsAsync_WritesUnderItsOrigin(WriteOrigin origin)
    {
        _mockTreatmentService
            .Setup(s => s.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        await _publisher.PublishTreatmentsAsync([new Treatment { Id = "1" }], "test-source", origin);

        _mockTreatmentService.Verify(
            s => s.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), origin, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// The fingerprint scope and the write are keyed by the id each treatment is stored under, which
    /// is resolved first, and a write-back echo is not handed on: the write is only told it was left out.
    /// </summary>
    [Fact]
    public async Task PublishTreatmentsAsync_ResolvesStoredIdentitiesFirst_AndDropsEchoes()
    {
        var echo = new Treatment { Id = "66f0a1b2c3d4e0f6a7b8c9d0", UpstreamIdentifier = "loop-1", DataSource = "nightscout-connector" };
        var moved = new Treatment { Id = "66f0a1b2c3d4e0f6a7b8c9d1", UpstreamIdentifier = "aaps-2", DataSource = "nightscout-connector" };
        var calls = new List<string>();
        _mockTreatmentService
            .Setup(d => d.ResolveStoredIdentitiesAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                calls.Add("resolve");
                echo.Id = echo.UpstreamIdentifier;
                moved.Id = moved.UpstreamIdentifier;
            })
            .ReturnsAsync(new HashSet<Treatment>([echo], ReferenceEqualityComparer.Instance));
        _mockTreatmentService
            .Setup(d => d.RekeyClientIdRecordsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("rekey"))
            .ReturnsAsync(0);
        List<Treatment>? written = null;
        IReadOnlyList<Treatment> named = [];
        _mockTreatmentService
            .Setup(s => s.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<Treatment> t, WriteOrigin _, CancellationToken _) =>
            {
                written = [.. t];
                named = LeftOutTreatments.Echoes;
            })
            .ReturnsAsync((IEnumerable<Treatment> t, WriteOrigin _, CancellationToken _) => new BulkWrite<Treatment>(t.ToList(), 0));

        var result = await _publisher.PublishTreatmentsAsync([echo, moved], "nightscout-connector", WriteOrigin.Live);

        result.Should().BeTrue();
        named.Should().Equal(echo);
        calls.Should().Equal("resolve", "rekey");
        written.Should().ContainSingle().Which.Id.Should().Be("aaps-2");
    }

    [Fact]
    public async Task PublishTreatmentsAsync_ReturnsFalse_WhenTheSourceDoesNotAnswerForAMealsCarbs()
    {
        _mockTreatmentService
            .Setup(s => s.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RecordUnansweredException(new HttpRequestException("bad gateway"), sourceResponded: false));

        var result = await _publisher.PublishTreatmentsAsync([new Treatment { Id = "1" }], "test-source", WriteOrigin.Live);

        result.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task PublishTreatmentsAsync_ReturnsFalse_OnAStoreFailure(Exception failure)
    {
        _mockTreatmentService
            .Setup(s => s.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var result = await _publisher.PublishTreatmentsAsync(new List<Treatment>(), "test-source", WriteOrigin.Live);

        result.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.Defects), MemberType = typeof(StoreFailureTests))]
    public async Task PublishTreatmentsAsync_Propagates_ADefect(Exception defect)
    {
        _mockTreatmentService
            .Setup(s => s.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var act = () => _publisher.PublishTreatmentsAsync(new List<Treatment>(), "test-source", WriteOrigin.Live);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task PublishRecentTreatmentsAsync_ReportsAFailure_WhenTheSelectionHitsAStoreFailure(Exception failure)
    {
        _mockTreatmentService
            .Setup(d => d.SelectForRepublishAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var written = await _publisher.PublishRecentTreatmentsAsync(
            [new Treatment { Id = "t-1" }], "nightscout-connector", WriteOrigin.Live);

        written.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.Defects), MemberType = typeof(StoreFailureTests))]
    public async Task PublishRecentTreatmentsAsync_Propagates_ADefectInTheSelection(Exception defect)
    {
        _mockTreatmentService
            .Setup(d => d.SelectForRepublishAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var act = () => _publisher.PublishRecentTreatmentsAsync(
            [new Treatment { Id = "t-1" }], "nightscout-connector", WriteOrigin.Live);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task PublishRecentTreatmentsAsync_ReportsAFailure_WhenTheSpanWriteHitsAStoreFailure(Exception failure)
    {
        var shortened = new Treatment { Id = "ov-1", EventType = "Temporary Override", Duration = 30 };
        _mockTreatmentService
            .Setup(d => d.SelectForRepublishAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TreatmentRepublish([], [shortened]));
        _mockTreatmentService
            .Setup(s => s.RepublishSpansAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var written = await _publisher.PublishRecentTreatmentsAsync([shortened], "nightscout-connector", WriteOrigin.Live);

        written.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.Defects), MemberType = typeof(StoreFailureTests))]
    public async Task PublishRecentTreatmentsAsync_Propagates_ADefectInTheSpanWrite(Exception defect)
    {
        var shortened = new Treatment { Id = "ov-1", EventType = "Temporary Override", Duration = 30 };
        _mockTreatmentService
            .Setup(d => d.SelectForRepublishAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TreatmentRepublish([], [shortened]));
        _mockTreatmentService
            .Setup(s => s.RepublishSpansAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var act = () => _publisher.PublishRecentTreatmentsAsync([shortened], "nightscout-connector", WriteOrigin.Live);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task GetLatestTreatmentTimestampAsync_ReturnsMaxAcrossAllTreatmentTypes()
    {
        var older = new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc);
        var newest = new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        _mockBolusRepository
            .Setup(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(older);
        _mockCarbIntakeRepository
            .Setup(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(newest);
        // The remaining treatment repos return null (no data of that type) by default.

        var result = await _publisher.GetLatestTreatmentTimestampAsync("connector-a", DateTime.MaxValue);

        result.Should().Be(newest);
    }

    [Fact]
    public async Task GetLatestTreatmentTimestampAsync_IsSourceScoped_AcrossEveryTreatmentType()
    {
        // Regression: the resume watermark must be scoped to the requesting source. A tenant-global
        // latest (the previous behaviour) mis-classifies a newly enabled connector's first sync as
        // incremental and silently skips its backfill. Every decomposed treatment type must be
        // queried for THIS source, and the legacy global treatment-store query must no longer run.
        await _publisher.GetLatestTreatmentTimestampAsync("connector-a", DateTime.MaxValue);

        _mockBolusRepository.Verify(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockCarbIntakeRepository.Verify(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockBGCheckRepository.Verify(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockBolusCalculationRepository.Verify(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockTempBasalRepository.Verify(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockBasalInjectionRepository.Verify(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockNoteRepository.Verify(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockDeviceEventRepository.Verify(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockTreatmentService.Verify(
            s => s.GetTreatmentsAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetLatestTreatmentTimestampAsync_ReturnsNull_WhenNoTreatmentsForSource()
    {
        // No stored treatment of any type for this source — the connector should treat it as a
        // first sync (backfill), not resume from a (nonexistent) watermark.
        var result = await _publisher.GetLatestTreatmentTimestampAsync("connector-a", DateTime.MaxValue);

        result.Should().BeNull();
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(SyncDataType.Boluses, 5)]
    [InlineData(SyncDataType.CarbIntake, 4)]
    [InlineData(SyncDataType.ManualBG, 6)]
    [InlineData(SyncDataType.BGChecks, 6)]
    [InlineData(SyncDataType.DeviceEvents, 3)]
    [InlineData(SyncDataType.BolusCalculations, 8)]
    [InlineData(SyncDataType.TempBasals, 7)]
    [InlineData(SyncDataType.BasalInjections, 2)]
    [InlineData(SyncDataType.Notes, 1)]
    public async Task GetMovedTreatmentPointAsync_IsTheTypesOwn_AndTheEarliestOfAllForEveryType(SyncDataType? type, int expectedHour)
    {
        _mockBolusRepository.Setup(r => r.GetMovedResumePointAsync("connector-a", It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(5));
        _mockCarbIntakeRepository.Setup(r => r.GetMovedResumePointAsync("connector-a", It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(4));
        _mockBGCheckRepository.Setup(r => r.GetMovedResumePointAsync("connector-a", It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(6));
        _mockDeviceEventRepository.Setup(r => r.GetMovedResumePointAsync("connector-a", It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(3));
        _mockTempBasalRepository.Setup(r => r.GetMovedResumePointAsync("connector-a", It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(7));
        _mockBasalInjectionRepository.Setup(r => r.GetMovedResumePointAsync("connector-a", It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(2));
        _mockNoteRepository.Setup(r => r.GetMovedResumePointAsync("connector-a", It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(1));
        _mockBolusCalculationRepository.Setup(r => r.GetMovedResumePointAsync("connector-a", It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(8));

        (await _publisher.GetMovedTreatmentPointAsync(type, "connector-a"))
            .Should().Be(PerTypeBase.AddHours(expectedHour));
        (await _publisher.GetMovedTreatmentPointAsync(type, "connector-b")).Should().BeNull();
    }

    [Fact]
    public async Task GetMovedTreatmentPointAsync_ForEveryType_ReadsTheBasalInjectionsToo()
    {
        _mockBasalInjectionRepository.Setup(r => r.GetMovedResumePointAsync("connector-a", It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase);

        (await _publisher.GetMovedTreatmentPointAsync(null, "connector-a")).Should().Be(PerTypeBase);
    }

    [Fact]
    public async Task GetMovedTreatmentPointAsync_ForEveryType_ReadsTheBolusCalculationsToo()
    {
        _mockBolusCalculationRepository.Setup(r => r.GetMovedResumePointAsync("connector-a", It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase);

        (await _publisher.GetMovedTreatmentPointAsync(null, "connector-a")).Should().Be(PerTypeBase);
    }

    private static readonly DateTime PerTypeBase = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Gives every treatment repository a distinct newest timestamp for <c>connector-a</c>, so a
    /// type routed to the wrong table returns a neighbour's watermark.
    /// </summary>
    private void SeedDistinctPerTypeWatermarks()
    {
        _mockBolusRepository.Setup(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(1));
        _mockCarbIntakeRepository.Setup(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(2));
        _mockBGCheckRepository.Setup(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(3));
        _mockBolusCalculationRepository.Setup(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(4));
        _mockTempBasalRepository.Setup(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(5));
        _mockBasalInjectionRepository.Setup(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(6));
        _mockNoteRepository.Setup(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(7));
        _mockDeviceEventRepository.Setup(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase.AddHours(8));
    }

    [Theory]
    [InlineData(SyncDataType.Boluses, 1)]
    [InlineData(SyncDataType.CarbIntake, 2)]
    [InlineData(SyncDataType.ManualBG, 3)]
    [InlineData(SyncDataType.BGChecks, 3)]
    [InlineData(SyncDataType.BolusCalculations, 4)]
    [InlineData(SyncDataType.TempBasals, 5)]
    [InlineData(SyncDataType.BasalInjections, 6)]
    [InlineData(SyncDataType.Notes, 7)]
    [InlineData(SyncDataType.DeviceEvents, 8)]
    public async Task GetLatestTreatmentTimestampAsync_PerType_ReadsOnlyThatTypesTable(SyncDataType type, int expectedHour)
    {
        SeedDistinctPerTypeWatermarks();

        var result = await _publisher.GetLatestTreatmentTimestampAsync(type, "connector-a", DateTime.MaxValue);

        result.Should().Be(PerTypeBase.AddHours(expectedHour));
    }

    [Theory]
    [InlineData(SyncDataType.Boluses)]
    [InlineData(SyncDataType.CarbIntake)]
    [InlineData(SyncDataType.ManualBG)]
    [InlineData(SyncDataType.BGChecks)]
    [InlineData(SyncDataType.BolusCalculations)]
    [InlineData(SyncDataType.TempBasals)]
    [InlineData(SyncDataType.BasalInjections)]
    [InlineData(SyncDataType.Notes)]
    [InlineData(SyncDataType.DeviceEvents)]
    public async Task GetLatestTreatmentTimestampAsync_PerType_ReturnsNull_WhenOnlyAnotherSourceHasData(SyncDataType type)
    {
        SeedDistinctPerTypeWatermarks();

        var result = await _publisher.GetLatestTreatmentTimestampAsync(type, "connector-b", DateTime.MaxValue);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetLatestTreatmentTimestampAsync_PerType_ReturnsNull_WhenTableIsEmpty()
    {
        _mockCarbIntakeRepository.Setup(r => r.GetLatestTimestampAsync("connector-a", It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(PerTypeBase);

        var result = await _publisher.GetLatestTreatmentTimestampAsync(SyncDataType.Boluses, "connector-a", DateTime.MaxValue);

        result.Should().BeNull();
    }

    [Theory]
    [InlineData(SyncDataType.Glucose)]
    [InlineData(SyncDataType.StateSpans)]
    [InlineData(SyncDataType.Activity)]
    public async Task GetLatestTreatmentTimestampAsync_PerType_RejectsNonTreatmentTypes(SyncDataType type)
    {
        var act = () => _publisher.GetLatestTreatmentTimestampAsync(type, "connector-a", DateTime.MaxValue);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task PublishTempBasalsAsync_ReclassifiesScheduledToAlgorithm_WhenRateDiffersFromProgrammed()
    {
        // Programmed schedule is a steady 1.0 U/hr, but the pump delivered 0.4 (low-temp).
        // A connector that flattens algorithmic adjustments emits these as Scheduled.
        _mockBasalRateResolver
            .Setup(r => r.BuildResolverAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Func<long, double?>)(_ => 1.0));

        var startTs = new DateTime(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc);
        var records = new List<TempBasal>
        {
            new()
            {
                Id = Guid.NewGuid(),
                StartTimestamp = startTs,
                EndTimestamp = startTs.AddMinutes(5),
                Rate = 0.4,
                ScheduledRate = 0.4, // connector copied Rate into ScheduledRate
                Origin = TempBasalOrigin.Scheduled,
                DataSource = "glooko-connector",
            }
        };

        var result = await _publisher.PublishTempBasalsAsync(records, "glooko-connector", WriteOrigin.Live);

        result.Should().BeTrue();
        records[0].Origin.Should().Be(TempBasalOrigin.Algorithm);
        records[0].ScheduledRate.Should().Be(1.0);
        records[0].Rate.Should().Be(0.4);
        _mockTempBasalRepository.Verify(
            r => r.BulkCreateAsync(records, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task PublishTempBasalsAsync_GivesAnExtendedBolusWithNoSchedule_TheOneHere()
    {
        _mockBasalRateResolver.AnswersBasalRates(_ => 0.7);
        var bolus = new TempBasal
        {
            LegacyId = "b",
            StartTimestamp = new DateTime(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc),
            EndTimestamp = new DateTime(2026, 5, 1, 9, 0, 0, DateTimeKind.Utc),
            Rate = 1,
            ExtendedBolusRate = 1,
            Origin = TempBasalOrigin.ExtendedBolus,
            OriginEvidence = TempBasalOriginEvidence.Reported,
        };

        await _publisher.PublishTempBasalsAsync([bolus], "nocturne-remote", WriteOrigin.Backfill);

        (bolus.Rate, bolus.ScheduledRate).Should().Be((1.7, 0.7));
    }

    [Fact]
    public async Task PublishTempBasalsAsync_KeepsScheduledOrigin_WhenRateMatchesProgrammed()
    {
        _mockBasalRateResolver
            .Setup(r => r.BuildResolverAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Func<long, double?>)(_ => 1.0));

        var records = new List<TempBasal>
        {
            new()
            {
                Id = Guid.NewGuid(),
                StartTimestamp = new DateTime(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc),
                Rate = 1.0,
                ScheduledRate = 1.0,
                Origin = TempBasalOrigin.Scheduled,
                DataSource = "glooko-connector",
            }
        };

        var result = await _publisher.PublishTempBasalsAsync(records, "glooko-connector", WriteOrigin.Live);

        result.Should().BeTrue();
        records[0].Origin.Should().Be(TempBasalOrigin.Scheduled);
        records[0].ScheduledRate.Should().Be(1.0);
    }

    [Fact]
    public async Task PublishTempBasalsAsync_ComparesEachRecordWithTheRateProgrammedAtItsOwnStart()
    {
        var step = new DateTime(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc);
        _mockBasalRateResolver
            .Setup(r => r.BuildResolverAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Func<long, double?>)(mills => mills < step.ToMills() ? 1.0 : 0.6));
        TempBasal At(double hours, double rate) => new()
        {
            Id = Guid.NewGuid(),
            StartTimestamp = step.AddHours(hours),
            Rate = rate,
            ScheduledRate = rate,
            Origin = TempBasalOrigin.Scheduled,
            DataSource = "glooko-connector",
        };
        var records = new List<TempBasal> { At(-1, 1.0), At(0, 0.6), At(1, 1.0) };

        await _publisher.PublishTempBasalsAsync(records, "glooko-connector", WriteOrigin.Live);

        records.Select(r => (r.Origin, r.ScheduledRate)).Should().Equal(
            (TempBasalOrigin.Scheduled, 1.0), (TempBasalOrigin.Scheduled, 0.6), (TempBasalOrigin.Algorithm, 0.6));
    }

    [Fact]
    public async Task PublishTempBasalsAsync_DoesNotReclassify_WithinFloatingPointTolerance()
    {
        // 0.025 U/hr is the typical pump rate increment. Below that should not trigger reclassification.
        _mockBasalRateResolver
            .Setup(r => r.BuildResolverAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Func<long, double?>)(_ => 1.0));

        var records = new List<TempBasal>
        {
            new()
            {
                Id = Guid.NewGuid(),
                StartTimestamp = new DateTime(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc),
                Rate = 1.0 + 1e-6, // pure floating-point noise
                ScheduledRate = 1.0,
                Origin = TempBasalOrigin.Scheduled,
                DataSource = "glooko-connector",
            }
        };

        var result = await _publisher.PublishTempBasalsAsync(records, "glooko-connector", WriteOrigin.Live);

        result.Should().BeTrue();
        records[0].Origin.Should().Be(TempBasalOrigin.Scheduled);
    }

    [Theory]
    [InlineData(TempBasalOrigin.Algorithm, true)]
    [InlineData(TempBasalOrigin.Manual, false)]
    [InlineData(TempBasalOrigin.Scheduled, null)]
    [InlineData(TempBasalOrigin.Suspended, null)]
    [InlineData(TempBasalOrigin.Inferred, null)]
    public async Task PublishTempBasalsAsync_StampsAutomaticFromOrigin_SoV1ReadsItBack(
        TempBasalOrigin origin, bool? expected)
    {
        var record = new TempBasal
        {
            Id = Guid.NewGuid(),
            StartTimestamp = new DateTime(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc),
            Rate = 1.0,
            ScheduledRate = 1.0,
            Origin = origin,
        };

        await _publisher.PublishTempBasalsAsync([record], "tandem-connector", WriteOrigin.Live);

        Nocturne.Infrastructure.Data.Mappers.TempBasalToTreatmentMapper.ToTreatment(record)
            .Automatic.Should().Be(expected);
    }

    [Fact]
    public async Task PublishTempBasalsAsync_StampsAlgorithm_WhenScheduledIsReclassified()
    {
        var record = new TempBasal
        {
            Id = Guid.NewGuid(),
            StartTimestamp = new DateTime(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc),
            Rate = 0.4,
            Origin = TempBasalOrigin.Scheduled,
        };

        await _publisher.PublishTempBasalsAsync([record], "glooko-connector", WriteOrigin.Live);

        Nocturne.Infrastructure.Data.Mappers.TempBasalToTreatmentMapper.ToTreatment(record)
            .Automatic.Should().BeTrue();
    }

    [Fact]
    public async Task PublishTempBasalsAsync_DoesNotTouchAlreadyAlgorithmOrManualOrigins()
    {
        _mockBasalRateResolver
            .Setup(r => r.BuildResolverAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Func<long, double?>)(_ => 1.0));

        var ts = new DateTime(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc);
        var records = new List<TempBasal>
        {
            new() { Id = Guid.NewGuid(), StartTimestamp = ts, Rate = 0.5, ScheduledRate = 1.0, Origin = TempBasalOrigin.Algorithm },
            new() { Id = Guid.NewGuid(), StartTimestamp = ts.AddMinutes(5), Rate = 0.5, ScheduledRate = 1.0, Origin = TempBasalOrigin.Manual },
            new() { Id = Guid.NewGuid(), StartTimestamp = ts.AddMinutes(10), Rate = 0, ScheduledRate = null, Origin = TempBasalOrigin.Suspended },
        };

        var result = await _publisher.PublishTempBasalsAsync(records, "loop-connector", WriteOrigin.Live);

        result.Should().BeTrue();
        records[0].Origin.Should().Be(TempBasalOrigin.Algorithm);
        records[0].ScheduledRate.Should().Be(1.0); // untouched
        records[1].Origin.Should().Be(TempBasalOrigin.Manual);
        records[1].ScheduledRate.Should().Be(1.0); // untouched
        records[2].Origin.Should().Be(TempBasalOrigin.Suspended);
        records[2].ScheduledRate.Should().BeNull(); // untouched
    }

    [Fact]
    public async Task PublishTempBasalsAsync_SkipsReclassification_WhenNoScheduleIsInForce()
    {
        // First-sync scenario: no basal_schedules on file yet, so we can't determine what was
        // programmed. Leave records as-is rather than reclassifying against a rate nobody set.
        _mockBasalRateResolver
            .Setup(r => r.BuildResolverAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Func<long, double?>)(_ => null));

        var records = new List<TempBasal>
        {
            new()
            {
                Id = Guid.NewGuid(),
                StartTimestamp = new DateTime(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc),
                Rate = 0.4,
                ScheduledRate = 0.4,
                Origin = TempBasalOrigin.Scheduled,
            }
        };

        var result = await _publisher.PublishTempBasalsAsync(records, "glooko-connector", WriteOrigin.Live);

        result.Should().BeTrue();
        records[0].Origin.Should().Be(TempBasalOrigin.Scheduled);
        records[0].ScheduledRate.Should().Be(0.4); // untouched
    }

    [Fact]
    public async Task DeleteTreatmentsAsync_DeletesUnderSystemAttribution()
    {
        // A user-attributed delete would permanently block the source from publishing the
        // treatment again should it reappear upstream.
        var auditContext = new AuditContext { AuthType = "bearer", SubjectId = Guid.NewGuid() };
        var publisher = CreatePublisher(auditContext);

        bool? systemDuringDelete = null;
        _mockTreatmentService
            .Setup(d => d.DeleteFromSourceAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => systemDuringDelete = auditContext.IsSystem)
            .ReturnsAsync(1);

        await publisher.DeleteTreatmentsAsync("nightscout-connector", new HashSet<string> { "t-1" });

        systemDuringDelete.Should().BeTrue();
        auditContext.IsSystem.Should().BeFalse("the scope is restored once the delete returns");
        _mockTreatmentService.Verify(d => d.DeleteFromSourceAsync(
            "nightscout-connector", It.Is<IReadOnlySet<string>>(ids => ids.SetEquals(new[] { "t-1" })),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PublishRecentTreatmentsAsync_WritesWhatTheServiceSelects()
    {
        var changed = new Treatment { Id = "changed" };
        _mockTreatmentService
            .Setup(d => d.SelectForRepublishAsync(
                "nightscout-connector", It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TreatmentRepublish([changed], []));
        _mockTreatmentService
            .Setup(s => s.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWrite<Treatment>([], 0));

        var written = await _publisher.PublishRecentTreatmentsAsync(
            [changed, new Treatment { Id = "unchanged" }], "nightscout-connector", WriteOrigin.Live);

        written.Should().Be(1);
        _mockTreatmentService.Verify(s => s.CreateTreatmentsAsync(
            It.Is<IEnumerable<Treatment>>(ts => ts.Single().Id == "changed"), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockTreatmentService.Verify(s => s.RepublishSpansAsync(
            It.IsAny<string>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task PublishRecentTreatmentsAsync_TellsTheWriteWhatItLeavesOut()
    {
        var (changed, echo) = (new Treatment { Id = "changed" }, new Treatment { Id = "echo" });
        var (unchanged, other) = (new Treatment { Id = "unchanged" }, new Treatment { Id = "other-source" });
        _mockTreatmentService
            .Setup(d => d.SelectForRepublishAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TreatmentRepublish([changed], []) { Echoes = [echo], Unchanged = [unchanged], Unwritten = [other] });
        _mockTreatmentService
            .Setup(d => d.ResolveStoredIdentitiesAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Treatment>([echo], ReferenceEqualityComparer.Instance));
        List<Treatment> written = [];
        IReadOnlyList<Treatment> echoes = [], kept = [], unwritten = [];
        _mockTreatmentService
            .Setup(s => s.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<Treatment> t, WriteOrigin _, CancellationToken _) =>
            {
                written = [.. t];
                echoes = LeftOutTreatments.Echoes;
                kept = LeftOutTreatments.Unchanged;
                unwritten = LeftOutTreatments.Unwritten;
            })
            .ReturnsAsync(new BulkWrite<Treatment>([], 0));

        await _publisher.PublishRecentTreatmentsAsync([changed, echo, unchanged, other], "nightscout-connector", WriteOrigin.Live);

        written.Should().Equal(changed);
        echoes.Should().Equal(echo);
        kept.Should().Equal(unchanged);
        unwritten.Should().Equal(other);
        LeftOutTreatments.Unwritten.Should().BeEmpty("the scope ends with the publish");
    }

    /// <summary>A pull that writes nothing asks the store nothing after the comparison.</summary>
    [Fact]
    public async Task PublishRecentTreatmentsAsync_OfOnlyEchoesAndUnchangedTreatments_OnlyCompares()
    {
        var (echo, unchanged) = (new Treatment { Id = "echo" }, new Treatment { Id = "unchanged" });
        _mockTreatmentService
            .Setup(d => d.SelectForRepublishAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TreatmentRepublish([], []) { Echoes = [echo], Unchanged = [unchanged] });

        (await _publisher.PublishRecentTreatmentsAsync([echo, unchanged], "nightscout-connector", WriteOrigin.Live)).Should().Be(0);

        _mockTreatmentService.Invocations.Select(i => i.Method.Name).Should().Equal(nameof(ITreatmentService.SelectForRepublishAsync));
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task PublishRecentTreatmentsAsync_WritesSelectedSpansInPlaceUnderTheirFingerprints(WriteOrigin origin)
    {
        var auditContext = new AuditContext { AuthType = "bearer", SubjectId = Guid.NewGuid() };
        var publisher = CreatePublisher(auditContext);
        var shortened = new Treatment
        {
            Id = "ov-1",
            EventType = "Temporary Override",
            Duration = 30,
            Created_at = "2026-03-01T12:00:00.000Z",
            DataSource = "nightscout-connector",
        };
        _mockTreatmentService
            .Setup(d => d.SelectForRepublishAsync(
                "nightscout-connector", It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TreatmentRepublish([], [shortened]));
        bool? systemDuringWrite = null;
        bool? fingerprintScoped = null;
        _mockTreatmentService
            .Setup(s => s.RepublishSpansAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                systemDuringWrite = auditContext.IsSystem;
                fingerprintScoped = UpstreamFingerprintScope.IsOpen;
            })
            .ReturnsAsync(1);

        var written = await publisher.PublishRecentTreatmentsAsync([shortened], "nightscout-connector", origin);

        written.Should().Be(1);
        systemDuringWrite.Should().BeTrue();
        fingerprintScoped.Should().BeTrue("the span takes the fingerprint of the treatment it is written from");
        _mockTreatmentService.Verify(s => s.RepublishSpansAsync(
            "nightscout-connector", It.Is<IReadOnlyList<Treatment>>(ts => ts.Single().Id == "ov-1"), origin,
            It.IsAny<CancellationToken>()), Times.Once);
        _mockTreatmentService.Verify(s => s.CreateTreatmentsAsync(
            It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PublishTempBasalsAsync_RunsReconcileDeleteUnderSystemAttribution()
    {
        // The reconcile delete must write delete audit rows with AuthType IS NULL so the dedup
        // discriminator treats them as system-initiated and lets future resyncs through. The
        // delete — not just the insert — is what the discriminator reads, so it has to run inside
        // the SystemAuditScope; trace fields must survive so the rows stay tied to the request.
        var auditContext = new AuditContext
        {
            AuthType = "bearer",
            SubjectId = Guid.NewGuid(),
            TraceId = "trace-1",
            Endpoint = "POST /sync",
        };
        var publisher = CreatePublisher(auditContext);

        string? authTypeDuringDelete = "unset";
        string? correlationDuringDelete = null;
        _mockTempBasalRepository
            .Setup(r => r.SoftDeleteAbsentBySourceAndDateRangeAsync(
                It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<IReadOnlySet<string>>(), It.IsAny<DateTime>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                authTypeDuringDelete = auditContext.AuthType;
                correlationDuringDelete = auditContext.TraceId;
            })
            .ReturnsAsync(0);

        var records = new List<TempBasal>
        {
            new()
            {
                Id = Guid.NewGuid(),
                StartTimestamp = new DateTime(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc),
                Rate = 0.5,
                Origin = TempBasalOrigin.Algorithm,
                DataSource = "glooko-connector",
            }
        };

        var result = await publisher.PublishTempBasalsAsync(records, "glooko-connector", WriteOrigin.Live);

        result.Should().BeTrue();
        authTypeDuringDelete.Should().BeNull("the reconcile delete must be system-attributed");
        correlationDuringDelete.Should().Be("trace-1", "trace fields must survive the scope");
        auditContext.AuthType.Should().Be("bearer", "actor fields must be restored after the scope");
        _mockTempBasalRepository.Verify(
            r => r.SoftDeleteAbsentBySourceAndDateRangeAsync(
                "glooko-connector", It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<IReadOnlySet<string>>(), It.IsAny<DateTime>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task PublishTempBasalsAsync_ReconcilesByIncomingLegacyIds_SoAResyncDoesNotChurn()
    {
        // The reconcile must pass the batch's legacy ids as the keep-set so still-reported rows are
        // left active (and thus skipped by BulkCreateAsync's legacy-id dedup) instead of being
        // deleted and re-created. This is what stops the per-cycle tombstone accumulation.
        IReadOnlySet<string>? keepLegacyIds = null;
        _mockTempBasalRepository
            .Setup(r => r.SoftDeleteAbsentBySourceAndDateRangeAsync(
                It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<IReadOnlySet<string>>(), It.IsAny<DateTime>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((string _, DateTime _, DateTime _, IReadOnlySet<string> keep, DateTime _, WriteOrigin _, CancellationToken _) =>
                keepLegacyIds = keep)
            .ReturnsAsync(0);

        var ts = new DateTime(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc);
        var records = new List<TempBasal>
        {
            new() { Id = Guid.NewGuid(), LegacyId = "glooko_tempbasal_1", StartTimestamp = ts, Rate = 0.5, Origin = TempBasalOrigin.Algorithm, DataSource = "glooko-connector" },
            new() { Id = Guid.NewGuid(), LegacyId = "glooko_tempbasal_2", StartTimestamp = ts.AddMinutes(5), Rate = 0.6, Origin = TempBasalOrigin.Algorithm, DataSource = "glooko-connector" },
            new() { Id = Guid.NewGuid(), LegacyId = null, StartTimestamp = ts.AddMinutes(10), Rate = 0.7, Origin = TempBasalOrigin.Algorithm, DataSource = "glooko-connector" },
        };

        var result = await _publisher.PublishTempBasalsAsync(records, "glooko-connector", WriteOrigin.Live);

        result.Should().BeTrue();
        keepLegacyIds.Should().BeEquivalentTo(new[] { "glooko_tempbasal_1", "glooko_tempbasal_2" },
            "only non-null incoming legacy ids form the keep-set");
        _mockTempBasalRepository.Verify(
            r => r.BulkCreateAsync(records, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task PublishTempBasalsAsync_NamesTheRowsOfTheLastDaysItDeletes(WriteOrigin origin)
    {
        var before = DateTime.UtcNow - TimeSpan.FromDays(2.5);
        await _publisher.PublishTempBasalsAsync(
            [new TempBasal { LegacyId = "a", StartTimestamp = DateTime.UtcNow, Rate = 1, DataSource = "glooko-connector" }], "glooko-connector", origin);
        var after = DateTime.UtcNow - TimeSpan.FromDays(2.5);

        _mockTempBasalRepository.Verify(r => r.SoftDeleteAbsentBySourceAndDateRangeAsync(
            "glooko-connector", It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlySet<string>>(),
            It.Is<DateTime>(from => from >= before && from <= after), origin, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PublishTempBasalsAsync_KeepsTheIdsOfTheOtherBatchesOfTheRead()
    {
        IReadOnlySet<string>? keepLegacyIds = null;
        _mockTempBasalRepository
            .Setup(r => r.SoftDeleteAbsentBySourceAndDateRangeAsync(
                It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<IReadOnlySet<string>>(), It.IsAny<DateTime>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((string _, DateTime _, DateTime _, IReadOnlySet<string> keep, DateTime _, WriteOrigin _, CancellationToken _) =>
                keepLegacyIds = keep)
            .ReturnsAsync(0);
        var ts = new DateTime(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc);
        var records = new List<TempBasal>
        {
            new() { Id = Guid.NewGuid(), LegacyId = "tandem_basal_2", StartTimestamp = ts, Rate = 0.5, Origin = TempBasalOrigin.Algorithm, DataSource = "tandem-connector" },
        };

        await _publisher.PublishTempBasalsAsync(
            records, "tandem-connector", WriteOrigin.Live, kept: new HashSet<string> { "tandem_basal_1", "tandem_basal_3" });

        keepLegacyIds.Should().BeEquivalentTo(["tandem_basal_1", "tandem_basal_2", "tandem_basal_3"]);
    }

    [Fact]
    public async Task PublishTempBasalsAsync_ReconcilesAndReclassifiesOnlyTheBatchsOwnSpan()
    {
        // A scheduled run that fetched a short window publishes only that window's records, so a
        // record the full window would have kept, older than the batch, is outside both ranges.
        DateTime? deleteFrom = null;
        DateTime? deleteTo = null;
        _mockTempBasalRepository
            .Setup(r => r.SoftDeleteAbsentBySourceAndDateRangeAsync(
                It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<IReadOnlySet<string>>(), It.IsAny<DateTime>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((string _, DateTime from, DateTime to, IReadOnlySet<string> _, DateTime _, WriteOrigin _, CancellationToken _) =>
            {
                deleteFrom = from;
                deleteTo = to;
            })
            .ReturnsAsync(0);

        long? resolveFrom = null;
        long? resolveTo = null;
        _mockBasalRateResolver
            .Setup(r => r.BuildResolverAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback((long from, long to, CancellationToken _) =>
            {
                resolveFrom = from;
                resolveTo = to;
            })
            .ReturnsAsync((Func<long, double?>)(_ => 1.0));

        var first = new DateTime(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc);
        var last = first.AddHours(6);
        var records = new List<TempBasal>
        {
            new() { Id = Guid.NewGuid(), LegacyId = "a", StartTimestamp = first, Rate = 0.4, Origin = TempBasalOrigin.Scheduled, DataSource = "glooko-connector" },
            new() { Id = Guid.NewGuid(), LegacyId = "b", StartTimestamp = last, Rate = 0.4, Origin = TempBasalOrigin.Scheduled, DataSource = "glooko-connector" },
        };

        await _publisher.PublishTempBasalsAsync(records, "glooko-connector", WriteOrigin.Live);

        deleteFrom.Should().Be(first);
        deleteTo.Should().Be(last);
        resolveFrom.Should().Be(records[0].StartMills);
        resolveTo.Should().Be(records[1].StartMills + 1);
    }

    [Fact]
    public async Task PublishTempBasalsAsync_NoOpResolverCall_WhenNoScheduledRecords()
    {
        var ts = new DateTime(2026, 5, 14, 12, 0, 0, DateTimeKind.Utc);
        var records = new List<TempBasal>
        {
            new() { Id = Guid.NewGuid(), StartTimestamp = ts, Rate = 0.5, Origin = TempBasalOrigin.Algorithm },
        };

        var result = await _publisher.PublishTempBasalsAsync(records, "loop-connector", WriteOrigin.Live);

        result.Should().BeTrue();
        _mockBasalRateResolver.Verify(
            r => r.BuildResolverAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    #region PublishBasalInjectionsAsync

    [Fact]
    public async Task PublishBasalInjectionsAsync_EmptyList_ReturnsTrue()
    {
        var result = await _publisher.PublishBasalInjectionsAsync([], "glooko-connector", WriteOrigin.Live);

        result.Should().BeTrue();
    }

    [Fact]
    public async Task PublishBasalInjectionsAsync_WithRecords_CallsBulkCreate()
    {
        _mockPatientInsulinRepository
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _mockPatientInsulinRepository
            .Setup(r => r.CreateAsync(It.IsAny<PatientInsulin>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientInsulin m, WriteOrigin _, CancellationToken _) => m);
        _mockBasalInjectionRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<BasalInjection>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<BasalInjection> records, WriteOrigin _, CancellationToken _) => [.. records]);

        var records = new List<BasalInjection>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Timestamp = DateTime.UtcNow,
                Units = 22,
                DataSource = "glooko-connector",
                InsulinContext = new TreatmentInsulinContext
                {
                    PatientInsulinId = Guid.Empty,
                    InsulinName = "Tresiba (Insulin Degludec)",
                    Dia = 42.0,
                    Peak = 660,
                    Curve = "bilinear",
                    Concentration = 100,
                },
            }
        };

        var result = await _publisher.PublishBasalInjectionsAsync(records, "glooko-connector", WriteOrigin.Live);

        result.Should().BeTrue();
        _mockBasalInjectionRepository.Verify(
            r => r.BulkCreateAsync(It.IsAny<IEnumerable<BasalInjection>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task PublishBasalInjectionsAsync_AContextWithNoCurveCreatesAnInsulinThatTakesTheInsulinTypesOwnDefault()
    {
        PatientInsulin? created = null;
        _mockPatientInsulinRepository
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _mockPatientInsulinRepository
            .Setup(r => r.CreateAsync(It.IsAny<PatientInsulin>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((PatientInsulin m, WriteOrigin _, CancellationToken _) => created = m)
            .ReturnsAsync((PatientInsulin m, WriteOrigin _, CancellationToken _) => m);
        _mockBasalInjectionRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<BasalInjection>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<BasalInjection> records, WriteOrigin _, CancellationToken _) => [.. records]);

        var records = new List<BasalInjection>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Timestamp = DateTime.UtcNow,
                Units = 22,
                DataSource = "glooko-connector",
                InsulinContext = new TreatmentInsulinContext { InsulinName = "Tresiba", Dia = 42.0, Peak = 660 },
            }
        };

        await _publisher.PublishBasalInjectionsAsync(records, "glooko-connector", WriteOrigin.Live);

        created.Should().NotBeNull();
        created!.Curve.Should().Be(new PatientInsulin().Curve, "the insulin keeps the default of its own type");
        records[0].InsulinContext!.PatientInsulinId.Should().Be(created.Id);
        records[0].InsulinContext!.Curve.Should().BeNull();
    }

    [Fact]
    public async Task PublishBasalInjectionsAsync_ResolvesPatientInsulin_WhenGuidEmpty()
    {
        _mockPatientInsulinRepository
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _mockPatientInsulinRepository
            .Setup(r => r.CreateAsync(It.IsAny<PatientInsulin>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientInsulin m, WriteOrigin _, CancellationToken _) => m);
        _mockBasalInjectionRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<BasalInjection>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<BasalInjection> records, WriteOrigin _, CancellationToken _) => [.. records]);

        var records = new List<BasalInjection>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Timestamp = DateTime.UtcNow,
                Units = 22,
                DataSource = "glooko-connector",
                InsulinContext = new TreatmentInsulinContext
                {
                    PatientInsulinId = Guid.Empty,
                    InsulinName = "Tresiba (Insulin Degludec)",
                    Dia = 42.0,
                    Peak = 660,
                    Curve = "bilinear",
                    Concentration = 100,
                },
            }
        };

        await _publisher.PublishBasalInjectionsAsync(records, "glooko-connector", WriteOrigin.Live);

        // Should auto-create a PatientInsulin record
        _mockPatientInsulinRepository.Verify(
            r => r.CreateAsync(It.Is<PatientInsulin>(pi =>
                pi.Name == "Tresiba (Insulin Degludec)" &&
                pi.Role == InsulinRole.Basal &&
                pi.IsCurrent == true),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);

        // The record should now have a real PatientInsulinId (not Guid.Empty)
        records[0].InsulinContext!.PatientInsulinId.Should().NotBe(Guid.Empty);
    }

    [Theory]
    [InlineData(0.0, false)]
    [InlineData(42.0, true)]
    public async Task PublishBasalInjectionsAsync_MakesAnAutoCreatedInsulinPrimaryOnlyWhenItHasAnActionTime(
        double dia, bool expectedPrimary)
    {
        _mockPatientInsulinRepository
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _mockPatientInsulinRepository
            .Setup(r => r.CreateAsync(It.IsAny<PatientInsulin>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientInsulin m, WriteOrigin _, CancellationToken _) => m);
        _mockBasalInjectionRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<BasalInjection>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<BasalInjection> records, WriteOrigin _, CancellationToken _) => [.. records]);

        var records = new List<BasalInjection>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Timestamp = DateTime.UtcNow,
                Units = 22,
                DataSource = "glooko-connector",
                InsulinContext = new TreatmentInsulinContext
                {
                    PatientInsulinId = Guid.Empty,
                    InsulinName = "Semglee",
                    Dia = dia,
                    Peak = 0,
                },
            }
        };

        await _publisher.PublishBasalInjectionsAsync(records, "glooko-connector", WriteOrigin.Live);

        _mockPatientInsulinRepository.Verify(
            r => r.CreateAsync(It.Is<PatientInsulin>(pi => pi.IsPrimary == expectedPrimary),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _mockPatientInsulinRepository.Verify(
            r => r.SetPrimaryAsync(records[0].InsulinContext!.PatientInsulinId, It.IsAny<CancellationToken>()),
            expectedPrimary ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task PublishBasalInjectionsAsync_ReusesExistingPatientInsulin()
    {
        var existingInsulinId = Guid.NewGuid();
        _mockPatientInsulinRepository
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new PatientInsulin
                {
                    Id = existingInsulinId,
                    Name = "Tresiba (Insulin Degludec)",
                    Role = InsulinRole.Basal,
                    IsCurrent = true,
                    Dia = 42.0,
                    Peak = 660,
                    Curve = "bilinear",
                    Concentration = 100,
                }
            ]);
        _mockBasalInjectionRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<BasalInjection>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<BasalInjection> records, WriteOrigin _, CancellationToken _) => [.. records]);

        var records = new List<BasalInjection>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Timestamp = DateTime.UtcNow,
                Units = 22,
                DataSource = "glooko-connector",
                InsulinContext = new TreatmentInsulinContext
                {
                    PatientInsulinId = Guid.Empty,
                    InsulinName = "Tresiba (Insulin Degludec)",
                    Dia = 42.0,
                    Peak = 660,
                    Curve = "bilinear",
                    Concentration = 100,
                },
            }
        };

        await _publisher.PublishBasalInjectionsAsync(records, "glooko-connector", WriteOrigin.Live);

        // Should NOT create a new PatientInsulin — reuses existing
        _mockPatientInsulinRepository.Verify(
            r => r.CreateAsync(It.IsAny<PatientInsulin>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // Should resolve to the existing ID
        records[0].InsulinContext!.PatientInsulinId.Should().Be(existingInsulinId);
    }

    [Fact]
    public async Task PublishBasalInjectionsAsync_ANameMatchWithNoCurveTakesThePersonsInsulinCurve()
    {
        var semglee = new PatientInsulin
        {
            Id = Guid.NewGuid(),
            Name = "Semglee",
            Role = InsulinRole.Basal,
            IsCurrent = true,
            Dia = 20.0,
            Peak = 300,
            Curve = "bilinear",
            Concentration = 200,
        };
        var records = await PublishSemgleeAsync(semglee, contextDia: 0);

        records[0].InsulinContext.Should().BeEquivalentTo(new TreatmentInsulinContext
        {
            PatientInsulinId = semglee.Id,
            InsulinName = "Semglee",
            Dia = 20.0,
            Peak = 300,
            Curve = "bilinear",
            Concentration = 200,
        });
    }

    [Fact]
    public async Task PublishBasalInjectionsAsync_ANameMatchHoldingTheInventedLantusCurveIsNotCopied()
    {
        var semglee = new PatientInsulin
        {
            Id = Guid.NewGuid(),
            Name = "Semglee",
            Role = InsulinRole.Basal,
            IsCurrent = true,
            Dia = 24.0,
            Peak = 480,
            Curve = "bilinear",
            Concentration = 100,
        };
        var records = await PublishSemgleeAsync(semglee, contextDia: 0);

        records[0].InsulinContext!.PatientInsulinId.Should().Be(semglee.Id);
        records[0].InsulinContext!.Dia.Should().Be(0);
        records[0].InsulinContext!.Peak.Should().Be(0);
    }

    [Fact]
    public async Task PublishBolusesAsync_ANameMatchHoldingTheInventedHumalogCurveIsNotCopied()
    {
        var admelog = new PatientInsulin
        {
            Id = Guid.NewGuid(),
            Name = "Admelog",
            Role = InsulinRole.Bolus,
            IsCurrent = true,
            Dia = 4.0,
            Peak = 75,
            Curve = "rapid-acting",
            Concentration = 100,
        };
        _mockPatientInsulinRepository
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([admelog]);
        _mockBolusRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<Bolus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Bolus> records, WriteOrigin _, CancellationToken _) => [.. records]);
        var bolus = new Bolus
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTime.UtcNow,
            Insulin = 3,
            DataSource = "glooko-connector",
            InsulinContext = new TreatmentInsulinContext { PatientInsulinId = Guid.Empty, InsulinName = "Admelog", Dia = 0, Peak = 0 },
        };

        await _publisher.PublishBolusesAsync([bolus], "glooko-connector", WriteOrigin.Live);

        bolus.InsulinContext!.PatientInsulinId.Should().Be(admelog.Id);
        bolus.InsulinContext!.Dia.Should().Be(0);
        bolus.InsulinContext!.Peak.Should().Be(0);
    }

    [Fact]
    public async Task PublishBasalInjectionsAsync_ANameMatchWithItsOwnCurveKeepsIt()
    {
        var semglee = new PatientInsulin
        {
            Id = Guid.NewGuid(),
            Name = "Semglee",
            Role = InsulinRole.Basal,
            IsCurrent = true,
            Dia = 20.0,
            Peak = 300,
            Curve = "bilinear",
            Concentration = 200,
        };
        var records = await PublishSemgleeAsync(semglee, contextDia: 22.0);

        records[0].InsulinContext!.PatientInsulinId.Should().Be(semglee.Id);
        records[0].InsulinContext!.Dia.Should().Be(22.0);
        records[0].InsulinContext!.Peak.Should().Be(480);
        records[0].InsulinContext!.Concentration.Should().Be(100);
    }

    [Fact]
    public async Task PublishBolusesAsync_AnInsulinNamedByItsGlookoSpellingIsReusedForTheCatalogueName_AndItsCurveApplies()
    {
        var novolog = Insulin("NovoLog®", dia: 4.5, peak: 80);

        var bolus = await PublishGlookoBolusAsync("NovoLog®", novolog);

        VerifyNoInsulinCreated();
        bolus.InsulinContext!.PatientInsulinId.Should().Be(novolog.Id);
        bolus.InsulinContext.InsulinName.Should().Be("NovoRapid (Insulin Aspart)");
        bolus.InsulinContext.Dia.Should().Be(4.5);
        bolus.InsulinContext.Peak.Should().Be(80);
    }

    [Fact]
    public async Task PublishBolusesAsync_AnInsulinHoldingTheFormulationUnderAFreeTextNameIsReused()
    {
        var pen = Insulin("Pink pen", formulationId: "novorapid", dia: 5.0, peak: 90);

        var bolus = await PublishGlookoBolusAsync("NovoRapid®", pen);

        VerifyNoInsulinCreated();
        bolus.InsulinContext!.PatientInsulinId.Should().Be(pen.Id);
        bolus.InsulinContext.Dia.Should().Be(5.0);
    }

    [Fact]
    public async Task PublishBolusesAsync_AnInsulinOfAnotherFormulationIsNotReused()
    {
        var fiasp = Insulin("Fiasp", formulationId: "fiasp", dia: 3.5, peak: 55);

        var bolus = await PublishGlookoBolusAsync("NovoLog®", fiasp);

        _mockPatientInsulinRepository.Verify(
            r => r.CreateAsync(It.Is<PatientInsulin>(i => i.FormulationId == "novorapid"),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
        bolus.InsulinContext!.PatientInsulinId.Should().NotBe(fiasp.Id);
    }

    [Fact]
    public async Task PublishBolusesAsync_ABrandNamedRecordWithNoInsulinCreatesOneWithTheFormulationTheNameHolds()
    {
        var bolus = await PublishBolusAsync(
            new TreatmentInsulinContext { PatientInsulinId = Guid.Empty, InsulinName = "NovoLog", Dia = 0, Peak = 0 });

        _mockPatientInsulinRepository.Verify(
            r => r.CreateAsync(
                It.Is<PatientInsulin>(i =>
                    i.Name == "NovoLog" &&
                    i.FormulationId == "novorapid" &&
                    i.InsulinCategory == InsulinCategory.RapidActing),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
        bolus.InsulinContext!.PatientInsulinId.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public async Task PublishBolusesAsync_ANameTheCatalogueDoesNotHoldInventsNoFormulationAndReusesNothing()
    {
        var novolog = Insulin("NovoLog®", dia: 4.5, peak: 80);

        await PublishBolusAsync(
            new TreatmentInsulinContext { PatientInsulinId = Guid.Empty, InsulinName = "Mystery insulin", Dia = 0, Peak = 0 },
            novolog);

        _mockPatientInsulinRepository.Verify(
            r => r.CreateAsync(
                It.Is<PatientInsulin>(i => i.Name == "Mystery insulin" && i.FormulationId == null),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(InsulinRole.Basal, false)]
    [InlineData(InsulinRole.Both, true)]
    [InlineData(InsulinRole.Bolus, true)]
    public async Task PublishBolusesAsync_ANameOnlyMatchesAnInsulinWhoseRoleFits(InsulinRole role, bool reused)
    {
        var insulin = Insulin("NovoLog®", role: role);

        await PublishGlookoBolusAsync("NovoRapid®", insulin);

        _mockPatientInsulinRepository.Verify(
            r => r.CreateAsync(It.IsAny<PatientInsulin>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            reused ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task PublishBolusesAsync_TheExactNameWinsOverAnInsulinOfTheSameFormulation()
    {
        var sameFormulation = Insulin("NovoLog®", current: true, primary: true, dia: 4.5);
        var exact = Insulin("NovoRapid (Insulin Aspart)", current: false, dia: 3.8);

        var bolus = await PublishGlookoBolusAsync("NovoRapid®", sameFormulation, exact);

        bolus.InsulinContext!.PatientInsulinId.Should().Be(exact.Id);
        bolus.InsulinContext.Dia.Should().Be(3.8);
    }

    [Fact]
    public async Task PublishBolusesAsync_OfSeveralInsulinsOfOneFormulationTheCurrentOneIsLinked()
    {
        var past = Insulin("NovoLog®", current: false, primary: true, created: At(1));
        var current = Insulin("NovoRapid FlexPen", formulationId: "novorapid", current: true, created: At(2));

        var bolus = await PublishGlookoBolusAsync("NovoRapid®", past, current);

        bolus.InsulinContext!.PatientInsulinId.Should().Be(current.Id);
    }

    [Fact]
    public async Task PublishBolusesAsync_OfSeveralCurrentInsulinsOfOneFormulationThePrimaryIsLinked()
    {
        var older = Insulin("NovoLog®", primary: false, created: At(1));
        var primary = Insulin("NovoRapid FlexPen", formulationId: "novorapid", primary: true, created: At(2));

        var bolus = await PublishGlookoBolusAsync("NovoRapid®", older, primary);

        bolus.InsulinContext!.PatientInsulinId.Should().Be(primary.Id);
    }

    [Fact]
    public async Task PublishBolusesAsync_OfSeveralEqualInsulinsOfOneFormulationTheOldestIsLinked()
    {
        var older = Insulin("NovoLog®", created: At(1));
        var newer = Insulin("NovoRapid FlexPen", formulationId: "novorapid", created: At(2));

        var bolus = await PublishGlookoBolusAsync("NovoRapid®", newer, older);

        bolus.InsulinContext!.PatientInsulinId.Should().Be(older.Id);
    }

    [Fact]
    public async Task PublishBolusesAsync_OfInsulinsEqualInEveryWayTheLowestIdIsLinkedWhateverTheirOrder()
    {
        var low = Insulin("NovoLog®", id: Guid.Parse("00000000-0000-7000-8000-000000000001"));
        var high = Insulin("NovoRapid FlexPen", formulationId: "novorapid", id: Guid.Parse("00000000-0000-7000-8000-000000000002"));

        var bolus = await PublishGlookoBolusAsync("NovoRapid®", high, low);

        bolus.InsulinContext!.PatientInsulinId.Should().Be(low.Id);
    }

    [Fact]
    public async Task PublishBolusesAsync_ACurveASourceReportedItselfIsKeptOnAFormulationMatch()
    {
        var novolog = Insulin("NovoLog®", dia: 4.5, peak: 80);

        var bolus = await PublishBolusAsync(
            new TreatmentInsulinContext
            {
                PatientInsulinId = Guid.Empty,
                InsulinName = "NovoRapid (Insulin Aspart)",
                Dia = 3.0,
                Peak = 60,
                Curve = "rapid-acting",
            },
            novolog);

        bolus.InsulinContext!.PatientInsulinId.Should().Be(novolog.Id);
        bolus.InsulinContext.Dia.Should().Be(3.0);
        bolus.InsulinContext.Peak.Should().Be(60);
    }

    [Fact]
    public async Task PublishBolusesAsync_AnInventedGlookoCurveOnTheInsulinDoesNotReplaceTheCatalogueDefault()
    {
        var fiasp = Insulin("Fiasp®", dia: 4.0, peak: 75);

        var bolus = await PublishGlookoBolusAsync("Fiasp®", fiasp);

        VerifyNoInsulinCreated();
        bolus.InsulinContext!.PatientInsulinId.Should().Be(fiasp.Id);
        bolus.InsulinContext.Dia.Should().Be(3.5);
        bolus.InsulinContext.Peak.Should().Be(55);
    }

    [Fact]
    public async Task PublishBolusesAsync_AnInsulinWithNoActionTimeIsLinkedAndTheRecordKeepsTheCatalogueCurve()
    {
        var cleared = Insulin("NovoLog®", dia: 0, peak: 0);

        var bolus = await PublishGlookoBolusAsync("NovoLog®", cleared);

        VerifyNoInsulinCreated();
        bolus.InsulinContext!.PatientInsulinId.Should().Be(cleared.Id);
        bolus.InsulinContext.Dia.Should().Be(4.0);
        bolus.InsulinContext.Peak.Should().Be(75);
    }

    [Fact]
    public async Task PublishBolusesAsync_AnInsulinHoldingAnotherFormulationIsNotReusedForItsName()
    {
        var fiasp = Insulin("NovoRapid", formulationId: "fiasp", dia: 3.5, peak: 55);

        var bolus = await PublishGlookoBolusAsync("NovoRapid®", fiasp);

        bolus.InsulinContext!.PatientInsulinId.Should().NotBe(fiasp.Id);
        _mockPatientInsulinRepository.Verify(
            r => r.CreateAsync(
                It.Is<PatientInsulin>(i => i.FormulationId == "novorapid"),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task PublishBolusesAsync_AnOwnInsulinIsNotReusedForTheFormulationItsNameHolds()
    {
        var diluted = Insulin("Fiasp (diluted U10)", own: true, dia: 2.0, peak: 40);

        var bolus = await PublishGlookoBolusAsync("Fiasp®", diluted);

        bolus.InsulinContext!.PatientInsulinId.Should().NotBe(diluted.Id);
        bolus.InsulinContext.Dia.Should().Be(3.5);
        _mockPatientInsulinRepository.Verify(
            r => r.CreateAsync(
                It.Is<PatientInsulin>(i => i.FormulationId == "fiasp"),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task PublishBolusesAsync_AnInsulinSavedWithAnAcceptedCatalogueMatchIsReusedBySync()
    {
        var accepted = Insulin("Humalog (Insulin Lispro)", formulationId: "humalog");

        var bolus = await PublishGlookoBolusAsync("Humalog®", accepted);

        bolus.InsulinContext!.PatientInsulinId.Should().Be(accepted.Id);
        VerifyNoInsulinCreated();
    }

    [Fact]
    public async Task PublishBolusesAsync_TheAcceptedFormulationAloneCarriesTheMatchWhenTheNameHoldsNone()
    {
        var accepted = Insulin("Pink pen", formulationId: "humalog");

        var bolus = await PublishGlookoBolusAsync("Humalog®", accepted);

        bolus.InsulinContext!.PatientInsulinId.Should().Be(accepted.Id);
        VerifyNoInsulinCreated();
    }

    [Fact]
    public async Task PublishBolusesAsync_AnInsulinWithNoFormulationAndNoFlagIsReusedByItsName()
    {
        var created = Insulin("Fiasp (diluted U10)", dia: 2.0, peak: 40);

        var bolus = await PublishGlookoBolusAsync("Fiasp (diluted U10)", created);

        bolus.InsulinContext!.PatientInsulinId.Should().Be(created.Id);
        VerifyNoInsulinCreated();
    }

    [Fact]
    public async Task PublishBolusesAsync_AContextNamingAnOwnInsulinByIdKeepsItAndCreatesNone()
    {
        var own = Insulin("Fiasp (diluted U10)", own: true, dia: 2.0, peak: 40);

        var bolus = await PublishBolusAsync(
            new TreatmentInsulinContext { PatientInsulinId = own.Id, InsulinName = "Fiasp", Dia = 3.5, Peak = 55 }, own);

        bolus.InsulinContext!.PatientInsulinId.Should().Be(own.Id);
        VerifyNoInsulinCreated();
    }

    private static DateTime At(int day) => new(2026, 1, day, 0, 0, 0, DateTimeKind.Utc);

    private static PatientInsulin Insulin(
        string name,
        string? formulationId = null,
        InsulinRole role = InsulinRole.Bolus,
        bool current = true,
        bool primary = false,
        double dia = 4.5,
        int peak = 80,
        DateTime? created = null,
        Guid? id = null,
        bool own = false) => new()
        {
            Id = id ?? Guid.NewGuid(),
            Name = name,
            FormulationId = formulationId,
            IsOwnInsulin = own,
            Role = role,
            IsCurrent = current,
            IsPrimary = primary,
            Dia = dia,
            Peak = peak,
            Curve = "rapid-acting",
            Concentration = 100,
            CreatedAt = created ?? At(1),
        };

    private void VerifyNoInsulinCreated() =>
        _mockPatientInsulinRepository.Verify(
            r => r.CreateAsync(It.IsAny<PatientInsulin>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);

    private Task<Bolus> PublishGlookoBolusAsync(string glookoName, params PatientInsulin[] existing)
    {
        var logger = Mock.Of<ILogger>();
        var mapper = new GlookoV4TreatmentMapper(
            "glooko-connector", OneZoneGlookoTime.Unzoned(logger: logger), logger);
        var (_, boluses) = mapper.MapV3ManualInsulin(new GlookoV3GraphResponse
        {
            Series = new GlookoV3Series
            {
                GkInsulinBolus = [new GlookoV3InsulinDataPoint { X = 1714300000, Value = 5, Name = glookoName }],
            },
        });
        return PublishBolusAsync(boluses.Single().InsulinContext!, existing);
    }

    private async Task<Bolus> PublishBolusAsync(TreatmentInsulinContext context, params PatientInsulin[] existing)
    {
        _mockPatientInsulinRepository
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);
        _mockPatientInsulinRepository
            .Setup(r => r.CreateAsync(It.IsAny<PatientInsulin>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientInsulin m, WriteOrigin _, CancellationToken _) => m);
        _mockBolusRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<Bolus>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Bolus> records, WriteOrigin _, CancellationToken _) => [.. records]);
        var bolus = new Bolus
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTime.UtcNow,
            Insulin = 3,
            DataSource = "glooko-connector",
            InsulinContext = context,
        };

        await _publisher.PublishBolusesAsync([bolus], "glooko-connector", WriteOrigin.Live);

        return bolus;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PublishBasalInjectionsAsync_AnAutoCreatedInsulinIsNotPrimaryWhileACurrentPrimarySharesItsRole(
        bool primaryIsCurrent, bool expectedPrimary)
    {
        _mockPatientInsulinRepository
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new PatientInsulin
                {
                    Id = Guid.NewGuid(),
                    Name = "Levemir (Insulin Detemir)",
                    Role = InsulinRole.Basal,
                    IsCurrent = primaryIsCurrent,
                    IsPrimary = true,
                    Dia = 18.0,
                },
            ]);
        _mockPatientInsulinRepository
            .Setup(r => r.CreateAsync(It.IsAny<PatientInsulin>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientInsulin m, WriteOrigin _, CancellationToken _) => m);
        _mockBasalInjectionRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<BasalInjection>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<BasalInjection> records, WriteOrigin _, CancellationToken _) => [.. records]);

        var injection = new BasalInjection
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTime.UtcNow,
            Units = 22,
            DataSource = "glooko-connector",
            InsulinContext = new TreatmentInsulinContext
            {
                PatientInsulinId = Guid.Empty,
                InsulinName = "Tresiba (Insulin Degludec)",
                Dia = 42.0,
                Peak = 660,
            },
        };

        await _publisher.PublishBasalInjectionsAsync([injection], "glooko-connector", WriteOrigin.Live);

        _mockPatientInsulinRepository.Verify(
            r => r.CreateAsync(It.Is<PatientInsulin>(pi => pi.IsPrimary == expectedPrimary),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _mockPatientInsulinRepository.Verify(
            r => r.SetPrimaryAsync(injection.InsulinContext!.PatientInsulinId, It.IsAny<CancellationToken>()),
            expectedPrimary ? Times.Once() : Times.Never());
    }

    private async Task<List<BasalInjection>> PublishSemgleeAsync(PatientInsulin recorded, double contextDia)
    {
        _mockPatientInsulinRepository
            .Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([recorded]);
        _mockBasalInjectionRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<BasalInjection>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<BasalInjection> records, WriteOrigin _, CancellationToken _) => [.. records]);

        var records = new List<BasalInjection>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Timestamp = DateTime.UtcNow,
                Units = 22,
                DataSource = "glooko-connector",
                InsulinContext = contextDia > 0
                    ? new TreatmentInsulinContext
                    {
                        PatientInsulinId = Guid.Empty,
                        InsulinName = "Semglee",
                        Dia = contextDia,
                        Peak = 480,
                        Curve = "bilinear",
                        Concentration = 100,
                    }
                    : new TreatmentInsulinContext { PatientInsulinId = Guid.Empty, InsulinName = "Semglee", Dia = 0, Peak = 0 },
            },
        };

        await _publisher.PublishBasalInjectionsAsync(records, "glooko-connector", WriteOrigin.Live);

        _mockPatientInsulinRepository.Verify(
            r => r.CreateAsync(It.IsAny<PatientInsulin>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        return records;
    }

    [Fact]
    public async Task PublishBasalInjectionsAsync_SkipsResolution_WhenPatientInsulinIdAlreadySet()
    {
        var existingId = Guid.NewGuid();
        _mockBasalInjectionRepository
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<BasalInjection>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<BasalInjection> records, WriteOrigin _, CancellationToken _) => [.. records]);

        var records = new List<BasalInjection>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Timestamp = DateTime.UtcNow,
                Units = 22,
                DataSource = "glooko-connector",
                InsulinContext = new TreatmentInsulinContext
                {
                    PatientInsulinId = existingId,
                    InsulinName = "Tresiba (Insulin Degludec)",
                    Dia = 42.0,
                    Peak = 660,
                    Curve = "bilinear",
                    Concentration = 100,
                },
            }
        };

        await _publisher.PublishBasalInjectionsAsync(records, "glooko-connector", WriteOrigin.Live);

        // Should not touch PatientInsulin repo at all
        _mockPatientInsulinRepository.Verify(
            r => r.GetAllAsync(It.IsAny<CancellationToken>()),
            Times.Never);
        records[0].InsulinContext!.PatientInsulinId.Should().Be(existingId);
    }

    #endregion

    private static readonly ChangedRecord<Bolus>[] OneChange =
        [new(["glooko_old"], 6, new Bolus { SyncIdentifier = "glooko_new", Insulin = 1.5 })];

    private void Replaces(params Bolus[] changed) =>
        _mockBolusRepository
            .Setup(r => r.ReplaceChangedAsync("glooko-connector", OneChange, WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWrite<Bolus>(changed, 0) { Updated = changed });

    [Fact]
    public async Task ReplaceChangedBolusesAsync_SendsTheRowsItChangedToWriteBack()
    {
        var changed = new Bolus { Id = Guid.CreateVersion7() };
        Replaces(changed);

        (await _publisher.ReplaceChangedBolusesAsync(OneChange, "glooko-connector", WriteOrigin.Live)).Should().Be(1);

        _mockTreatmentService.Verify(s => s.ChangingByConnectorAsync(
            It.IsAny<Func<Task<IReadOnlyCollection<Guid>>>>(), It.IsAny<Func<Task<BulkWrite<Bolus>>>>()), Times.Once);
    }

    /// <summary>The rows are read as the change matches them: by sync key, or by legacy id, and of its source alone.</summary>
    [Fact]
    public async Task ReplaceChangedBolusesAsync_NamesTheRowsItMayChange()
    {
        Bolus bySyncKey = new() { Id = Guid.CreateVersion7(), DataSource = "glooko-connector" };
        Bolus byLegacyId = new() { Id = Guid.CreateVersion7(), DataSource = "glooko-connector" };
        Bolus anothers = new() { Id = Guid.CreateVersion7(), DataSource = "app" };
        _mockBolusRepository.Setup(r => r.GetLiveBySyncIdentifierAsync("glooko-connector", new[] { "glooko_old" }, It.IsAny<CancellationToken>()))
            .ReturnsAsync([bySyncKey]);
        _mockBolusRepository.Setup(r => r.GetByLegacyIdsAsync(new[] { "glooko_old" }, It.IsAny<CancellationToken>()))
            .ReturnsAsync([bySyncKey, byLegacyId, anothers]);
        IReadOnlyCollection<Guid> named = [];
        _mockTreatmentService
            .Setup(s => s.ChangingByConnectorAsync(It.IsAny<Func<Task<IReadOnlyCollection<Guid>>>>(), It.IsAny<Func<Task<BulkWrite<Bolus>>>>()))
            .Returns(async (Func<Task<IReadOnlyCollection<Guid>>> rows, Func<Task<BulkWrite<Bolus>>> _) =>
            {
                named = await rows();
                return [];
            });

        (await _publisher.ReplaceChangedBolusesAsync(OneChange, "glooko-connector", WriteOrigin.Live)).Should().Be(0);

        named.Should().Equal(bySyncKey.Id, byLegacyId.Id);
    }

    /// <summary>A failed write must reach the connector, which then does not store the changed bolus a second time.</summary>
    [Fact]
    public async Task ReplaceChangedBolusesAsync_WhenTheWriteFails_Throws()
    {
        _mockBolusRepository
            .Setup(r => r.ReplaceChangedAsync("glooko-connector", OneChange, WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());

        var replace = () => _publisher.ReplaceChangedBolusesAsync(OneChange, "glooko-connector", WriteOrigin.Live);

        await replace.Should().ThrowAsync<TimeoutException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteUnchangedBolusesAsync_DeletesAsTheSystem_AndHasWhatWasDeletedTakenOutOfNightscout(bool stillHeld)
    {
        var actor = new AuditContext();
        var asSystem = false;
        Bolus[] rows = [new Bolus { Id = Guid.CreateVersion7(), Insulin = 4 }];
        _mockBolusRepository
            .Setup(r => r.DeleteUnchangedAsync("glooko-connector", rows[0], WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback(() => asSystem = actor.IsSystem)
            .ReturnsAsync(stillHeld);

        (await CreatePublisher(actor).DeleteUnchangedBolusesAsync(rows, "glooko-connector")).Should().Be(stillHeld ? 1 : 0);

        asSystem.Should().BeTrue();
        _mockTreatmentService.Verify(s => s.DeletingByConnectorAsync(It.IsAny<Func<Task<bool>>>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithdrawTreatmentsAsync_DeletesAsTheSystem_AndHasWhatWasDeletedTakenOutOfNightscout(bool found)
    {
        var actor = new AuditContext();
        var asSystem = false;
        var keys = new HashSet<string> { "glooko_carbs" };
        var row = new CarbIntake { Id = Guid.CreateVersion7(), Carbs = 40 };
        _mockCarbIntakeRepository
            .Setup(r => r.WithdrawUneditedAsync("glooko-connector", keys, null, WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback(() => asSystem = actor.IsSystem)
            .ReturnsAsync(found ? [row] : []);

        (await CreatePublisher(actor).WithdrawTreatmentsAsync(SyncDataType.CarbIntake, "glooko-connector", keys))
            .Should().Be(found ? 1 : 0);

        asSystem.Should().BeTrue();
        _mockTreatmentService.Verify(s => s.DeletingByConnectorAsync(It.IsAny<Func<Task<IReadOnlyList<CarbIntake>>>>()), Times.Once);
    }

    /// <summary>A table that marks no edited fields is read from the audit log, which is purged.</summary>
    [Fact]
    public async Task WithdrawTreatmentsAsync_OfNotes_SaysSinceWhenTheAuditLogIsComplete()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero));
        var keys = new HashSet<string> { "glooko_note" };
        var row = new Note { Id = Guid.CreateVersion7() };
        _mockNoteRepository
            .Setup(r => r.WithdrawUneditedAsync(
                "glooko-connector", keys, new DateTime(2026, 11, 4, 9, 0, 0, DateTimeKind.Utc), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync([row]);

        (await CreatePublisher(new AuditContext(), auditHorizon: TestAuditHorizon.KeptFor(30, clock))
            .WithdrawTreatmentsAsync(SyncDataType.Notes, "glooko-connector", keys)).Should().Be(1);

        _mockTreatmentService.Verify(s => s.SettleWithdrawnPumpEventsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<DateTime?>()), Times.Never);
    }

    [Fact]
    public async Task WithdrawTreatmentsAsync_OfATypeThatIsNoTreatment_IsRefused()
    {
        var withdraw = () => _publisher.WithdrawTreatmentsAsync(SyncDataType.Glucose, "glooko-connector", new HashSet<string> { "a" });

        await withdraw.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteUnchangedCarbIntakesAsync_DeletesAsTheSystem_AndHasWhatWasDeletedTakenOutOfNightscout(bool stillHeld)
    {
        var actor = new AuditContext();
        var asSystem = false;
        CarbIntake[] rows = [new CarbIntake { Id = Guid.CreateVersion7(), Carbs = 40 }];
        _mockCarbIntakeRepository
            .Setup(r => r.DeleteUnchangedAsync("glooko-connector", rows[0], WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback(() => asSystem = actor.IsSystem)
            .ReturnsAsync(stillHeld);

        (await CreatePublisher(actor).DeleteUnchangedCarbIntakesAsync(rows, "glooko-connector")).Should().Be(stillHeld ? 1 : 0);

        asSystem.Should().BeTrue();
        _mockTreatmentService.Verify(s => s.DeletingByConnectorAsync(It.IsAny<Func<Task<bool>>>()), Times.Once);
    }

    /// <summary>The next sync does not find the first row again, so its document has to go now: each delete is one of its own.</summary>
    [Fact]
    public async Task DeleteUnchangedBolusesAsync_WhenTheStoreFailsPartWay_HasTakenTheDeletedOnesOutOfNightscout()
    {
        Bolus[] rows = [new Bolus { Id = Guid.CreateVersion7() }, new Bolus { Id = Guid.CreateVersion7() }];
        _mockBolusRepository
            .Setup(r => r.DeleteUnchangedAsync("glooko-connector", rows[0], WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _mockBolusRepository
            .Setup(r => r.DeleteUnchangedAsync("glooko-connector", rows[1], WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());

        var delete = () => _publisher.DeleteUnchangedBolusesAsync(rows, "glooko-connector");

        await delete.Should().ThrowAsync<TimeoutException>();
        _mockTreatmentService.Verify(s => s.DeletingByConnectorAsync(It.IsAny<Func<Task<bool>>>()), Times.Exactly(2));
    }

    /// <summary>A person can start the sync, and the source's new amount must not be kept as that person's edit.</summary>
    [Fact]
    public async Task ReplaceChangedBolusesAsync_WritesAsTheSystem()
    {
        var actor = new AuditContext();
        var asSystem = false;
        _mockBolusRepository
            .Setup(r => r.ReplaceChangedAsync("glooko-connector", OneChange, WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback(() => asSystem = actor.IsSystem)
            .ReturnsAsync([]);

        await CreatePublisher(actor).ReplaceChangedBolusesAsync(OneChange, "glooko-connector", WriteOrigin.Live);

        asSystem.Should().BeTrue();
        actor.IsSystem.Should().BeFalse();
    }

    [Fact]
    public async Task GetStoredCarbIntakesAsync_AnswersEachHeldLegacyIdWithItsRow()
    {
        var held = new CarbIntake { Id = Guid.CreateVersion7(), LegacyId = "glooko_food_a" };
        _mockCarbIntakeRepository
            .Setup(r => r.GetByLegacyIdsAsync(
                It.Is<IEnumerable<string>>(ids => ids.SequenceEqual(new[] { "glooko_food_a", "glooko_food_b" })),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([held]);

        var stored = await _publisher.GetStoredCarbIntakesAsync(
            ["glooko_food_a", "glooko_food_b"], CancellationToken.None);

        stored.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, CarbIntake>("glooko_food_a", held));
    }

    [Fact]
    public async Task GetStoredBolusesAsync_AnswersTheBolusesTheSourceItselfStored()
    {
        var own = new Bolus { LegacyId = "tandem_bolus_1", DataSource = "tconnectsync-connector", PumpRecordId = "3,1,2" };
        var foreign = new Bolus { LegacyId = "tandem_bolus_2", DataSource = "another" };
        _mockBolusRepository
            .Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([own, foreign]);

        var stored = await _publisher.GetStoredBolusesAsync(
            "tconnectsync-connector", ["tandem_bolus_1", "tandem_bolus_2", "tandem_bolus_3"], CancellationToken.None);

        stored.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, Bolus>("tandem_bolus_1", own));
    }
}
